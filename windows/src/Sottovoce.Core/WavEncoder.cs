using System.Buffers.Binary;

namespace Sottovoce.Core;

/// <summary>
/// Encodes 16 kHz mono 16-bit signed PCM WAV files directly (consumed by Sottovoce server's
/// zero-ffmpeg `fast_wav` path) and calculates normalized frame energy for waveform metering and VAD.
/// </summary>
public static class WavEncoder
{
    public const int SampleRate = 16000;
    public const int Channels = 1;
    public const int BitsPerSample = 16;

    /// <summary>Build a standard 44-byte RIFF/WAVE header + PCM16 samples.</summary>
    public static byte[] EncodePcm16(ReadOnlySpan<short> samples)
    {
        int dataBytes = samples.Length * sizeof(short);
        byte[] wav = new byte[44 + dataBytes];
        Span<byte> h = wav.AsSpan(0, 44);

        "RIFF"u8.CopyTo(h[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(h[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(h[8..12]);
        "fmt "u8.CopyTo(h[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(h[16..20], 16); // PCM fmt chunk size
        BinaryPrimitives.WriteInt16LittleEndian(h[20..22], 1);  // PCM format
        BinaryPrimitives.WriteInt16LittleEndian(h[22..24], Channels);
        BinaryPrimitives.WriteInt32LittleEndian(h[24..28], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(h[28..32], SampleRate * Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(h[32..34], Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(h[34..36], BitsPerSample);
        "data"u8.CopyTo(h[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(h[40..44], dataBytes);

        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2, 2), samples[i]);
        }
        return wav;
    }

    /// <summary>Convert interleaved float32 samples at `inputRate` / `inputChannels` into 16 kHz mono PCM16.</summary>
    public static short[] ResampleToMono16k(ReadOnlySpan<float> interleaved, int inputRate, int inputChannels)
    {
        if (interleaved.IsEmpty || inputRate <= 0 || inputChannels <= 0)
        {
            return [];
        }
        int inputFrames = interleaved.Length / inputChannels;
        if (inputFrames == 0)
        {
            return [];
        }
        if (inputRate == SampleRate && inputChannels == 1)
        {
            var direct = new short[inputFrames];
            for (int i = 0; i < inputFrames; i++)
            {
                direct[i] = FloatToInt16(interleaved[i]);
            }
            return direct;
        }

        double ratio = (double)inputRate / SampleRate;
        int outFrames = Math.Max(1, (int)Math.Round(inputFrames / ratio));
        var output = new short[outFrames];
        for (int o = 0; o < outFrames; o++)
        {
            double srcPos = o * ratio;
            int idx0 = Math.Min((int)srcPos, inputFrames - 1);
            int idx1 = Math.Min(idx0 + 1, inputFrames - 1);
            double frac = srcPos - idx0;

            double s0 = AverageChannels(interleaved, idx0, inputChannels);
            double s1 = AverageChannels(interleaved, idx1, inputChannels);
            output[o] = FloatToInt16((float)(s0 + (s1 - s0) * frac));
        }
        return output;
    }

    /// <summary>Normalized mean-square energy in [0, 1] for PCM16 samples.</summary>
    public static double MeanSquare(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty)
        {
            return 0;
        }
        double sum = 0;
        const double inv = 1.0 / 32768.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i] * inv;
            sum += s * s;
        }
        return sum / samples.Length;
    }

    private static double AverageChannels(ReadOnlySpan<float> interleaved, int frame, int channels)
    {
        int offset = frame * channels;
        double sum = 0;
        for (int c = 0; c < channels; c++)
        {
            sum += interleaved[offset + c];
        }
        return sum / channels;
    }

    private static short FloatToInt16(float sample)
    {
        float clamped = Math.Clamp(sample, -1f, 1f);
        return (short)Math.Round(clamped * 32767f);
    }
}
