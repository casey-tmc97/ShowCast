using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;

namespace ShowCast.Core;

/// <summary>Mono samples from the LTC channel, delivered on the source's own thread.</summary>
public delegate void LtcSamplesHandler(ReadOnlySpan<float> mono, int sampleRate);

public interface ILtcAudioSource : IDisposable
{
    /// <summary>Last connection problem, or null while healthy.</summary>
    string? Error { get; }
}

/// <summary>Receives an NDI source audio-only and forwards one channel.</summary>
public sealed class NdiLtcSource : ILtcAudioSource
{
    readonly string            _sourceName;
    readonly int               _channel;
    readonly LtcSamplesHandler _handler;
    readonly Thread            _thread;
    volatile bool              _running = true;

    public string? Error { get; private set; }

    public NdiLtcSource(string sourceName, int channel, LtcSamplesHandler handler)
    {
        _sourceName = sourceName;
        _channel    = channel;
        _handler    = handler;
        _thread = new Thread(Run) { Name = "LTC:NDI", IsBackground = true };
        _thread.Start();
    }

    /// <summary>Names of NDI sources visible on the network, after waiting up to <paramref name="waitMs"/>.</summary>
    public static List<string> ListSources(int waitMs = 1500)
    {
        var result = new List<string>();
        if (!NewTek.NDIlib.IsAvailable) return result;
        var create = new NewTek.NDIlib.find_create_t { show_local_sources = true };
        IntPtr finder = NewTek.NDIlib.find_create_v2(ref create);
        if (finder == IntPtr.Zero) return result;
        try
        {
            NewTek.NDIlib.find_wait_for_sources(finder, (uint)waitMs);
            result.AddRange(CurrentSources(finder).Keys);
        }
        finally { NewTek.NDIlib.find_destroy(finder); }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    static Dictionary<string, NewTek.NDIlib.source_t> CurrentSources(IntPtr finder)
    {
        var map = new Dictionary<string, NewTek.NDIlib.source_t>();
        IntPtr arr = NewTek.NDIlib.find_get_current_sources(finder, out uint count);
        int size = Marshal.SizeOf<NewTek.NDIlib.source_t>();
        for (int i = 0; i < count; i++)
        {
            var src  = Marshal.PtrToStructure<NewTek.NDIlib.source_t>(arr + i * size);
            var name = Marshal.PtrToStringUTF8(src.p_ndi_name);
            if (!string.IsNullOrEmpty(name)) map[name] = src;
        }
        return map;
    }

    void Run()
    {
        if (!NewTek.NDIlib.IsAvailable) { Error = "NDI runtime not installed"; return; }

        var create = new NewTek.NDIlib.find_create_t { show_local_sources = true };
        IntPtr finder = NewTek.NDIlib.find_create_v2(ref create);
        IntPtr recv   = IntPtr.Zero;
        float[] mono  = Array.Empty<float>();
        try
        {
            // The finder owns the source_t strings, so it stays alive while the receiver connects.
            while (_running && recv == IntPtr.Zero)
            {
                NewTek.NDIlib.find_wait_for_sources(finder, 1000);
                if (CurrentSources(finder).TryGetValue(_sourceName, out var src))
                {
                    var rc = new NewTek.NDIlib.recv_create_v3_t
                    {
                        source_to_connect_to = src,
                        color_format         = NewTek.NDIlib.RecvColorFormat_Fastest,
                        bandwidth            = NewTek.NDIlib.RecvBandwidth_AudioOnly,
                        allow_video_fields   = false,
                    };
                    recv  = NewTek.NDIlib.recv_create_v3(ref rc);
                    Error = recv == IntPtr.Zero ? "Could not connect to NDI source" : null;
                }
                else Error = $"NDI source '{_sourceName}' not found";
            }

            var frame = new NewTek.NDIlib.audio_frame_v2_t();
            while (_running)
            {
                int type = NewTek.NDIlib.recv_capture_v2(recv, IntPtr.Zero, ref frame, IntPtr.Zero, 500);
                if (type != NewTek.NDIlib.FrameType_Audio) continue;
                try
                {
                    if (_channel >= frame.no_channels)
                    {
                        Error = $"Channel {_channel + 1} not present (source has {frame.no_channels})";
                        continue;
                    }
                    Error = null;
                    if (mono.Length < frame.no_samples) mono = new float[frame.no_samples];
                    // v2 audio is planar float: channel N starts N strides into the buffer.
                    Marshal.Copy(frame.p_data + _channel * frame.channel_stride_in_bytes, mono, 0, frame.no_samples);
                    _handler(mono.AsSpan(0, frame.no_samples), frame.sample_rate);
                }
                finally { NewTek.NDIlib.recv_free_audio_v2(recv, ref frame); }
            }
        }
        catch (Exception ex) { Error = ex.Message; }
        finally
        {
            if (recv   != IntPtr.Zero) NewTek.NDIlib.recv_destroy(recv);
            if (finder != IntPtr.Zero) NewTek.NDIlib.find_destroy(finder);
        }
    }

    public void Dispose()
    {
        _running = false;
        _thread.Join(1500);
    }
}

/// <summary>Records one input channel of an ASIO driver.</summary>
public sealed class AsioLtcSource : ILtcAudioSource
{
    static readonly int[] PreferredRates = [48000, 44100, 96000, 88200];

    readonly string            _driver;
    readonly int               _channel;
    readonly LtcSamplesHandler _handler;
    readonly Thread            _thread;
    readonly ManualResetEventSlim _stop = new();
    float[] _buf = Array.Empty<float>();
    int     _rate;

    public string? Error { get; private set; }

    /// <summary>Input channel names of the driver this source opened (empty until it opens).</summary>
    public IReadOnlyList<string> ChannelNames { get; private set; } = Array.Empty<string>();
    public string DriverName => _driver;

    public AsioLtcSource(string driver, int channel, LtcSamplesHandler handler)
    {
        _driver  = driver;
        _channel = channel;
        _handler = handler;
        // ASIO drivers are COM objects: create, start, stop and release them on one STA thread.
        _thread = new Thread(Run) { Name = "LTC:ASIO", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public static string[] DriverNames()
    {
        try { return AsioOut.GetDriverNames(); }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>Opens the driver briefly to read its input channel names. Fails (empty) while it is in use.</summary>
    public static List<string> QueryChannelNames(string driver)
    {
        var names = new List<string>();
        var t = new Thread(() =>
        {
            try
            {
                using var asio = new AsioOut(driver);
                for (int i = 0; i < asio.DriverInputChannelCount; i++)
                    names.Add(asio.AsioInputChannelName(i));
            }
            catch { /* driver busy or missing */ }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(3000);
        return names;
    }

    void Run()
    {
        AsioOut? asio = null;
        try
        {
            asio = new AsioOut(_driver);
            var names = new List<string>();
            for (int i = 0; i < asio.DriverInputChannelCount; i++)
                names.Add(asio.AsioInputChannelName(i));
            ChannelNames = names;

            if (_channel >= asio.DriverInputChannelCount)
            {
                Error = $"Channel {_channel + 1} not present (driver has {asio.DriverInputChannelCount} inputs)";
                return;
            }

            _rate = Array.Find(PreferredRates, r => asio.IsSampleRateSupported(r));
            if (_rate == 0) { Error = "Driver supports none of 44.1/48/88.2/96 kHz"; return; }

            asio.InputChannelOffset = _channel;
            asio.AudioAvailable    += OnAudio;
            asio.InitRecordAndPlayback(null, 1, _rate);
            asio.Play();
            Error = null;
            _stop.Wait();
            asio.Stop();
        }
        catch (Exception ex) { Error = $"ASIO: {ex.Message}"; }
        finally { asio?.Dispose(); }
    }

    void OnAudio(object? sender, AsioAudioAvailableEventArgs e)
    {
        if (_buf.Length < e.SamplesPerBuffer) _buf = new float[e.SamplesPerBuffer];
        int n = e.GetAsInterleavedSamples(_buf);   // one recorded channel → already mono
        _handler(_buf.AsSpan(0, n), _rate);
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join(2000);
    }
}
