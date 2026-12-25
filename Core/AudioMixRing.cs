using System;
using System.Collections.Generic;

namespace ShowCast.Core;

/// <summary>
/// Stereo 48 kHz mix bus fed by several producers (one per audio thread: video layers and
/// playlist channels each submit separately) and drained at a fixed rate by the recorder.
/// Each producer keeps its own write cursor, placed <see cref="LatencyFrames"/> ahead of the
/// read cursor, so concurrent sources sum instead of overwriting one another.
/// </summary>
public sealed class AudioMixRing
{
    public const int SampleRate    = 48000;
    public const int LatencyFrames = SampleRate / 20;          // 50 ms of jitter headroom

    readonly float[] _ring;                                    // interleaved L/R
    readonly int     _capacity;                                // in sample frames
    readonly Dictionary<object, long> _writers = new();
    readonly object  _lock = new();
    long _readPos;

    public AudioMixRing(int capacityFrames = SampleRate * 2)
    {
        _capacity = capacityFrames;
        _ring     = new float[capacityFrames * 2];
    }

    /// <summary>Adds planar float audio from one producer. Mono is copied to both sides; extra channels are ignored.</summary>
    public unsafe void Write(object producer, float* planar, int frames, int channels, int channelStrideFloats)
    {
        if (channels <= 0 || frames <= 0) return;
        lock (_lock)
        {
            // A producer that fell behind the reader, or ran too far ahead, is re-anchored.
            if (!_writers.TryGetValue(producer, out long pos)
                || pos < _readPos || pos > _readPos + LatencyFrames * 4)
                pos = _readPos + LatencyFrames;

            long limit = _readPos + _capacity;
            float* left  = planar;
            float* right = channels > 1 ? planar + channelStrideFloats : planar;
            for (int i = 0; i < frames && pos + i < limit; i++)
            {
                int idx = (int)((pos + i) % _capacity) * 2;
                _ring[idx]     += left[i];
                _ring[idx + 1] += right[i];
            }
            _writers[producer] = pos + frames;
        }
    }

    /// <summary>Drains <paramref name="frames"/> sample frames (interleaved L/R) into <paramref name="dest"/>.</summary>
    public void Read(Span<float> dest, int frames)
    {
        lock (_lock)
        {
            for (int i = 0; i < frames; i++)
            {
                int idx = (int)((_readPos + i) % _capacity) * 2;
                dest[i * 2]     = Math.Clamp(_ring[idx],     -1f, 1f);
                dest[i * 2 + 1] = Math.Clamp(_ring[idx + 1], -1f, 1f);
                _ring[idx] = _ring[idx + 1] = 0;
            }
            _readPos += frames;
        }
    }
}
