using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using ShowCast.Engine;
using SkiaSharp;

namespace ShowCast.Core;

/// <summary>
/// Owns one AJA output and streams the live page on a background thread.
/// The device is opened, fed and closed on that one thread. aja_submit_frame blocks
/// until the card has room for the frame, so the card's clock paces the loop.
/// </summary>
public sealed class AjaSender : IDisposable
{
    readonly OutputState        _output;
    readonly int                _w, _h, _stride;
    readonly byte[]             _buffer;
    readonly GCHandle           _pin;
    readonly VideoFrameRegistry _videoRegistry;

    IntPtr  _handle;
    Thread? _thread;

    volatile bool _running = true;

    /// <summary>Snapshot of the config this sender was built from; a change requires a restart.</summary>
    public string ConfigKey { get; }

    // Transition + animation state (background-thread-only)
    Page?    _prevLive;
    Page?    _fromPage;
    DateTime _transStartTime;
    DateTime _pageStartTime;

    public AjaSender(OutputState output, IReadOnlyList<AudioDestination> audioDestinations,
                     Func<string, NdiSender?>? ndiLookup = null)
    {
        _output   = output;
        _w        = output.Config.Width;
        _h        = output.Config.Height;
        _stride   = _w * 4;
        _buffer   = new byte[_stride * _h];
        _pin      = GCHandle.Alloc(_buffer, GCHandleType.Pinned);

        _videoRegistry       = new VideoFrameRegistry(audioDestinations, ndiLookup: ndiLookup);
        output.VideoRegistry = _videoRegistry;
        ConfigKey            = KeyFor(output.Config);

        if (!AjaApi.IsAvailable) return;

        _thread = new Thread(SendLoop)
        {
            Name         = $"AJA:{output.Config.Name}",
            IsBackground = true
        };
        _thread.Start();
    }

    public static string KeyFor(OutputConfig c) =>
        $"{c.DeviceSerial}|{c.Width}x{c.Height}@{c.FrameRate}";

    bool OpenDevice()
    {
        var output = _output;

        // Resolve device by name; fall back to first device if serial not found.
        var devices     = AjaApi.EnumerateDevices();
        int deviceIndex = devices.IndexOf(output.Config.DeviceSerial);
        if (deviceIndex < 0 && devices.Count > 0) deviceIndex = 0;
        if (deviceIndex < 0)
        {
            Console.Error.WriteLine($"[AJA:{output.Config.Name}] No AJA device found.");
            return false;
        }

        _handle = AjaApi.Open(deviceIndex, _w, _h, output.Config.FrameRate, out string error);
        if (_handle == IntPtr.Zero)
        {
            Console.Error.WriteLine($"[AJA:{output.Config.Name}] Could not open '{devices[deviceIndex]}': {error}");
            return false;
        }
        Console.Error.WriteLine(
            $"[AJA:{output.Config.Name}] Output on '{devices[deviceIndex]}' as {_w}x{_h}p{output.Config.FrameRate}");
        return true;
    }

    void CloseDevice()
    {
        if (_handle == IntPtr.Zero) return;
        try { AjaApi.Close(_handle); } catch { }
        _handle = IntPtr.Zero;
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
            Console.Error.WriteLine($"[AJA:{_output.Config.Name}] output thread failed: {ex}");
        }
        finally
        {
            CloseDevice();
        }
    }

    void RunFrames()
    {
        int errorCount = 0;
        while (_running)
        {
            try
            {
                DetectPageChange();
                RenderFrame();

                // Blocks until the card can take the frame — this is the frame pacing.
                int rc = AjaApi.SubmitFrame(_handle, _pin.AddrOfPinnedObject(), _buffer.Length);
                if (rc < 0)
                {
                    if (errorCount++ % 300 == 0)
                        Console.Error.WriteLine(
                            $"[AJA:{_output.Config.Name}] aja_submit_frame failed: {rc} (x{errorCount})");
                    Thread.Sleep(33); // failure returns immediately — don't spin
                }
            }
            catch (Exception ex)
            {
                if (errorCount++ % 300 == 0)
                    Console.Error.WriteLine(
                        $"[AJA:{_output.Config.Name}] frame error (x{errorCount}): {ex.GetType().Name}: {ex.Message}");
                Thread.Sleep(33);
            }
        }
    }

    void DetectPageChange()
    {
        var currentLive = _output.LivePage;
        if (currentLive == _prevLive) return;

        bool skipAnims    = _output.PendingSkipEntryAnimations;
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

    // ── Disposal ──────────────────────────────────────────────────────────────

    public void Dispose()
    {
        _running = false;
        // The send thread closes the device itself (CloseDevice) on exit. Wait for it so
        // the handle isn't closed mid-transfer and the pinned buffer isn't freed early.
        _thread?.Join(2000);

        _output.VideoRegistry = null;
        _videoRegistry.Dispose();
        _pin.Free();
    }
}
