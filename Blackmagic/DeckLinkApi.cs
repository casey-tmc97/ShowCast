// GUIDs verified against Desktop Video 15.3.1 (DeckLinkAPI64.dll) by binary
// inspection and live COM QI probing — no SDK header needed.
//
// Changed from original (SDK ≤ 10.x) values:
//   CDeckLinkIteratorClass CLSID: 36A5F770 → BA6C6F44  (old CLSID no longer registered)
//   IDeckLinkIterator IID:        7DBBBB11 → 50FB36CD  (old IID repurposed as Video Conversion CLSID)
//   IDeckLink IID:                C418FBDD              (unchanged)
//
// IDeckLinkOutput (IID CC5C8A6E) is the SDK 10.11 interface; its vtable order is taken
// verbatim from the SDK 10.11 DeckLinkAPI.h. Earlier revisions guessed the order (with
// audio methods interleaved), which made CreateVideoFrame call CreateAncillaryData and
// DisplayVideoFrameSync call ScheduleVideoFrame — so no video ever reached the card.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ShowCast.Blackmagic;

// ── CoClass ──────────────────────────────────────────────────────────────────

// CLSID for CDeckLinkIterator in Desktop Video 12+ / SDK 15.x
[ComImport, Guid("BA6C6F44-6DA5-4DCE-94AA-EE2D1372A676")]
class CDeckLinkIteratorClass { }

// ── COM Interfaces ───────────────────────────────────────────────────────────

// IDeckLinkIterator IID changed in Desktop Video 12+ (old 7DBBBB11 is now a Video Conversion CLSID)
[ComImport, Guid("50FB36CD-3063-4B73-BDBB-958087F2D8BA"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDeckLinkIterator
{
    [PreserveSig] int Next([MarshalAs(UnmanagedType.Interface)] out IDeckLink deckLinkInstance);
}

[ComImport, Guid("C418FBDD-0587-48ED-8FE5-640F0A14AF91"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDeckLink
{
    [PreserveSig] int GetModelName([MarshalAs(UnmanagedType.BStr)] out string modelName);
    [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.BStr)] out string displayName);
}

[ComImport, Guid("3F716FE0-F023-4111-BE5D-EF4414C05B17"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDeckLinkVideoFrame
{
    // Vtable order matches IDeckLinkVideoFrame in SDK IDL.
    [PreserveSig] int GetWidth();
    [PreserveSig] int GetHeight();
    [PreserveSig] int GetRowBytes();
    [PreserveSig] int GetPixelFormat();
    [PreserveSig] int GetFlags();
    [PreserveSig] int GetBytes(out IntPtr buffer);
    [PreserveSig] int GetTimecode(int format, out IntPtr timecode);
    [PreserveSig] int GetAncillaryData(out IntPtr ancillary);
}

[ComImport, Guid("69E2639F-40DA-4E19-B6F2-20ACE815C390"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDeckLinkMutableVideoFrame
{
    // IDeckLinkVideoFrame base methods must come first in vtable order.
    [PreserveSig] int GetWidth();
    [PreserveSig] int GetHeight();
    [PreserveSig] int GetRowBytes();
    [PreserveSig] int GetPixelFormat();
    [PreserveSig] int GetFlags();
    [PreserveSig] int GetBytes(out IntPtr buffer);
    [PreserveSig] int GetTimecode(int format, out IntPtr timecode);
    [PreserveSig] int GetAncillaryData(out IntPtr ancillary);
    // IDeckLinkMutableVideoFrame-specific methods.
    [PreserveSig] int SetFlags(int newFlags);
    [PreserveSig] int SetTimecode(int format, IntPtr timecode);
    [PreserveSig] int SetTimecodeFromComponents(int format, uint hours, uint minutes, uint secs, uint frames, int flags);
    [PreserveSig] int SetAncillaryData(IntPtr ancillary);
    [PreserveSig] int SetTimecodeUserBits(int format, uint userBits);
}

[ComImport, Guid("CC5C8A6E-3F2F-4B3A-87EA-FD78AF300564"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDeckLinkOutput
{
    // IID CC5C8A6E is the DeckLink SDK 10.11 IDeckLinkOutput (still served by Desktop Video 15.x).
    // Vtable order MUST match DeckLinkAPI.h from SDK 10.11 exactly — a copy ships with the
    // NDI 6 SDK at Examples/C++/NDIlib_Send_BMD/BMDSDK/Linux/include/DeckLinkAPI.h.
    // Only the methods up to DisplayVideoFrameSync are declared; later slots are unused.
    [PreserveSig] int DoesSupportVideoMode(int displayMode, int pixelFormat, int flags, out int result, out IntPtr resultDisplayMode);
    [PreserveSig] int GetDisplayModeIterator(out IntPtr iterator);
    [PreserveSig] int SetScreenPreviewCallback(IntPtr previewCallback);
    [PreserveSig] int EnableVideoOutput(int displayMode, int flags);
    [PreserveSig] int DisableVideoOutput();
    [PreserveSig] int SetVideoOutputFrameMemoryAllocator(IntPtr theAllocator);
    [PreserveSig] int CreateVideoFrame(int width, int height, int rowBytes, int pixelFormat, int flags,
        [MarshalAs(UnmanagedType.Interface)] out IDeckLinkMutableVideoFrame outFrame);
    [PreserveSig] int CreateAncillaryData(int pixelFormat, out IntPtr outBuffer);
    [PreserveSig] int DisplayVideoFrameSync([MarshalAs(UnmanagedType.Interface)] IDeckLinkVideoFrame theFrame);
}

// ── Static API ───────────────────────────────────────────────────────────────

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class DeckLinkApi
{
    public const int PixelFormat_8BitBGRA = 0x42475241; // 'BGRA'

    // Display mode 4CC constants (BMDDisplayMode, big-endian uint32).
    // Verify against DeckLinkAPI.idl if new resolutions are needed.
    static readonly Dictionary<(int w, int h, int fpsX1000), int> _modes = new()
    {
        { (1920, 1080, 23976), 0x32337073 }, // bmdModeHD1080p2398 '23ps'
        { (1920, 1080, 24000), 0x32347073 }, // bmdModeHD1080p24   '24ps'
        { (1920, 1080, 25000), 0x48703235 }, // bmdModeHD1080p25   'Hp25'
        { (1920, 1080, 29970), 0x48703239 }, // bmdModeHD1080p2997 'Hp29'
        { (1920, 1080, 30000), 0x48703330 }, // bmdModeHD1080p30   'Hp30'
        { (1920, 1080, 50000), 0x48703530 }, // bmdModeHD1080p50   'Hp50'
        { (1920, 1080, 59940), 0x48703539 }, // bmdModeHD1080p5994 'Hp59'
        { (1920, 1080, 60000), 0x48703630 }, // bmdModeHD1080p60   'Hp60'
        { (1280,  720, 50000), 0x68703530 }, // bmdModeHD720p50    'hp50'
        { (1280,  720, 59940), 0x68703539 }, // bmdModeHD720p5994  'hp59'
        { (1280,  720, 60000), 0x68703630 }, // bmdModeHD720p60    'hp60'
        { (3840, 2160, 23976), 0x346B3233 }, // bmdMode4K2160p2398 '4k23'
        { (3840, 2160, 24000), 0x346B3234 }, // bmdMode4K2160p24   '4k24'
        { (3840, 2160, 25000), 0x346B3235 }, // bmdMode4K2160p25   '4k25'
        { (3840, 2160, 29970), 0x346B3239 }, // bmdMode4K2160p2997 '4k29'
        { (3840, 2160, 30000), 0x346B3330 }, // bmdMode4K2160p30   '4k30'
        { (3840, 2160, 50000), 0x346B3530 }, // bmdMode4K2160p50   '4k50'
        { (3840, 2160, 59940), 0x346B3539 }, // bmdMode4K2160p5994 '4k59'
        { (3840, 2160, 60000), 0x346B3630 }, // bmdMode4K2160p60   '4k60'
    };

    static bool? _available;
    public static bool IsAvailable => _available ?? false;

    public static bool TryInitialize()
    {
        try
        {
            var iter = (IDeckLinkIterator)new CDeckLinkIteratorClass();
            Marshal.ReleaseComObject(iter);
            _available = true;
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[DeckLink] Driver not found — Blackmagic output disabled. ({ex.Message})");
            _available = false;
            return false;
        }
    }

    public static List<string> EnumerateDevices()
    {
        if (!IsAvailable) return [];
        var result = new List<string>();
        try
        {
            var iter = (IDeckLinkIterator)new CDeckLinkIteratorClass();
            try
            {
                while (iter.Next(out var device) == 0)
                {
                    device.GetDisplayName(out string name);
                    result.Add(name);
                    Marshal.ReleaseComObject(device);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(iter);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[DeckLink] EnumerateDevices failed: {ex.Message}");
        }
        return result;
    }

    public const int PixelFormat_8BitYUV  = 0x32767579; // '2vuy' (UYVY 4:2:2)

    // 1080i fallbacks for cards limited to 1.5G HD-SDI (e.g. original DeckLink SDI),
    // which cannot output 1080p above 30 fps. Keyed by field rate ×1000.
    static readonly Dictionary<int, int> _interlaced1080 = new()
    {
        { 50000, 0x48693530 }, // bmdModeHD1080i50   'Hi50'
        { 59940, 0x48693539 }, // bmdModeHD1080i5994 'Hi59'
        { 60000, 0x48693630 }, // bmdModeHD1080i6000 'Hi60'
    };

    /// <summary>
    /// Picks a display mode + pixel format the card actually supports for the requested
    /// raster. Prefers BGRA (no conversion); falls back to 8-bit YUV, and from 1080p50/59.94/60
    /// to 1080i at the same field rate. Returns false if nothing usable was found.
    /// <paramref name="frameRate"/> is the rate at which whole frames must be delivered.
    /// </summary>
    internal static bool TryResolveOutputFormat(IDeckLinkOutput output, int w, int h, double fps,
                                                out int displayMode, out int pixelFormat,
                                                out double frameRate, out string description)
    {
        int key = (int)Math.Round(fps * 1000);
        var candidates = new List<(int mode, double rate, string name)>();
        if (_modes.TryGetValue((w, h, key), out int p))
            candidates.Add((p, fps, $"{w}x{h}p{fps}"));
        if (w == 1920 && h == 1080 && _interlaced1080.TryGetValue(key, out int i))
            candidates.Add((i, fps / 2, $"1080i{fps}"));

        foreach (var (mode, rate, name) in candidates)
        {
            foreach (int pf in new[] { PixelFormat_8BitBGRA, PixelFormat_8BitYUV })
            {
                if (output.DoesSupportVideoMode(mode, pf, 0, out int support, out _) >= 0 && support != 0)
                {
                    displayMode = mode;
                    pixelFormat = pf;
                    frameRate   = rate;
                    description = $"{name} {(pf == PixelFormat_8BitBGRA ? "BGRA" : "8-bit YUV")}";
                    return true;
                }
            }
        }

        displayMode = 0; pixelFormat = 0; frameRate = 0;
        description = $"{w}x{h}@{fps} not supported by this device";
        return false;
    }

    public static int GetDisplayMode(int w, int h, double fps)
    {
        int key = (int)Math.Round(fps * 1000);
        if (_modes.TryGetValue((w, h, key), out int mode)) return mode;
        Console.Error.WriteLine(
            $"[DeckLink] No mode for {w}x{h}@{fps} — falling back to 1080p59.94");
        return 0x48703539; // bmdModeHD1080p5994
    }
}
