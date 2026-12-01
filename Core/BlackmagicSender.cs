using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using ShowCast.Blackmagic;
using ShowCast.Engine;
using SkiaSharp;

namespace ShowCast.Core;

/// <summary>
/// Owns one DeckLink output instance and streams the live page on a background thread.
/// DisplayVideoFrameSync does not block on all cards, so the loop paces itself to the
/// output frame rate. Cards without BGRA support (e.g. original DeckLink SDI) get frames
/// converted to 8-bit UYVY (BT.709).
/// </summary>
public sealed class BlackmagicSender : IDisposable
{
    readonly OutputState             _output;
    readonly int                     _w, _h, _stride;
    readonly byte[]                  _buffer;
    readonly GCHandle                _pin;
    readonly VideoFrameRegistry      _videoRegistry;

    IDeckLinkOutput?             _deckLinkOutput;
    IDeckLinkMutableVideoFrame?  _frame;
    Thread?                      _thread;
    int                          _pixelFormat;
    double                       _frameRate;

    /// <summary>Snapshot of the config this sender was built from; a change requires a restart.</summary>
    public string ConfigKey { get; }

    volatile bool _running = true;

    // Transition + animation state (background-thread-only)
    Page?    _prevLive;
    Page?    _fromPage;
    DateTime _transStartTime;
    DateTime _pageStartTime;

    public BlackmagicSender(OutputState output, IReadOnlyList<AudioDestination> audioDestinations,
                            Func<string, NdiSender?>? ndiLookup = null)
    {
        _output  = output;
        _w       = output.Config.Width;
        _h       = output.Config.Height;
        _stride  = _w * 4;
        _buffer  = new byte[_stride * _h];
        _pin     = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
        _videoRegistry = new VideoFrameRegistry(audioDestinations, ndiLookup: ndiLookup);
        output.VideoRegistry = _videoRegistry;
        ConfigKey = KeyFor(output.Config);

        if (!DeckLinkApi.IsAvailable) return;

        // All DeckLink COM objects are created, used and released on this one MTA thread.
        // Creating them on the UI (STA) thread and calling them from a worker thread made
        // every frame call fail silently — the card opened but never produced a signal.
        _thread = new Thread(SendLoop)
        {
            Name         = $"DeckLink:{output.Config.Name}",
            IsBackground = true
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    bool OpenDevice()
    {
        var output = _output;

        // Resolve device by name; fall back to first device if serial not found.
        var devices = DeckLinkApi.EnumerateDevices();
        int deviceIndex = devices.IndexOf(output.Config.DeviceSerial);
        if (deviceIndex < 0 && devices.Count > 0) deviceIndex = 0;
        if (deviceIndex < 0)
        {
            Console.Error.WriteLine($"[DeckLink:{output.Config.Name}] No DeckLink device found.");
            return false;
        }

        // Walk the iterator to the chosen device.
        var iter  = (IDeckLinkIterator)new CDeckLinkIteratorClass();
        IDeckLink? card = null;
        for (int i = 0; iter.Next(out var dev) == 0; i++)
        {
            if (i == deviceIndex) { card = dev; break; }
            Marshal.ReleaseComObject(dev);
        }
        Marshal.ReleaseComObject(iter);

        if (card is null)
        {
            Console.Error.WriteLine($"[DeckLink:{output.Config.Name}] Could not acquire device.");
            return false;
        }

        _deckLinkOutput = card as IDeckLinkOutput;

        // card and _deckLinkOutput share the same RCW — releasing card would destroy
        // _deckLinkOutput. Only release card when QI failed (we won't use it again).
        if (_deckLinkOutput is null)
        {
            Marshal.ReleaseComObject(card);
            Console.Error.WriteLine($"[DeckLink:{output.Config.Name}] Device has no output capability.");
            return false;
        }

        if (!DeckLinkApi.TryResolveOutputFormat(_deckLinkOutput, _w, _h, output.Config.FrameRate,
                out int displayMode, out _pixelFormat, out _frameRate, out string fmtDesc))
        {
            Console.Error.WriteLine($"[DeckLink:{output.Config.Name}] {fmtDesc}");
            Marshal.ReleaseComObject(_deckLinkOutput);
            _deckLinkOutput = null;
            return false;
        }
        Console.Error.WriteLine($"[DeckLink:{output.Config.Name}] Output on '{devices[deviceIndex]}' as {fmtDesc}");

        int hr = _deckLinkOutput.EnableVideoOutput(displayMode, 0 /* bmdVideoOutputFlagDefault */);
        if (hr < 0)
        {
            Console.Error.WriteLine($"[DeckLink:{output.Config.Name}] EnableVideoOutput failed: 0x{hr:X8}" +
                (hr == unchecked((int)0x80070005) ? " (device in use by another application)" : ""));
            Marshal.ReleaseComObject(_deckLinkOutput);
            _deckLinkOutput = null;
            return false;
        }

        int frameRowBytes = _pixelFormat == DeckLinkApi.PixelFormat_8BitBGRA ? _stride : _w * 2;
        hr = _deckLinkOutput.CreateVideoFrame(_w, _h, frameRowBytes, _pixelFormat, 0, out _frame);
        if (hr < 0)
        {
            Console.Error.WriteLine($"[DeckLink:{output.Config.Name}] CreateVideoFrame failed: 0x{hr:X8}");
            _deckLinkOutput.DisableVideoOutput();
            Marshal.ReleaseComObject(_deckLinkOutput);
            _deckLinkOutput = null;
            return false;
        }

        return true;
    }

    void CloseDevice()
    {
        if (_deckLinkOutput is not null)
        {
            try { _deckLinkOutput.DisableVideoOutput(); } catch { }
            Marshal.ReleaseComObject(_deckLinkOutput);
            _deckLinkOutput = null;
        }
        if (_frame is not null)
        {
            Marshal.ReleaseComObject(_frame);
            _frame = null;
        }
    }

    // ── Send loop (background thread) ─────────────────────────────────────────

    void SendLoop()
    {
        try
        {
            if (OpenDevice()) RunFrames();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[DeckLink:{_output.Config.Name}] output thread failed: {ex}");
        }
        finally
        {
            CloseDevice();
        }
    }

    void RunFrames()
    {
        var deckLinkOutput = _deckLinkOutput!;
        var videoFrame     = (IDeckLinkVideoFrame)_frame!; // QI once, on this thread
        int errorCount     = 0;

        var    clock     = System.Diagnostics.Stopwatch.StartNew();
        double frameMs   = 1000.0 / (_frameRate > 0 ? _frameRate : 30);
        double nextDueMs = 0;

        while (_running)
        {
            try
            {
                // Pace to the output frame rate (DisplayVideoFrameSync may return immediately).
                double waitMs = nextDueMs - clock.Elapsed.TotalMilliseconds;
                if (waitMs > 1) Thread.Sleep((int)waitMs);
                nextDueMs = Math.Max(nextDueMs + frameMs, clock.Elapsed.TotalMilliseconds - frameMs);

                DetectPageChange();
                RenderFrame();

                _frame!.GetBytes(out IntPtr ptr);
                if (_pixelFormat == DeckLinkApi.PixelFormat_8BitBGRA)
                    Marshal.Copy(_buffer, 0, ptr, _buffer.Length);
                else
                    ConvertBgraToUyvy(_buffer, ptr, _w, _h);

                int hr = deckLinkOutput.DisplayVideoFrameSync(videoFrame);
                if (hr < 0 && errorCount++ % 300 == 0)
                    Console.Error.WriteLine(
                        $"[DeckLink:{_output.Config.Name}] DisplayVideoFrameSync failed: 0x{hr:X8} (x{errorCount})");
            }
            catch (Exception ex)
            {
                if (errorCount++ % 300 == 0)
                    Console.Error.WriteLine(
                        $"[DeckLink:{_output.Config.Name}] frame error (x{errorCount}): {ex.GetType().Name}: {ex.Message}");
                Thread.Sleep(33);
            }
        }
    }

    void DetectPageChange()
    {
        var currentLive = _output.LivePage;
        if (currentLive == _prevLive) return;

        bool skipAnims = _output.PendingSkipEntryAnimations;
        bool hasTransition = !skipAnims
                          && _prevLive is not null && currentLive is not null
                          && _output.PendingTransitionType != TransitionType.Cut
                          && _output.PendingTransitionDuration > 0;

        _fromPage      = hasTransition ? _prevLive : null;
        _pageStartTime = skipAnims ? DateTime.UtcNow.AddSeconds(-10) : DateTime.UtcNow;
        if (hasTransition) _transStartTime = DateTime.UtcNow;
        _prevLive = currentLive;
        _videoRegistry.UpdateSlide(currentLive);
    }

    void RenderFrame()
    {
        var info = new SKImageInfo(_w, _h, SKColorType.Bgra8888);

        if (_fromPage is not null && _output.LivePage is not null)
        {
            double trans = (DateTime.UtcNow - _transStartTime).TotalMilliseconds;
            float  prog  = _output.PendingTransitionDuration > 0
                ? (float)(trans / _output.PendingTransitionDuration) : 1f;

            if (prog < 1f)
            {
                using var surface = SKSurface.Create(info, _pin.AddrOfPinnedObject(), _stride);
                TransitionCompositor.Composite(surface.Canvas, _fromPage, _output.LivePage,
                    _output.Roles, _output.PendingTransitionType,
                    prog, _output.PendingTransitionEasing, _w, _h, trans);
                return;
            }
            _fromPage      = null;
            _pageStartTime = DateTime.UtcNow;
        }

        if (_output.LivePage is { } page)
        {
            double elapsed = (DateTime.UtcNow - _pageStartTime).TotalMilliseconds;
            using var surface = SKSurface.Create(info, _pin.AddrOfPinnedObject(), _stride);
            PageRenderer.Render(surface.Canvas, page, _output.Roles, _w, _h, elapsed,
                                getVideoFrame: _videoRegistry.TryGetFrame);
        }
        else
        {
            Array.Clear(_buffer);
        }
    }

    public static string KeyFor(OutputConfig c) =>
        $"{c.DeviceSerial}|{c.Width}x{c.Height}@{c.FrameRate}";

    /// <summary>BGRA (premultiplied, treated as over black) → UYVY 4:2:2, BT.709 video range.</summary>
    static unsafe void ConvertBgraToUyvy(byte[] src, IntPtr dst, int w, int h)
    {
        fixed (byte* s0 = src)
        {
            byte* sBase = s0;
            byte* dBase = (byte*)dst;
            System.Threading.Tasks.Parallel.For(0, h, y =>
            {
                byte* s = sBase + (long)y * w * 4;
                byte* d = dBase + (long)y * w * 2;
                for (int x = 0; x + 1 < w; x += 2, s += 8, d += 4)
                {
                    int b0 = s[0], g0 = s[1], r0 = s[2];
                    int b1 = s[4], g1 = s[5], r1 = s[6];
                    int r = (r0 + r1) >> 1, g = (g0 + g1) >> 1, b = (b0 + b1) >> 1;
                    d[0] = (byte)(128 + ((-26 * r -  87 * g + 112 * b + 128) >> 8)); // Cb
                    d[1] = (byte)( 16 + (( 47 * r0 + 157 * g0 + 16 * b0 + 128) >> 8)); // Y0
                    d[2] = (byte)(128 + ((112 * r - 102 * g -  10 * b + 128) >> 8)); // Cr
                    d[3] = (byte)( 16 + (( 47 * r1 + 157 * g1 + 16 * b1 + 128) >> 8)); // Y1
                }
            });
        }
    }

    // ── Disposal ──────────────────────────────────────────────────────────────

    public void Dispose()
    {
        _running = false;
        // The send thread releases the DeckLink objects itself (CloseDevice) on exit.
        // Wait for it so the pinned buffer isn't freed while a frame is being rendered.
        _thread?.Join(2000);

        _output.VideoRegistry = null;
        _videoRegistry.Dispose();
        _pin.Free();
    }
}
