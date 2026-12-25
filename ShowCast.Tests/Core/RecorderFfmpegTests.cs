using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using ShowCast.Core;
using Xunit;
using Xunit.Abstractions;

namespace ShowCast.Tests.Core;

/// <summary>
/// End-to-end check of the recorder's ffmpeg command line against a real ffmpeg:
/// raw BGRA on stdin plus program + LTC audio on a named pipe, exactly as
/// OutputRecorder feeds it. Verifies the file's timecode track and decodes the
/// LTC audio track back. Does nothing when no ffmpeg is available (CI);
/// set SHOWCAST_FFMPEG or publish once so publish\win-x64\ffmpeg\ffmpeg.exe exists.
/// </summary>
public class RecorderFfmpegTests
{
    readonly ITestOutputHelper _log;
    public RecorderFfmpegTests(ITestOutputHelper log) => _log = log;

    static string? FindTestFfmpeg()
    {
        var env = Environment.GetEnvironmentVariable("SHOWCAST_FFMPEG");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "publish", "win-x64", "ffmpeg", "ffmpeg.exe");
            if (File.Exists(p)) return p;
        }
        return OutputRecorder.FindFfmpeg("");
    }

    [Theory]
    [InlineData(RecordVideoCodec.H264, RecordContainer.Mov, RecordAudioCodec.Pcm)]
    [InlineData(RecordVideoCodec.H264, RecordContainer.Mp4, RecordAudioCodec.Aac)]
    [InlineData(RecordVideoCodec.Hevc, RecordContainer.Mov, RecordAudioCodec.Pcm)]
    [InlineData(RecordVideoCodec.ProRes422HQ, RecordContainer.Mov, RecordAudioCodec.Pcm)]
    public async Task Recording_HasTimecodeTrack_AndDecodableLtcAudio(
        RecordVideoCodec codec, RecordContainer container, RecordAudioCodec audio)
    {
        var ffmpeg = FindTestFfmpeg();
        if (ffmpeg is null) { _log.WriteLine("ffmpeg not found; skipped."); return; }

        const int W = 320, H = 180, Frames = 90;
        const double Fps = 29.97;
        var start = new Timecode(1, 2, 3, 4, true);
        var settings = new RecorderSettings
        {
            VideoCodec = codec, Container = container, AudioCodec = audio,
            LtcAudioTrack = true, VideoBitrateMbps = 5,
        };
        var (cont, _) = OutputRecorder.Normalize(settings);
        string outFile = Path.Combine(Path.GetTempPath(),
            $"showcast_rectest_{Guid.NewGuid():N}{OutputRecorder.FileExtension(cont)}");

        string pipeName = $"showcast_rectest_{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 1 << 20);
        string args = OutputRecorder.BuildArguments(settings, W, H, Fps, start,
            programAudio: true, $@"\\.\pipe\{pipeName}", outFile);
        _log.WriteLine(args);

        var psi = new ProcessStartInfo(ffmpeg, args)
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardError = true, CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEndAsync();
        var sw = Stopwatch.StartNew();

        try
        {
            var video = Task.Run(() =>
            {
                var buf = new byte[W * H * 4];
                var s = proc.StandardInput.BaseStream;
                for (int k = 0; k < Frames; k++)
                {
                    Array.Fill(buf, (byte)(k * 2));
                    s.Write(buf);
                }
                s.Close();
                _log.WriteLine($"video done {sw.ElapsedMilliseconds}");
            });
            var audioTask = Task.Run(async () =>
            {
                await pipe.WaitForConnectionAsync();
                _log.WriteLine($"pipe connected {sw.ElapsedMilliseconds}");
                var enc = new LtcEncoder();
                for (int k = 0; k < Frames; k++)
                {
                    int n = (int)(Math.Floor((k + 1) * 48000 * 1001.0 / 30000) - Math.Floor(k * 48000 * 1001.0 / 30000));
                    var ltc = new float[n];
                    enc.WriteFrame(start.AddFrames(k, Fps), ltc);
                    var bytes = new byte[n * 3 * 4];
                    var f = new float[n * 3];
                    for (int i = 0; i < n; i++) f[i * 3 + 2] = ltc[i];
                    Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
                    pipe.Write(bytes);
                }
                pipe.Close();
                _log.WriteLine($"audio done {sw.ElapsedMilliseconds}");
            });
            try { await Task.WhenAll(video, audioTask).WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException)
            {
                proc.Kill();
                _log.WriteLine("TIMEOUT stderr: " + await stderr);
                throw;
            }
            Assert.True(proc.WaitForExit(60_000), "ffmpeg did not finish");
            string err = await stderr;
            Assert.True(proc.ExitCode == 0, $"ffmpeg exit {proc.ExitCode}: {err}");

            // Timecode track / metadata, as ffmpeg reports it when reading the file back.
            var info = Run(ffmpeg, $"-hide_banner -i \"{outFile}\"");
            _log.WriteLine(info);
            Assert.Contains("timecode        : 01:02:03;04", info);
            if (cont == RecordContainer.Mov) Assert.Contains("tmcd", info);

            // Decode the LTC audio track (second audio stream) back to timecode.
            var pcm = RunBytes(ffmpeg, $"-hide_banner -loglevel error -i \"{outFile}\" -map 0:a:1 -f f32le -ac 1 -ar 48000 -");
            var samples = new float[pcm.Length / 4];
            Buffer.BlockCopy(pcm, 0, samples, 0, samples.Length * 4);
            var decoded = new List<Timecode>();
            var dec = new LtcDecoder(48000);
            dec.FrameDecoded += (tc, _) => decoded.Add(tc);
            dec.Process(samples);

            Assert.True(decoded.Count > Frames / 2, $"only {decoded.Count} LTC frames decoded");
            // Every decoded frame must sit at its own position in the stream.
            long first = decoded[0].ToFrameNumber(Fps) - start.ToFrameNumber(Fps);
            Assert.InRange(first, 0L, 3L);
            for (int i = 1; i < decoded.Count; i++)
                Assert.Equal(decoded[i - 1].AddFrames(1, Fps), decoded[i]);
        }
        finally
        {
            if (!proc.HasExited) proc.Kill();
            try { File.Delete(outFile); } catch { }
        }
    }

    static string Run(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args)
        { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true })!;
        var o = p.StandardOutput.ReadToEndAsync();
        string e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return o.Result + e;
    }

    static byte[] RunBytes(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args)
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
        var e = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.WaitForExit();
        return ms.ToArray();
    }
    /// <summary>
    /// Runs the real OutputRecorder at 1080p29.97 for a few seconds: the encoder must keep up
    /// in real time, so almost every frame is rendered rather than repeated.
    /// </summary>
    [Theory]
    [InlineData(RecordVideoCodec.H264)]
    [InlineData(RecordVideoCodec.Hevc)]
    [InlineData(RecordVideoCodec.ProRes422)]
    [InlineData(RecordVideoCodec.ProRes422HQ)]
    public void OutputRecorder_KeepsUpInRealTime_At1080p(RecordVideoCodec codec)
    {
        var ffmpeg = FindTestFfmpeg();
        if (ffmpeg is null) { _log.WriteLine("ffmpeg not found; skipped."); return; }

        var folder = Path.Combine(Path.GetTempPath(), $"showcast_rt_{Guid.NewGuid():N}");
        var output = new OutputState(new OutputConfig { Name = "RT", Width = 1920, Height = 1080, FrameRate = 29.97 });
        var settings = new RecorderSettings { VideoCodec = codec, Folder = folder, LtcAudioTrack = true };
        using var rec = new OutputRecorder(output, settings, programAudio: null);
        try
        {
            rec.Start(ffmpeg, ltc: null);
            Thread.Sleep(4000);
            var stopClock = Stopwatch.StartNew();
            rec.Stop();
            double drain = stopClock.Elapsed.TotalSeconds;
            _log.WriteLine($"{codec}: written {rec.FramesWritten}, repeated {rec.RepeatedFrames}, stop took {drain:0.00}s, {rec.TimingSummary}, error {rec.Error}");
            Assert.Null(rec.Error);
            Assert.InRange(rec.FramesWritten, 110, 130);              // ~4 s of 29.97
            Assert.True(rec.RepeatedFrames <= 15, $"{rec.RepeatedFrames} frames repeated");
            Assert.True(new FileInfo(rec.FilePath).Length > 0);
            // A backlog inside ffmpeg (encoder slower than real time) shows up as a slow stop;
            // left running, that backlog fills and the recorder starts repeating frames.
            Assert.True(drain < 1.5, $"ffmpeg needed {drain:0.00}s to drain: encoder slower than real time");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }
}
