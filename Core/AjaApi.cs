using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace ShowCast.Core;

// P/Invoke declarations for ShowCastAjaAdapter.dll — the C wrapper around the AJA NTV2 SDK
// (source in Native/ShowCastAjaAdapter). The C API uses int (not bool) for every flag so
// there is no 1-byte C++ bool vs 4-byte Win32 BOOL marshaling mismatch.
static class AjaApiNative
{
    const string Dll = "ShowCastAjaAdapter";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int aja_api_version();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int aja_initialize();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void aja_shutdown();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int aja_device_count();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void aja_device_name(int index, byte[] buf, int bufLen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr aja_open(int deviceIndex, int width, int height, int fpsN, int fpsD,
                                           byte[] errBuf, int errBufLen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void aja_close(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int aja_submit_frame(IntPtr handle, IntPtr bgraPixels, int byteCount);
}

public static class AjaApi
{
    /// <summary>Must match AJA_ADAPTER_API_VERSION in Native/ShowCastAjaAdapter.</summary>
    internal const int ExpectedApiVersion = 2;

    static bool? _available;
    public static bool IsAvailable => _available ?? false;

    // Drop-frame frame rates map to integer fraction form (30000/1001, 60000/1001, 24000/1001).
    // All others are integer fps / 1.
    static readonly Dictionary<int, (int n, int d)> _fpsMap = new()
    {
        { 23976, (24000, 1001) },
        { 24000, (24,    1)    },
        { 25000, (25,    1)    },
        { 29970, (30000, 1001) },
        { 30000, (30,    1)    },
        { 50000, (50,    1)    },
        { 59940, (60000, 1001) },
        { 60000, (60,    1)    },
    };

    public static bool TryInitialize()
    {
        try
        {
            int version = AjaApiNative.aja_api_version();
            if (version != ExpectedApiVersion)
            {
                Console.Error.WriteLine(
                    $"[AJA] ShowCastAjaAdapter.dll API version {version}, expected {ExpectedApiVersion} — " +
                    "rebuild the adapter (Native/ShowCastAjaAdapter/build.ps1). AJA output disabled.");
                _available = false;
                return false;
            }

            bool ok = AjaApiNative.aja_initialize() != 0;
            _available = ok;
            if (!ok)
                Console.Error.WriteLine("[AJA] aja_initialize() failed — AJA output disabled.");
            return ok;
        }
        catch (DllNotFoundException)
        {
            Console.Error.WriteLine(
                "[AJA] ShowCastAjaAdapter.dll not found — AJA output disabled. " +
                "(Build it with Native/ShowCastAjaAdapter/build.ps1; see Docs/aja-integration.md)");
            _available = false;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            Console.Error.WriteLine(
                "[AJA] ShowCastAjaAdapter.dll is out of date — rebuild it. AJA output disabled.");
            _available = false;
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AJA] TryInitialize failed: {ex.Message}");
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
            int count = AjaApiNative.aja_device_count();
            var buf   = new byte[256];
            for (int i = 0; i < count; i++)
            {
                Array.Clear(buf);
                AjaApiNative.aja_device_name(i, buf, buf.Length);
                result.Add(CString(buf));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AJA] EnumerateDevices failed: {ex.Message}");
        }
        return result;
    }

    public static (int fpsN, int fpsD) GetFpsComponents(double fps)
    {
        int key = (int)Math.Round(fps * 1000);
        return _fpsMap.TryGetValue(key, out var pair) ? pair : ((int)Math.Round(fps), 1);
    }

    /// <summary>Opens and configures the device. Returns IntPtr.Zero and an error message on failure.</summary>
    internal static IntPtr Open(int deviceIndex, int w, int h, double fps, out string error)
    {
        var (n, d) = GetFpsComponents(fps);
        var err    = new byte[512];
        IntPtr handle = AjaApiNative.aja_open(deviceIndex, w, h, n, d, err, err.Length);
        error = handle == IntPtr.Zero ? CString(err) : string.Empty;
        return handle;
    }

    internal static void Close(IntPtr handle) => AjaApiNative.aja_close(handle);

    /// <summary>
    /// Queues one BGRA frame. Blocks until the card has room for it, which paces the
    /// caller to the output frame rate. Returns 0 on success, a negative code on failure.
    /// </summary>
    internal static int SubmitFrame(IntPtr handle, IntPtr pixels, int byteCount)
        => AjaApiNative.aja_submit_frame(handle, pixels, byteCount);

    static string CString(byte[] buf)
    {
        int len = Array.IndexOf(buf, (byte)0);
        return Encoding.UTF8.GetString(buf, 0, len < 0 ? buf.Length : len);
    }
}
