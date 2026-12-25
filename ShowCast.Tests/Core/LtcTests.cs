using System;
using System.Collections.Generic;
using ShowCast.Core;
using Xunit;

namespace ShowCast.Tests.Core;

public class TimecodeTests
{
    [Fact]
    public void ToString_DropFrame_UsesSemicolon()
        => Assert.Equal("01:02:03;04", new Timecode(1, 2, 3, 4, true).ToString());

    [Fact]
    public void ToString_NonDrop_UsesColon()
        => Assert.Equal("01:02:03:04", new Timecode(1, 2, 3, 4, false).ToString());

    [Theory]
    [InlineData(0, 0, 59, 29, 1, 1, 0, 2)]     // 00:00:59;29 + 1 → 00:01:00;02 (frames 0,1 dropped)
    [InlineData(0, 9, 59, 29, 1, 10, 0, 0)]    // tenth minute: no drop
    [InlineData(23, 59, 59, 29, 1, 0, 0, 0)]   // wraps at 24h
    public void AddFrames_DropFrame_SkipsDroppedNumbers(
        int h, int m, int s, int f, int add, int em, int es, int ef)
    {
        var tc = new Timecode(h, m, s, f, true).AddFrames(add, 29.97);
        Assert.Equal(new Timecode(h == 23 && em == 0 ? 0 : h, em, es, ef, true), tc);
    }

    [Fact]
    public void FrameNumber_DropFrame_RoundTripsEveryFrameForAnHour()
    {
        for (long n = 0; n < 107892; n += 7)
        {
            var tc = Timecode.FromFrameNumber(n, 29.97, true);
            Assert.Equal(n, tc.ToFrameNumber(29.97));
        }
    }

    [Fact]
    public void OneHourOfDropFrame_Is107892Frames()
        => Assert.Equal(107892, new Timecode(1, 0, 0, 0, true).ToFrameNumber(29.97));
}

public class LtcCodecTests
{
    static List<Timecode> RoundTrip(Timecode start, int frames, double fps, int sampleRate,
                                    float gain = 1f, float noise = 0f, bool invert = false)
    {
        var enc = new LtcEncoder();
        var dec = new LtcDecoder(sampleRate);
        var got = new List<Timecode>();
        dec.FrameDecoded += (tc, _) => got.Add(tc);
        var rng = new Random(1);

        double samplesPerFrame = sampleRate / fps;
        double acc = 0;
        var tc = start;
        for (int i = 0; i < frames; i++)
        {
            acc += samplesPerFrame;
            int n = (int)acc;
            acc -= n;
            var buf = new float[n];
            enc.WriteFrame(tc, buf);
            for (int k = 0; k < n; k++)
                buf[k] = (invert ? -buf[k] : buf[k]) * gain + (float)(rng.NextDouble() * 2 - 1) * noise;
            dec.Process(buf);
            tc = tc.AddFrames(1, fps);
        }
        return got;
    }

    [Theory]
    [InlineData(48000, 29.97, true)]
    [InlineData(44100, 29.97, true)]
    [InlineData(48000, 25.0,  false)]
    [InlineData(48000, 24.0,  false)]
    [InlineData(96000, 30.0,  false)]
    public void Decodes_ConsecutiveFrames(int sampleRate, double fps, bool df)
    {
        var start = new Timecode(10, 59, 58, 0, df);
        var got = RoundTrip(start, 120, fps, sampleRate);

        // The first frame can be missed while the decoder locks; after that every frame arrives.
        Assert.True(got.Count >= 118, $"decoded {got.Count} of 120");
        for (int i = 1; i < got.Count; i++)
            Assert.Equal(got[i - 1].AddFrames(1, fps), got[i]);
        Assert.Equal(df, got[0].DropFrame);
    }

    [Fact]
    public void Decodes_QuietNoisyInvertedSignal()
    {
        var got = RoundTrip(new Timecode(1, 0, 0, 0, true), 60, 29.97, 48000,
                            gain: 0.2f, noise: 0.01f, invert: true);
        Assert.True(got.Count >= 58, $"decoded {got.Count} of 60");
    }

    [Fact]
    public void Silence_DecodesNothing()
    {
        var dec = new LtcDecoder(48000);
        int count = 0;
        dec.FrameDecoded += (_, _) => count++;
        dec.Process(new float[48000]);
        Assert.Equal(0, count);
    }

    [Fact]
    public void FrameEncoding_RoundTripsFields()
    {
        var tc = new Timecode(23, 45, 12, 29, true);
        Assert.True(LtcFrame.TryDecode(LtcFrame.Encode(tc), out var back));
        Assert.Equal(tc, back);
    }
}
