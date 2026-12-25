using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace NewTek;

/// <summary>
/// Minimal P/Invoke wrapper for the NDI 6 native SDK.
/// All entry points match NDIlib_* in Processing.NDI.Lib.x64.dll.
/// </summary>
public static class NDIlib
{
    const string Dll = "Processing.NDI.Lib.x64";

    public const int FourCC_BGRA             = 0x41524742;
    public const int FrameFormat_Progressive = 1;

    // Probe order: exe dir, exe/NDI subdir (copied from project), then SDK/Runtime installs
    static readonly string[] _searchPaths;

    static NDIlib()
    {
        var exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
        _searchPaths =
        [
            exeDir,
            Path.Combine(exeDir, "NDI"),
            @"C:\Program Files\NDI\NDI 6 Runtime\v6",
            @"C:\Program Files\NDI\NDI 6 SDK\Bin\x64",
        ];
        NativeLibrary.SetDllImportResolver(typeof(NDIlib).Assembly, Resolve);
    }

    static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != Dll) return IntPtr.Zero;

        foreach (var dir in _searchPaths)
        {
            var full = Path.Combine(dir, Dll + ".dll");
            if (File.Exists(full) && NativeLibrary.TryLoad(full, out var handle))
                return handle;
        }

        // Fall back to default OS resolution
        NativeLibrary.TryLoad(Dll, assembly, searchPath, out var fallback);
        return fallback;
    }

    // ── Availability ──────────────────────────────────────────────────────────

    static bool? _available;

    /// <summary>True once initialize() has succeeded; false if the DLL is missing.</summary>
    public static bool IsAvailable => _available ?? false;

    /// <summary>
    /// Call once at startup. Returns false (and logs) if the NDI runtime is not installed;
    /// the app continues running — NDI outputs will simply stay dark.
    /// </summary>
    public static bool TryInitialize()
    {
        try
        {
            _available = initialize();
            return _available.Value;
        }
        catch (DllNotFoundException ex)
        {
            Console.Error.WriteLine($"[NDI] Runtime not found — NDI output disabled. ({ex.Message})");
            _available = false;
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NDI] initialize() failed: {ex.Message}");
            _available = false;
            return false;
        }
    }

    // ── Structs ───────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    public struct send_create_t
    {
        public IntPtr p_ndi_name;
        public IntPtr p_groups;
        [MarshalAs(UnmanagedType.U1)] public bool clock_video;
        [MarshalAs(UnmanagedType.U1)] public bool clock_audio;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct video_frame_v2_t
    {
        public int    xres;
        public int    yres;
        public int    FourCC;
        public int    frame_rate_N;
        public int    frame_rate_D;
        public float  picture_aspect_ratio;
        public int    frame_format_type;
        private int   _pad;               // align timecode to 8 bytes
        public long   timecode;
        public IntPtr p_data;
        public int    line_stride_in_bytes;
        private int   _pad2;              // align p_metadata to 8 bytes
        public IntPtr p_metadata;
        public long   timestamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct audio_frame_v2_t
    {
        public int    sample_rate;
        public int    no_channels;
        public int    no_samples;
        private int   _pad;               // align timecode to 8 bytes
        public long   timecode;
        public IntPtr p_data;             // float* planar
        public int    channel_stride_in_bytes;
        private int   _pad2;              // align p_metadata to 8 bytes
        public IntPtr p_metadata;
        public long   timestamp;
    }

    // ── Initialisation ────────────────────────────────────────────────────────

    [DllImport(Dll, EntryPoint = "NDIlib_initialize")]
    public static extern bool initialize();

    [DllImport(Dll, EntryPoint = "NDIlib_destroy")]
    public static extern void destroy();

    // ── Send ──────────────────────────────────────────────────────────────────

    [DllImport(Dll, EntryPoint = "NDIlib_send_create")]
    public static extern IntPtr send_create(ref send_create_t p_create_settings);

    [DllImport(Dll, EntryPoint = "NDIlib_send_destroy")]
    public static extern void send_destroy(IntPtr p_instance);

    [DllImport(Dll, EntryPoint = "NDIlib_send_send_video_v2")]
    public static extern void send_send_video_v2(IntPtr p_instance,
                                                  ref video_frame_v2_t p_video_data);

    [DllImport(Dll, EntryPoint = "NDIlib_send_get_no_connections")]
    public static extern int send_get_no_connections(IntPtr p_instance, uint timeout_in_ms);

    [DllImport(Dll, EntryPoint = "NDIlib_send_send_audio_v2")]
    public static extern void send_send_audio_v2(IntPtr p_instance,
                                                  ref audio_frame_v2_t p_audio_data);

    // ── Find ──────────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    public struct find_create_t
    {
        [MarshalAs(UnmanagedType.U1)] public bool show_local_sources;
        public IntPtr p_groups;
        public IntPtr p_extra_ips;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct source_t
    {
        public IntPtr p_ndi_name;
        public IntPtr p_url_address;
    }

    [DllImport(Dll, EntryPoint = "NDIlib_find_create_v2")]
    public static extern IntPtr find_create_v2(ref find_create_t p_create_settings);

    [DllImport(Dll, EntryPoint = "NDIlib_find_destroy")]
    public static extern void find_destroy(IntPtr p_instance);

    /// <summary>Returns a pointer to an array of <see cref="source_t"/> owned by the finder.</summary>
    [DllImport(Dll, EntryPoint = "NDIlib_find_get_current_sources")]
    public static extern IntPtr find_get_current_sources(IntPtr p_instance, out uint p_no_sources);

    [DllImport(Dll, EntryPoint = "NDIlib_find_wait_for_sources")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool find_wait_for_sources(IntPtr p_instance, uint timeout_in_ms);

    // ── Receive ───────────────────────────────────────────────────────────────

    public const int RecvColorFormat_Fastest = 100;
    public const int RecvBandwidth_AudioOnly = 10;

    public const int FrameType_None   = 0;
    public const int FrameType_Video  = 1;
    public const int FrameType_Audio  = 2;
    public const int FrameType_Error  = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct recv_create_v3_t
    {
        public source_t source_to_connect_to;
        public int      color_format;
        public int      bandwidth;
        [MarshalAs(UnmanagedType.U1)] public bool allow_video_fields;
        public IntPtr   p_ndi_recv_name;
    }

    [DllImport(Dll, EntryPoint = "NDIlib_recv_create_v3")]
    public static extern IntPtr recv_create_v3(ref recv_create_v3_t p_create_settings);

    [DllImport(Dll, EntryPoint = "NDIlib_recv_destroy")]
    public static extern void recv_destroy(IntPtr p_instance);

    /// <summary>Video and metadata pointers are passed as null so only audio is captured.</summary>
    [DllImport(Dll, EntryPoint = "NDIlib_recv_capture_v2")]
    public static extern int recv_capture_v2(IntPtr p_instance, IntPtr p_video_data,
                                             ref audio_frame_v2_t p_audio_data,
                                             IntPtr p_metadata, uint timeout_in_ms);

    [DllImport(Dll, EntryPoint = "NDIlib_recv_free_audio_v2")]
    public static extern void recv_free_audio_v2(IntPtr p_instance, ref audio_frame_v2_t p_audio_data);
}
