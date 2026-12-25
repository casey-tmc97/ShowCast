using System;

namespace ShowCast.Core;

/// <summary>
/// SMPTE timecode value. <see cref="DropFrame"/> follows the LTC drop-frame flag and selects
/// the ';' separator before frames (SMPTE convention for 29.97/59.94 drop-frame).
/// </summary>
public readonly record struct Timecode(int Hours, int Minutes, int Seconds, int Frames, bool DropFrame)
{
    public override string ToString() =>
        $"{Hours:00}:{Minutes:00}:{Seconds:00}{(DropFrame ? ';' : ':')}{Frames:00}";

    /// <summary>Nominal integer frame rate used for counting (30 for 29.97, 60 for 59.94).</summary>
    public static int NominalRate(double fps) => (int)Math.Round(fps);

    /// <summary>True when <paramref name="fps"/> is a 1000/1001 rate that supports drop-frame counting.</summary>
    public static bool SupportsDropFrame(double fps)
    {
        int r = (int)Math.Round(fps * 1000);
        return r == 29970 || r == 59940;
    }

    /// <summary>Frame count since 00:00:00:00 at the given rate.</summary>
    public long ToFrameNumber(double fps)
    {
        int nominal = NominalRate(fps);
        long totalMinutes = Hours * 60L + Minutes;
        long frames = ((totalMinutes * 60) + Seconds) * nominal + Frames;
        if (DropFrame && SupportsDropFrame(fps))
        {
            int drop = nominal / 15;          // 2 for 29.97, 4 for 59.94
            frames -= drop * (totalMinutes - totalMinutes / 10);
        }
        return frames;
    }

    /// <summary>Builds a timecode from a frame count since midnight; wraps at 24 hours.</summary>
    public static Timecode FromFrameNumber(long frameNumber, double fps, bool dropFrame)
    {
        int nominal = NominalRate(fps);
        dropFrame &= SupportsDropFrame(fps);

        long framesPerDay = dropFrame
            ? 144L * (10L * 60 * nominal - 9 * (nominal / 15))   // 2589408 @ 29.97 DF
            : 24L * 3600 * nominal;
        frameNumber %= framesPerDay;
        if (frameNumber < 0) frameNumber += framesPerDay;

        if (dropFrame)
        {
            int  drop            = nominal / 15;
            long framesPer10Min  = 10L * 60 * nominal - 9 * drop;   // 17982 @ 29.97
            long framesPerMin    = 60L * nominal - drop;            // 1798  @ 29.97
            long d = frameNumber / framesPer10Min;
            long m = frameNumber % framesPer10Min;
            frameNumber += m > drop
                ? 9 * drop * d + drop * ((m - drop) / framesPerMin)
                : 9 * drop * d;
        }

        int ff = (int)(frameNumber % nominal);
        long totalSeconds = frameNumber / nominal;
        int ss = (int)(totalSeconds % 60);
        int mm = (int)(totalSeconds / 60 % 60);
        int hh = (int)(totalSeconds / 3600 % 24);
        return new Timecode(hh, mm, ss, ff, dropFrame);
    }

    public Timecode AddFrames(long frames, double fps) =>
        FromFrameNumber(ToFrameNumber(fps) + frames, fps, DropFrame);

    /// <summary>Time-of-day timecode, used as a fallback when no LTC is present.</summary>
    public static Timecode FromTimeOfDay(TimeSpan tod, double fps)
    {
        bool df = SupportsDropFrame(fps);
        // Real elapsed time → frame count at the true (fractional) rate.
        long frames = (long)Math.Floor(tod.TotalSeconds * (df ? fps : NominalRate(fps)));
        return FromFrameNumber(frames, fps, df);
    }
}
