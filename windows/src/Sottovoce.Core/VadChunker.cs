namespace Sottovoce.Core;

/// <summary>
/// Energy-based background VAD chunker: during long dictation with live preview disabled, emits completed
/// speech segments at pauses so earlier sentences transcribe while the user keeps speaking.
/// </summary>
public sealed class VadChunker
{
    private const double SpeechThreshold = 0.0008; // ~ -31 dBFS
    private const double MinSegmentSeconds = 2.0;
    private const double PauseSeconds = 0.65;
    private const double MaxSegmentSeconds = 20.0;
    private const int PreRollSamples = WavEncoder.SampleRate / 5; // 200 ms safety margin

    private readonly List<short> _all = new(WavEncoder.SampleRate * 10);
    private int _emittedUpTo;
    private double _speechInSegment;
    private double _silenceTail;
    private bool _emittedAny;

    public int TotalSamples => _all.Count;
    public double TotalSeconds => (double)_all.Count / WavEncoder.SampleRate;
    public bool HadBackgroundSegments => _emittedAny;

    public void Reset()
    {
        _all.Clear();
        _emittedUpTo = 0;
        _speechInSegment = 0;
        _silenceTail = 0;
        _emittedAny = false;
    }

    /// <summary>
    /// Append new 16 kHz mono PCM16 samples. Returns a completed WAV segment when VAD detects a pause
    /// (only when `enableVad` is true), or null otherwise.
    /// </summary>
    public byte[]? Append(ReadOnlySpan<short> samples, bool enableVad, out double meanSquare, out double durationSeconds)
    {
        meanSquare = WavEncoder.MeanSquare(samples);
        durationSeconds = (double)samples.Length / WavEncoder.SampleRate;
        if (samples.IsEmpty)
        {
            return null;
        }

        // Cap in-memory take at 15 minutes (~28 MB) to guard against stuck hotkeys.
        const int maxSamples = WavEncoder.SampleRate * 900;
        int remaining = maxSamples - _all.Count;
        if (remaining <= 0)
        {
            return null;
        }
        ReadOnlySpan<short> slice = samples.Length <= remaining ? samples : samples[..remaining];
        for (int i = 0; i < slice.Length; i++)
        {
            _all.Add(slice[i]);
        }

        if (!enableVad)
        {
            return null;
        }

        if (meanSquare >= SpeechThreshold)
        {
            _speechInSegment += durationSeconds;
            _silenceTail = 0;
        }
        else if (_speechInSegment > 0)
        {
            _silenceTail += durationSeconds;
        }

        double pendingSeconds = (double)(_all.Count - _emittedUpTo) / WavEncoder.SampleRate;
        bool pauseCut = _speechInSegment >= MinSegmentSeconds && _silenceTail >= PauseSeconds;
        bool maxCut = _speechInSegment >= MinSegmentSeconds && pendingSeconds >= MaxSegmentSeconds;
        if (!pauseCut && !maxCut)
        {
            return null;
        }

        int start = Math.Max(0, _emittedUpTo - PreRollSamples);
        int end = _all.Count;
        byte[] wav = EncodeRange(start, end);
        _emittedUpTo = end;
        _speechInSegment = 0;
        _silenceTail = 0;
        _emittedAny = true;
        return wav;
    }

    /// <summary>Snapshot of the most recent `maxSeconds` for live preview polling.</summary>
    public (byte[] Wav, double TotalSeconds)? Snapshot(double maxSeconds)
    {
        if (_all.Count == 0)
        {
            return null;
        }
        int cap = (int)(maxSeconds * WavEncoder.SampleRate);
        int start = Math.Max(0, _all.Count - cap);
        return (EncodeRange(start, _all.Count), TotalSeconds);
    }

    public StopCaptureResult Finish()
    {
        double totalSec = TotalSeconds;
        byte[] fullWav = _all.Count > 0 ? EncodeRange(0, _all.Count) : [];
        byte[]? tailWav = null;
        double tailSeconds = 0;
        if (_emittedAny && _all.Count > _emittedUpTo)
        {
            int tailCount = _all.Count - _emittedUpTo;
            tailSeconds = (double)tailCount / WavEncoder.SampleRate;
            if (tailSeconds >= 0.2)
            {
                int start = Math.Max(0, _emittedUpTo - PreRollSamples);
                tailWav = EncodeRange(start, _all.Count);
            }
        }
        return new StopCaptureResult(fullWav, totalSec, _emittedAny, tailWav, tailSeconds);
    }

    private byte[] EncodeRange(int start, int end)
    {
        int len = Math.Max(0, end - start);
        var buf = new short[len];
        _all.CopyTo(start, buf, 0, len);
        return WavEncoder.EncodePcm16(buf);
    }
}

public sealed record StopCaptureResult(
    byte[] FullWav,
    double TotalSeconds,
    bool HadBackgroundSegments,
    byte[]? TailWav,
    double TailSeconds);
