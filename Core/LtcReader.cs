using System;
using System.Diagnostics;

namespace ShowCast.Core;

/// <summary>
/// Owns the LTC input (NDI or ASIO) and its decoder, and answers "what timecode is it now?".
/// Decoding runs on the source's thread; readers on any thread take a lock-protected snapshot.
/// </summary>
public sealed class LtcReader : IDisposable
{
    /// <summary>LTC is considered lost when no frame has decoded for this long.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromMilliseconds(500);

    readonly object _lock = new();
    ILtcAudioSource? _source;
    LtcDecoder?      _decoder;

    // Last decoded frame (guarded by _lock)
    Timecode _lastTc;
    long     _lastFrameEndTicks;   // Stopwatch timestamp of the end of _lastTc
    double   _fps = 29.97;
    bool     _hasFrame;

    // Frames decoded during the current Process() call: (timecode, end sample)
    Timecode _pendingTc;
    long     _pendingEnd = -1;

    public LtcSettings? Settings { get; private set; }

    public string? Error => _source?.Error;

    /// <summary>The running ASIO source, so the settings dialog can show its channel names.</summary>
    public AsioLtcSource? AsioSource => _source as AsioLtcSource;

    public void Start(LtcSettings settings)
    {
        Stop();
        Settings = settings;
        try
        {
            _source = settings.SourceType switch
            {
                LtcSourceType.Ndi when !string.IsNullOrWhiteSpace(settings.NdiSourceName)
                    => new NdiLtcSource(settings.NdiSourceName, settings.Channel, OnSamples),
                LtcSourceType.Asio when !string.IsNullOrWhiteSpace(settings.AsioDriver)
                    => new AsioLtcSource(settings.AsioDriver, settings.Channel, OnSamples),
                _ => null
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LTC] could not start source: {ex.Message}");
            _source = null;
        }
    }

    public void Stop()
    {
        _source?.Dispose();
        _source = null;
        lock (_lock) { _hasFrame = false; _decoder = null; }
    }

    /// <summary>Feeds samples straight to the decoder; sources call this, and so do tests.</summary>
    public void OnSamples(ReadOnlySpan<float> mono, int sampleRate)
    {
        long now = Stopwatch.GetTimestamp();
        LtcDecoder decoder;
        lock (_lock)
        {
            if (_decoder is null || _decoder.SampleRate != sampleRate)
            {
                _decoder = new LtcDecoder(sampleRate);
                _decoder.FrameDecoded += (tc, end) => { _pendingTc = tc; _pendingEnd = end; };
            }
            decoder = _decoder;
        }

        _pendingEnd = -1;
        decoder.Process(mono);
        if (_pendingEnd < 0) return;

        // The block ended "now"; the frame ended (blockEnd − frameEnd) samples earlier.
        double agoSec = (decoder.SamplesProcessed - _pendingEnd) / (double)sampleRate;
        long   endTicks = now - (long)(agoSec * Stopwatch.Frequency);
        double fps = _pendingTc.DropFrame ? 29.97 : SnapFps(decoder.EstimatedFps);

        lock (_lock)
        {
            _lastTc            = _pendingTc;
            _lastFrameEndTicks = endTicks;
            _fps               = fps;
            _hasFrame          = true;
        }
    }

    static double SnapFps(double est) =>
        est < 24.5 ? 24 : est < 27.5 ? 25 : 30;

    /// <summary>
    /// Current timecode: the last decoded frame, advanced by the time since it ended (a decoded
    /// frame's value names the frame that just finished, so "now" is at least one frame later).
    /// </summary>
    public bool TryGetCurrent(out Timecode tc, out double fps)
    {
        lock (_lock)
        {
            tc  = default;
            fps = _fps;
            if (!_hasFrame) return false;
            double elapsed = Stopwatch.GetElapsedTime(_lastFrameEndTicks).TotalSeconds;
            if (elapsed > LockTimeout.TotalSeconds) return false;
            tc = _lastTc.AddFrames(1 + (long)Math.Floor(elapsed * _fps), _fps);
            return true;
        }
    }

    public bool IsLocked => TryGetCurrent(out _, out _);

    public void Dispose() => Stop();
}
