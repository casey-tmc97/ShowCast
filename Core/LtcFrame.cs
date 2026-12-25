using System;

namespace ShowCast.Core;

/// <summary>
/// SMPTE 12M linear timecode frame layout: 80 bits, transmitted bit 0 first.
/// Bit i of the <see cref="UInt128"/> is bit i of the frame.
/// </summary>
public static class LtcFrame
{
    public const int Bits = 80;

    /// <summary>Sync word (bits 64–79) as transmitted: 0011 1111 1111 1101, bit 64 first.</summary>
    public const ushort SyncWord = 0xBFFC;

    public static UInt128 Encode(Timecode tc)
    {
        UInt128 f = 0;
        void Put(int pos, int value, int width)
        {
            for (int i = 0; i < width; i++)
                if (((value >> i) & 1) != 0) f |= (UInt128)1 << (pos + i);
        }

        Put(0,  tc.Frames  % 10, 4);
        Put(8,  tc.Frames  / 10, 2);
        Put(10, tc.DropFrame ? 1 : 0, 1);
        Put(16, tc.Seconds % 10, 4);
        Put(24, tc.Seconds / 10, 3);
        Put(32, tc.Minutes % 10, 4);
        Put(40, tc.Minutes / 10, 3);
        Put(48, tc.Hours   % 10, 4);
        Put(56, tc.Hours   / 10, 2);
        f |= (UInt128)SyncWord << 64;

        // Polarity-correction bit (bit 27 at 30 fps): keeps the count of zero bits even so every
        // frame starts on the same polarity.
        int ones = 0;
        for (int i = 0; i < Bits; i++) if (((f >> i) & 1) != 0) ones++;
        if (ones % 2 != 0) f |= (UInt128)1 << 27;
        return f;
    }

    /// <summary>Decodes the BCD fields; returns false if any digit is out of range.</summary>
    public static bool TryDecode(UInt128 f, out Timecode tc)
    {
        int Get(int pos, int width) => (int)((f >> pos) & (((UInt128)1 << width) - 1));

        int fu = Get(0, 4),  ft = Get(8, 2);
        int su = Get(16, 4), st = Get(24, 3);
        int mu = Get(32, 4), mt = Get(40, 3);
        int hu = Get(48, 4), ht = Get(56, 2);
        bool drop = Get(10, 1) == 1;

        tc = default;
        if (fu > 9 || su > 9 || mu > 9 || hu > 9) return false;
        int frames = ft * 10 + fu, seconds = st * 10 + su, minutes = mt * 10 + mu, hours = ht * 10 + hu;
        if (frames > 59 || seconds > 59 || minutes > 59 || hours > 23) return false;

        tc = new Timecode(hours, minutes, seconds, frames, drop);
        return true;
    }
}
