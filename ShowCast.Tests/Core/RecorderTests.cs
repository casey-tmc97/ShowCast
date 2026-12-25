using System;
using System.Threading;
using ShowCast.Core;
using Xunit;

namespace ShowCast.Tests.Core;

public class OutputRecorderArgsTests
{
    static readonly Timecode Tc = new(10, 20, 30, 4, true);

    [Fact]
    public void Args_CarryStartTimecodeAndRate()
    {
        var args = OutputRecorder.BuildArguments(new RecorderSettings { LtcAudioTrack = false },
            1920, 1080, 29.97, Tc, programAudio: false, audioPipePath: null, @"C:\r\a.mov");

        Assert.Contains("-timecode 10:20:30;04", args);
        Assert.Contains("-framerate 30000/1001", args);
        Assert.Contains("-s 1920x1080", args);
        Assert.DoesNotContain("f32le", args);      // no audio input at all
        Assert.EndsWith("\"C:\\r\\a.mov\"", args);
    }

    [Fact]
    public void Args_ProgramAndLtc_SplitPipeIntoTwoTracks()
    {
        var args = OutputRecorder.BuildArguments(new RecorderSettings { LtcAudioTrack = true },
            1920, 1080, 29.97, Tc, programAudio: true, @"\\.\pipe\x", "o.mov");

        Assert.Contains("-ac 3", args);
        Assert.Contains("[1:a]pan=stereo|c0=c0|c1=c1[pgm]", args);
        Assert.Contains("[1:a]pan=mono|c0=c2[ltc]", args);
        Assert.Contains("-map \"[pgm]\"", args);
        Assert.Contains("-map \"[ltc]\"", args);
        Assert.Contains("-c:a pcm_s24le", args);
    }

    [Fact]
    public void Args_LtcOnly_MapsMonoPipe()
    {
        var args = OutputRecorder.BuildArguments(new RecorderSettings { LtcAudioTrack = true },
            1280, 720, 59.94, Tc, programAudio: false, @"\\.\pipe\x", "o.mov");
        Assert.Contains("-ac 1", args);
        Assert.Contains("-map 1:a", args);
    }

    [Fact]
    public void ProRes_ForcesMov_AndMp4_ForcesAac()
    {
        var prores = new RecorderSettings { VideoCodec = RecordVideoCodec.ProRes422HQ, Container = RecordContainer.Mp4 };
        Assert.Equal(RecordContainer.Mov, OutputRecorder.Normalize(prores).container);
        Assert.Contains("-profile:v 3", OutputRecorder.BuildArguments(prores, 1920, 1080, 29.97, Tc, false, null, "o"));

        var mp4 = new RecorderSettings { Container = RecordContainer.Mp4, AudioCodec = RecordAudioCodec.Pcm };
        Assert.Equal(RecordAudioCodec.Aac, OutputRecorder.Normalize(mp4).audio);
    }

    [Fact]
    public void FileName_ExpandsTokens_AndStripsInvalidChars()
    {
        var name = OutputRecorder.BuildFileName("{output}_{date}_{time}_{tc}", "Program: A/B",
            new DateTime(2026, 12, 24, 19, 5, 9), Tc);
        Assert.Equal("Program_ A_B_2026-12-24_19-05-09_10-20-30-04", name);
    }

    [Fact]
    public void Retime_SameBase_KeepsValue()
        => Assert.Equal(Tc, OutputRecorder.Retime(Tc, 29.97, 29.97));

    [Fact]
    public void Retime_ThirtyToSixty_DoublesFrames()
        => Assert.Equal(new Timecode(10, 20, 30, 8, true), OutputRecorder.Retime(Tc, 29.97, 59.94));

    [Fact]
    public void Retime_ToDropFrame_NeverLandsOnDroppedNumber()
    {
        // 25 fps 00:01:00:00 at 29.97 DF would be 00:01:00;00, which doesn't exist.
        var r = OutputRecorder.Retime(new Timecode(0, 1, 0, 0, false), 25, 29.97);
        Assert.False(r.DropFrame);   // source wasn't drop-frame, so neither is the result
        var df = OutputRecorder.Retime(new Timecode(0, 1, 0, 0, true), 25, 29.97);
        Assert.Equal(new Timecode(0, 1, 0, 2, true), df);
    }
}

public class AudioMixRingTests
{
    static unsafe void Write(AudioMixRing ring, object producer, float value, int frames)
    {
        var buf = new float[frames * 2];
        Array.Fill(buf, value);
        fixed (float* p = buf) ring.Write(producer, p, frames, 2, frames);
    }

    [Fact]
    public void TwoProducers_AreSummed()
    {
        var ring = new AudioMixRing();
        Write(ring, 1, 0.25f, 100);
        Write(ring, 2, 0.5f, 100);

        var outBuf = new float[(AudioMixRing.LatencyFrames + 100) * 2];
        ring.Read(outBuf, AudioMixRing.LatencyFrames + 100);
        Assert.Equal(0f,    outBuf[0]);                                   // latency headroom is silent
        Assert.Equal(0.75f, outBuf[AudioMixRing.LatencyFrames * 2], 3);   // then the mix
    }

    [Fact]
    public void Read_ClearsWhatItConsumed()
    {
        var ring = new AudioMixRing(capacityFrames: 8000);
        Write(ring, 1, 0.5f, 100);
        var a = new float[16000];
        ring.Read(a, 8000);
        ring.Read(a, 8000);   // wrapped around the ring: must be silence now
        Assert.All(a, v => Assert.Equal(0f, v));
    }
}

public class LtcReaderTests
{
    static float[] Ltc(Timecode start, int frames, double fps = 29.97, int rate = 48000)
    {
        var enc = new LtcEncoder();
        int per = (int)(rate / fps);
        var all = new float[per * frames];
        var tc = start;
        for (int i = 0; i < frames; i++)
        {
            enc.WriteFrame(tc, all.AsSpan(i * per, per));
            tc = tc.AddFrames(1, fps);
        }
        return all;
    }

    [Fact]
    public void LocksOnLtc_ThenTimesOut()
    {
        using var reader = new LtcReader();
        Assert.False(reader.IsLocked);

        reader.OnSamples(Ltc(new Timecode(1, 0, 0, 0, true), 10), 48000);
        Assert.True(reader.TryGetCurrent(out var tc, out _));
        Assert.True(tc.DropFrame);
        Assert.Equal(1, tc.Hours);
        Assert.InRange(tc.Frames, 9, 11);   // 10 frames fed; "now" is just after the last one

        Thread.Sleep(LtcReader.LockTimeout + TimeSpan.FromMilliseconds(100));
        Assert.False(reader.IsLocked);
    }
}
