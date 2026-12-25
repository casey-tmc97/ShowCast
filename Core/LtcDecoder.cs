using System;

namespace ShowCast.Core;

/// <summary>
/// Decodes SMPTE LTC from mono float audio (biphase-mark). Adapts to the bit rate, so 23.976–30
/// fps LTC decodes at any common sample rate. Forward play only.
/// Not thread-safe: feed it from one thread.
/// </summary>
public sealed class LtcDecoder
{
    readonly double _sampleRate;
    readonly double _minPeriod, _maxPeriod;

    /// <summary>Fired when a full frame with a valid sync word is decoded.
    /// <c>endSample</c> is the absolute sample index where the frame ended.</summary>
    public event Action<Timecode, long>? FrameDecoded;

    // Edge detection
    bool   _high;
    float  _prev;
    float  _envelope;
    double _lastEdge = double.NaN;
    long   _sampleIndex;

    // Bit recovery
    double _period;          // samples per bit
    bool   _halfPending;     // first short half-cell of a '1' seen
    UInt128 _shift;
    int    _bitsSinceSync;

    public LtcDecoder(double sampleRate)
    {
        _sampleRate = sampleRate;
        _minPeriod  = sampleRate / (32.0 * LtcFrame.Bits);
        _maxPeriod  = sampleRate / (23.0 * LtcFrame.Bits);
        _period     = sampleRate / (29.97 * LtcFrame.Bits);
    }

    public double SampleRate => _sampleRate;

    /// <summary>Measured LTC frame rate implied by the recovered bit period.</summary>
    public double EstimatedFps => _sampleRate / (_period * LtcFrame.Bits);

    public long SamplesProcessed => _sampleIndex;

    public void Process(ReadOnlySpan<float> samples)
    {
        foreach (float x in samples)
        {
            float ax = Math.Abs(x);
            _envelope = ax > _envelope ? ax : _envelope * 0.9995f;
            float threshold = Math.Max(0.01f, _envelope * 0.2f);

            bool flip = _high ? x < -threshold : x > threshold;
            if (flip)
            {
                // Interpolate where the signal crossed the threshold between the two samples.
                float target = _high ? -threshold : threshold;
                double frac  = _prev == x ? 0 : Math.Clamp((_prev - target) / (_prev - x), 0, 1);
                OnEdge(_sampleIndex - 1 + frac);
                _high = !_high;
            }
            _prev = x;
            _sampleIndex++;
        }
    }

    void OnEdge(double pos)
    {
        if (double.IsNaN(_lastEdge)) { _lastEdge = pos; return; }
        double len = pos - _lastEdge;
        _lastEdge = pos;

        if (len < _period * 0.25 || len > _period * 1.6)
        {
            // Glitch or a gap in the signal: drop partial state, keep the period estimate.
            _halfPending   = false;
            _bitsSinceSync = 0;
            return;
        }

        if (len < _period * 0.75)
        {
            _period += 0.05 * (2 * len - _period);
            if (_halfPending) { _halfPending = false; PushBit(1); }
            else _halfPending = true;
        }
        else
        {
            _period += 0.05 * (len - _period);
            _halfPending = false;   // a lone half-cell before a full cell means we were out of phase
            PushBit(0);
        }
        _period = Math.Clamp(_period, _minPeriod, _maxPeriod);
    }

    void PushBit(int bit)
    {
        _shift = (_shift >> 1) | ((UInt128)(uint)bit << (LtcFrame.Bits - 1));
        _bitsSinceSync++;

        if (_bitsSinceSync < LtcFrame.Bits) return;
        if ((ushort)(_shift >> 64) != LtcFrame.SyncWord) return;

        _bitsSinceSync = 0;
        if (LtcFrame.TryDecode(_shift, out var tc))
            FrameDecoded?.Invoke(tc, (long)Math.Round(_lastEdge));
    }
}
