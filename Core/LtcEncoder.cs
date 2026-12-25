using System;

namespace ShowCast.Core;

/// <summary>
/// Generates SMPTE LTC audio, one video frame at a time. Each call fills exactly the samples
/// that belong to one frame, so callers with a fractional samples-per-frame (48000/29.97 ≈ 1601.6)
/// pass a varying count and the signal stays locked to the frame count.
/// </summary>
public sealed class LtcEncoder
{
    readonly float _amplitude;
    float _level;

    /// <param name="amplitude">Peak level, 0–1. 0.25 ≈ −12 dBFS, a common LTC line level.</param>
    public LtcEncoder(float amplitude = 0.25f)
    {
        _amplitude = amplitude;
        _level     = amplitude;
    }

    public void WriteFrame(Timecode tc, Span<float> output)
    {
        UInt128 bits = LtcFrame.Encode(tc);
        int n = output.Length;
        for (int b = 0; b < LtcFrame.Bits; b++)
        {
            int start = (int)((long)b * n / LtcFrame.Bits);
            int mid   = (int)(((long)b * 2 + 1) * n / (LtcFrame.Bits * 2));
            int end   = (int)((long)(b + 1) * n / LtcFrame.Bits);
            bool one  = ((bits >> b) & 1) != 0;

            _level = -_level;                       // transition at every bit boundary
            for (int i = start; i < end; i++)
            {
                if (one && i == mid) _level = -_level;   // extra mid-cell transition for '1'
                output[i] = _level;
            }
        }
    }
}
