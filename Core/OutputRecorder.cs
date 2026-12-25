using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ShowCast.Engine;
using SkiaSharp;

namespace ShowCast.Core;

/// <summary>
/// Records one output to a local file through ffmpeg. Renders the output's live page itself at
/// the output's frame rate (sharing the output's video players, so it never starts its own),
/// pipes raw BGRA video on stdin and float PCM on a named pipe, and stamps the file with the
/// LTC present when recording started (timecode track, plus an optional LTC audio track).
/// One video frame is written per frame period of wall-clock time — late frames are repeated —
/// so the timecode track stays on time with the LTC it started from.
/// </summary>
public sealed class OutputRecorder : IDisposable
{
    readonly OutputState      _output;
    readonly RecorderSettings _settings;
    readonly AudioMixRing?    _mix;
    readonly int    _w, _h, _stride;
    readonly double _fps;
    readonly byte[] _buffer;
    readonly GCHandle _pin;

    Process?                 _ffmpeg;
    NamedPipeServerStream?   _audioPipe;
    Thread?                  _videoThread, _audioThread;
    readonly BlockingCollection<byte[]> _audioQueue = new(boundedCapacity: 120);
    readonly LinkedList<string> _stderrTail = new();
    readonly CancellationTokenSource _cts = new();
    volatile bool _running;
    bool _timerRaised;

    // 1 ms scheduler resolution so frame pacing sleeps don't overshoot by up to 15.6 ms.
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

    // Transition + animation state (video-thread-only)
    Page?    _prevLive;
    Page?    _fromPage;
    DateTime _transStartTime;
    DateTime _pageStartTime;

    public string   FilePath       { get; private set; } = "";
    public Timecode StartTimecode  { get; private set; }
    public bool     StartedFromLtc { get; private set; }
    public long     FramesWritten  => Interlocked.Read(ref _framesWritten);
    public long     RepeatedFrames => Interlocked.Read(ref _repeated);
    public double   FrameRate      => _fps;
    public string?  Error          { get; private set; }
    public bool     IsRunning      => _running;

    /// <summary>Raised (on a worker thread) when ffmpeg exits unexpectedly.</summary>
    public event Action<string>? Failed;

    long _framesWritten, _repeated;
    long _renderTicks, _renderCount, _renderMaxTicks, _writeTicks, _writeMaxTicks;

    /// <summary>Per-frame cost summary, for diagnosing repeated (late) frames.</summary>
    public string TimingSummary
    {
        get
        {
            double f = Stopwatch.Frequency / 1000.0;
            long written = Math.Max(1, FramesWritten), renders = Math.Max(1, _renderCount);
            return $"render avg {_renderTicks / renders / f:0.0} ms (max {_renderMaxTicks / f:0}), " +
                   $"write avg {_writeTicks / written / f:0.0} ms (max {_writeMaxTicks / f:0}), " +
                   $"frame budget {1000 / _fps:0.0} ms";
        }
    }

    public OutputRecorder(OutputState output, RecorderSettings settings, AudioMixRing? programAudio)
    {
        _output   = output;
        _settings = settings;
        _mix      = programAudio;
        _w        = output.Config.Width;
        _h        = output.Config.Height;
        _stride   = _w * 4;
        _fps      = output.Config.FrameRate;
        _buffer   = new byte[_stride * _h];
        _pin      = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
    }

    // ── ffmpeg discovery ──────────────────────────────────────────────────────

    public static string? FindFfmpeg(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return File.Exists(configuredPath) ? configuredPath : null;

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (!string.IsNullOrWhiteSpace(dir))
                candidates.Add(Path.Combine(dir.Trim(), "ffmpeg.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    // ── Argument building (pure; unit-tested) ─────────────────────────────────

    public static (int N, int D) RateFraction(double fps)
    {
        int r = (int)Math.Round(fps * 1000);
        return r switch
        {
            23976 => (24000, 1001),
            29970 => (30000, 1001),
            59940 => (60000, 1001),
            _     => ((int)Math.Round(fps), 1),
        };
    }

    /// <summary>Audio channels sent on the PCM pipe: program L/R (if recorded) then LTC (if enabled).</summary>
    public static int PipeChannels(bool programAudio, bool ltcTrack) =>
        (programAudio ? 2 : 0) + (ltcTrack ? 1 : 0);

    public static string FileExtension(RecordContainer c) => c == RecordContainer.Mp4 ? ".mp4" : ".mov";

    /// <summary>ProRes needs MOV, and MP4 can't carry PCM, so those pairs are adjusted here.</summary>
    public static (RecordContainer container, RecordAudioCodec audio) Normalize(RecorderSettings s)
    {
        var container = s.VideoCodec is RecordVideoCodec.ProRes422 or RecordVideoCodec.ProRes422HQ
            ? RecordContainer.Mov : s.Container;
        var audio = container == RecordContainer.Mp4 ? RecordAudioCodec.Aac : s.AudioCodec;
        return (container, audio);
    }

    public static string BuildArguments(RecorderSettings s, int width, int height, double fps,
                                        Timecode startTc, bool programAudio, string? audioPipePath,
                                        string outputPath)
    {
        var (container, audioCodec) = Normalize(s);
        var (rn, rd) = RateFraction(fps);
        int pipeChannels = PipeChannels(programAudio, s.LtcAudioTrack);
        var a = new StringBuilder("-hide_banner -nostats -loglevel error -y ");

        a.Append($"-f rawvideo -pix_fmt bgra -s {width}x{height} -framerate {rn}/{rd} -i pipe:0 ");
        if (pipeChannels > 0)
            a.Append($"-f f32le -ar {AudioMixRing.SampleRate} -ac {pipeChannels} -i \"{audioPipePath}\" ");

        string pixFmt = s.VideoCodec switch
        {
            RecordVideoCodec.ProRes422 or RecordVideoCodec.ProRes422HQ => "yuv422p10le",
            _ => "yuv420p",
        };

        // BGRA → YUV with the BT.709 matrix (ffmpeg's default for RGB input is BT.601).
        var graph = new List<string> { $"[0:v]scale=out_color_matrix=bt709:out_range=tv,format={pixFmt}[v]" };
        var maps  = new List<string> { "[v]" };
        if (programAudio && s.LtcAudioTrack)
        {
            graph.Add("[1:a]pan=stereo|c0=c0|c1=c1[pgm]");
            graph.Add("[1:a]pan=mono|c0=c2[ltc]");
            maps.Add("[pgm]"); maps.Add("[ltc]");
        }
        else if (pipeChannels > 0)
            maps.Add("1:a");

        a.Append($"-filter_complex \"{string.Join(';', graph)}\" ");
        foreach (var m in maps) a.Append($"-map {(m.StartsWith('[') ? $"\"{m}\"" : m)} ");

        int mbps = Math.Clamp(s.VideoBitrateMbps, 1, 400);
        a.Append(s.VideoCodec switch
        {
            RecordVideoCodec.H264        => $"-c:v libx264 -preset veryfast -b:v {mbps}M -maxrate {mbps}M -bufsize {mbps * 2}M ",
            RecordVideoCodec.H264Nvenc   => $"-c:v h264_nvenc -preset p4 -b:v {mbps}M -maxrate {mbps}M -bufsize {mbps * 2}M ",
            RecordVideoCodec.Hevc        => $"-c:v libx265 -preset ultrafast -b:v {mbps}M -tag:v hvc1 ",
            RecordVideoCodec.HevcNvenc   => $"-c:v hevc_nvenc -preset p4 -b:v {mbps}M -tag:v hvc1 ",
            RecordVideoCodec.ProRes422   => "-c:v prores_aw -profile:v 2 -vendor apl0 ",
            RecordVideoCodec.ProRes422HQ => "-c:v prores_aw -profile:v 3 -vendor apl0 ",
            _ => "",
        });
        a.Append("-colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv ");

        if (pipeChannels > 0)
            a.Append(audioCodec == RecordAudioCodec.Pcm
                ? "-c:a pcm_s24le "
                : $"-c:a aac -b:a {Math.Clamp(s.AudioBitrateKbps, 64, 512)}k ");

        a.Append($"-timecode {startTc} -write_tmcd on ");
        a.Append($"-metadata:s:v:0 timecode={startTc} ");
        a.Append(container == RecordContainer.Mp4 ? "-f mp4 " : "-f mov ");
        a.Append($"\"{outputPath}\"");
        return a.ToString();
    }

    public static string BuildFileName(string pattern, string outputName, DateTime now, Timecode tc)
    {
        var name = (string.IsNullOrWhiteSpace(pattern) ? "{output}_{date}_{time}" : pattern)
            .Replace("{output}", outputName)
            .Replace("{date}", now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Replace("{time}", now.ToString("HH-mm-ss", CultureInfo.InvariantCulture))
            .Replace("{tc}", tc.ToString().Replace(':', '-').Replace(';', '-'));
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    // ── Start / stop ──────────────────────────────────────────────────────────

    /// <param name="ltc">Live LTC; when locked its current value becomes the file's start timecode.</param>
    public void Start(string ffmpegPath, LtcReader? ltc)
    {
        var now = DateTime.Now;
        if (ltc is not null && ltc.TryGetCurrent(out var tc, out double ltcFps))
        {
            StartTimecode  = Retime(tc, ltcFps, _fps);
            StartedFromLtc = true;
        }
        else
        {
            StartTimecode = _settings.TimeOfDayFallback
                ? Timecode.FromTimeOfDay(now.TimeOfDay, _fps)
                : new Timecode(0, 0, 0, 0, Timecode.SupportsDropFrame(_fps));
        }

        var folder = _settings.ResolveFolder();
        Directory.CreateDirectory(folder);
        var (container, _) = Normalize(_settings);
        var baseName = BuildFileName(_settings.FileNamePattern, _output.Name, now, StartTimecode);
        FilePath = Path.Combine(folder, baseName + FileExtension(container));
        for (int i = 2; File.Exists(FilePath); i++)
            FilePath = Path.Combine(folder, $"{baseName}_{i}{FileExtension(container)}");

        bool programAudio = _mix is not null;
        int  pipeChannels = PipeChannels(programAudio, _settings.LtcAudioTrack);
        string? pipePath = null;
        if (pipeChannels > 0)
        {
            string pipeName = $"showcast_rec_{Guid.NewGuid():N}";
            _audioPipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1,
                                                   PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                                                   0, 1 << 20);
            pipePath = $@"\\.\pipe\{pipeName}";
        }

        var psi = new ProcessStartInfo(ffmpegPath,
            BuildArguments(_settings, _w, _h, _fps, StartTimecode, programAudio, pipePath, FilePath))
        {
            UseShellExecute        = false,
            RedirectStandardInput  = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
        };
        _ffmpeg = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
        _ffmpeg.EnableRaisingEvents = true;
        _ffmpeg.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (_stderrTail)
            {
                _stderrTail.AddLast(e.Data);
                if (_stderrTail.Count > 20) _stderrTail.RemoveFirst();
            }
        };
        _ffmpeg.BeginErrorReadLine();
        _ffmpeg.Exited += (_, _) =>
        {
            if (!_running) return;
            _running = false;
            Error = "ffmpeg stopped: " + StderrTail();
            Failed?.Invoke(Error);
        };

        _running = true;
        if (OperatingSystem.IsWindows()) _timerRaised = timeBeginPeriod(1) == 0;
        if (_audioPipe is not null)
        {
            _audioThread = new Thread(AudioWriterLoop) { Name = "Recorder:audio", IsBackground = true };
            _audioThread.Start();
        }
        _videoThread = new Thread(VideoLoop) { Name = $"Recorder:{_output.Name}", IsBackground = true };
        _videoThread.Start();
    }

    /// <summary>Re-expresses a timecode read at the LTC rate in the recording's rate (same time of day).</summary>
    public static Timecode Retime(Timecode tc, double ltcFps, double recordFps)
    {
        bool df = tc.DropFrame && Timecode.SupportsDropFrame(recordFps);
        int ltcNominal = Timecode.NominalRate(ltcFps);
        int recNominal = Timecode.NominalRate(recordFps);
        if (ltcNominal == recNominal) return tc with { DropFrame = df };

        // Different frame bases (e.g. 30 fps LTC recorded at 25 or 59.94): keep H:M:S, scale frames.
        int frames = Math.Min(recNominal - 1, tc.Frames * recNominal / ltcNominal);

        // Drop-frame skips frame numbers 0–1 (0–3 at 59.94) at the start of each minute except
        // every tenth; move forward to the first frame that exists.
        int drop = recNominal / 15;
        if (df && tc.Seconds == 0 && tc.Minutes % 10 != 0 && frames < drop) frames = drop;
        return new Timecode(tc.Hours, tc.Minutes, tc.Seconds, frames, df);
    }

    string StderrTail()
    {
        lock (_stderrTail) return string.Join(" | ", _stderrTail.TakeLast(3));
    }

    public void Stop()
    {
        if (_ffmpeg is null) return;
        bool wasRunning = _running;
        _running = false;
        _videoThread?.Join(2000);
        _audioQueue.CompleteAdding();
        _cts.Cancel();   // releases a pipe wait if ffmpeg never connected
        _audioThread?.Join(2000);

        try { _ffmpeg.StandardInput.Close(); } catch { /* ffmpeg already gone */ }
        try { _audioPipe?.Dispose(); }        catch { }

        // Closing the inputs lets ffmpeg flush and write the index; killing it would leave an unplayable file.
        if (!_ffmpeg.WaitForExit(15000))
        {
            try { _ffmpeg.Kill(); } catch { }
            Error ??= "ffmpeg did not finish in time; the file may be incomplete";
        }
        else if (wasRunning && _ffmpeg.ExitCode != 0)
            Error ??= $"ffmpeg exited with code {_ffmpeg.ExitCode}: {StderrTail()}";

        if (_timerRaised) { timeEndPeriod(1); _timerRaised = false; }
    }

    // ── Worker threads ────────────────────────────────────────────────────────

    void VideoLoop()
    {
        var stdin   = _ffmpeg!.StandardInput.BaseStream;
        var (rn, rd) = RateFraction(_fps);
        double framePeriod = (double)rd / rn;
        var ltcEncoder = _settings.LtcAudioTrack ? new LtcEncoder() : null;
        bool program   = _mix is not null;
        int  channels  = PipeChannels(program, _settings.LtcAudioTrack);
        var  clock     = Stopwatch.StartNew();
        float[] pgm    = new float[AudioMixRing.SampleRate / 10 * 2];
        float[] ltcBuf = new float[AudioMixRing.SampleRate / 10];

        try
        {
            for (long k = 0; _running; k++)
            {
                // Sleep until this frame is due; if we are a full frame or more late, repeat the
                // previous picture instead of rendering so the file keeps real-time length.
                double due = k * framePeriod;
                double wait = due - clock.Elapsed.TotalSeconds;
                if (wait > 0.002) Thread.Sleep(TimeSpan.FromSeconds(wait - 0.001));
                while (clock.Elapsed.TotalSeconds < due) Thread.SpinWait(50);

                bool late = clock.Elapsed.TotalSeconds - due > framePeriod;
                long t0 = Stopwatch.GetTimestamp();
                if (late) Interlocked.Increment(ref _repeated);
                else
                {
                    RenderFrame();
                    long r = Stopwatch.GetTimestamp() - t0;
                    _renderTicks += r; _renderCount++;
                    if (r > _renderMaxTicks) _renderMaxTicks = r;
                }

                long w0 = Stopwatch.GetTimestamp();
                stdin.Write(_buffer, 0, _buffer.Length);
                long w = Stopwatch.GetTimestamp() - w0;
                _writeTicks += w;
                if (w > _writeMaxTicks) _writeMaxTicks = w;
                Interlocked.Increment(ref _framesWritten);

                if (channels > 0)
                {
                    // Exact per-frame sample count: 48000·1001/30000 = 1601.6 → 1601/1602 alternating.
                    int n = (int)((k + 1) * AudioMixRing.SampleRate * rd / rn - k * AudioMixRing.SampleRate * rd / rn);
                    if (program) _mix!.Read(pgm, n);
                    ltcEncoder?.WriteFrame(StartTimecode.AddFrames(k, _fps), ltcBuf.AsSpan(0, n));

                    var bytes = new byte[n * channels * sizeof(float)];
                    var dst   = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
                    for (int i = 0; i < n; i++)
                    {
                        int o = i * channels;
                        if (program) { dst[o] = pgm[i * 2]; dst[o + 1] = pgm[i * 2 + 1]; o += 2; }
                        if (ltcEncoder is not null) dst[o] = ltcBuf[i];
                    }
                    // Never let a stalled audio pipe hold up video (and with it the timecode).
                    _audioQueue.TryAdd(bytes, 500);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (_running)
            {
                _running = false;
                Error = "Recording stopped: " + (StderrTail() is { Length: > 0 } t ? t : ex.Message);
                Failed?.Invoke(Error);
            }
        }
    }

    void AudioWriterLoop()
    {
        try
        {
            _audioPipe!.WaitForConnectionAsync(_cts.Token).GetAwaiter().GetResult();
            foreach (var block in _audioQueue.GetConsumingEnumerable())
                _audioPipe.Write(block, 0, block.Length);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
                                      or InvalidOperationException or OperationCanceledException)
        {
            // ffmpeg closed the pipe; the video loop reports the failure.
        }
    }

    void RenderFrame()
    {
        var currentLive = _output.LivePage;
        if (currentLive != _prevLive)
        {
            bool skipAnims = _output.PendingSkipEntryAnimations;
            bool hasTransition = !skipAnims
                && _prevLive is not null && currentLive is not null
                && _output.PendingTransitionType != TransitionType.Cut
                && _output.PendingTransitionDuration > 0;
            _fromPage      = hasTransition ? _prevLive : null;
            _pageStartTime = skipAnims ? DateTime.UtcNow.AddSeconds(-10) : DateTime.UtcNow;
            if (hasTransition) _transStartTime = DateTime.UtcNow;
            _prevLive = currentLive;
        }

        var info = new SKImageInfo(_w, _h, SKColorType.Bgra8888);
        Func<Guid, SKImage?> getVideo = id => _output.VideoRegistry?.TryGetFrame(id);

        if (_fromPage is not null && currentLive is not null)
        {
            double trans = (DateTime.UtcNow - _transStartTime).TotalMilliseconds;
            float  prog  = _output.PendingTransitionDuration > 0
                ? (float)(trans / _output.PendingTransitionDuration) : 1f;
            if (prog < 1f)
            {
                using var surface = SKSurface.Create(info, _pin.AddrOfPinnedObject(), _stride);
                TransitionCompositor.Composite(surface.Canvas, _fromPage, currentLive,
                    _output.Roles, _output.PendingTransitionType,
                    prog, _output.PendingTransitionEasing, _w, _h, trans);
                return;
            }
            _fromPage      = null;
            _pageStartTime = DateTime.UtcNow;
        }

        if (currentLive is not null)
        {
            double elapsed = (DateTime.UtcNow - _pageStartTime).TotalMilliseconds;
            using var surface = SKSurface.Create(info, _pin.AddrOfPinnedObject(), _stride);
            surface.Canvas.Clear(SKColors.Black);
            PageRenderer.Render(surface.Canvas, currentLive, _output.Roles, _w, _h, elapsed,
                                getVideoFrame: getVideo);
        }
        else
        {
            Array.Clear(_buffer);
            // Opaque black: rawvideo BGRA with zero alpha is still black after YUV conversion.
        }
    }

    public void Dispose()
    {
        Stop();
        _ffmpeg?.Dispose();
        _audioQueue.Dispose();
        _cts.Dispose();
        if (_pin.IsAllocated) _pin.Free();
    }
}
