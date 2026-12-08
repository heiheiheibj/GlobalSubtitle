using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace GlobalSubtitle.Core.Audio;

/// <summary>
/// Converts device PCM (Float32, arbitrary sample rate / channel count) into 16kHz mono Float32
/// for Whisper. Adapted from IPTV's AudioResampler: the hardcoded 48k/2ch constants are replaced
/// by constructor parameters so a device-format change rebuilds the resampler.
/// </summary>
public sealed class AudioResampler
{
    public const int TargetSampleRate = 16000;
    public const int TargetChannels = 1;

    public int SourceSampleRate { get; }
    public int SourceChannels { get; }

    private readonly MonoFeedProvider _feed;
    private WdlResamplingSampleProvider _resampler;
    private float[] _monoScratch = Array.Empty<float>();
    private float[] _outputScratch = Array.Empty<float>();

    public AudioResampler(int sourceSampleRate, int sourceChannels)
    {
        if (sourceSampleRate <= 0 || sourceChannels <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceSampleRate));
        SourceSampleRate = sourceSampleRate;
        SourceChannels = sourceChannels;
        _feed = new MonoFeedProvider(SourceSampleRate);
        _resampler = new WdlResamplingSampleProvider(_feed, TargetSampleRate);
    }

    /// <summary>Resets internal resampler filter state (call on device change or stop).</summary>
    public void Reset()
    {
        _feed.Clear();
        _resampler = new WdlResamplingSampleProvider(_feed, TargetSampleRate);
    }

    /// <summary>
    /// Converts interleaved Float32 samples (any source rate / channels) into 16kHz mono Float32.
    /// </summary>
    public float[] ProcessToMono16k(ReadOnlySpan<float> interleaved)
    {
        int frameCount = interleaved.Length / SourceChannels;
        if (frameCount <= 0)
            return Array.Empty<float>();

        if (_monoScratch.Length < frameCount)
            _monoScratch = new float[frameCount];

        if (SourceChannels == 1)
        {
            interleaved[..frameCount].CopyTo(_monoScratch);
        }
        else
        {
            for (int i = 0; i < frameCount; i++)
            {
                double sum = 0;
                for (int c = 0; c < SourceChannels; c++)
                    sum += interleaved[i * SourceChannels + c];
                _monoScratch[i] = (float)(sum / SourceChannels);
            }
        }

        _feed.SetInput(_monoScratch, frameCount);

        int maxOut = (int)Math.Ceiling(frameCount * (double)TargetSampleRate / SourceSampleRate) + 32;
        if (_outputScratch.Length < maxOut)
            _outputScratch = new float[maxOut];

        int totalRead = 0;
        while (totalRead < maxOut)
        {
            int read = _resampler.Read(_outputScratch, totalRead, maxOut - totalRead);
            if (read <= 0)
                break;
            totalRead += read;
        }

        if (totalRead == 0)
            return Array.Empty<float>();

        var result = new float[totalRead];
        Array.Copy(_outputScratch, 0, result, 0, totalRead);
        return result;
    }

    /// <summary>
    /// Converts raw device bytes (16-bit / 24-bit / 32-bit int / IEEE float PCM) into Float32
    /// interleaved samples according to the given WaveFormat. Must be done in the capture callback
    /// while the format is known; the returned buffer is owned by the caller.
    /// </summary>
    public static float[] ConvertBytesToFloat(ReadOnlySpan<byte> raw, WaveFormat format)
    {
        if (raw.IsEmpty || format is null)
            return Array.Empty<float>();

        int bytesPerSample = format.BitsPerSample / 8;
        int totalSamples = raw.Length / bytesPerSample;
        var result = new float[totalSamples];

        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            for (int i = 0; i < totalSamples; i++)
                result[i] = BitConverterSingle(raw, i * 4);
            return result;
        }

        switch (format.BitsPerSample)
        {
            case 16:
                for (int i = 0; i < totalSamples; i++)
                    result[i] = BitConverter.ToInt16(raw.Slice(i * 2, 2)) / 32768f;
                break;
            case 24:
                for (int i = 0; i < totalSamples; i++)
                {
                    int b0 = raw[i * 3], b1 = raw[i * 3 + 1], b2 = raw[i * 3 + 2];
                    int value = b0 | (b1 << 8) | (b2 << 16);
                    if ((b2 & 0x80) != 0) value |= unchecked((int)0xFF000000);
                    result[i] = value / 8388608f;
                }
                break;
            case 32 when format.Encoding == WaveFormatEncoding.Pcm:
                for (int i = 0; i < totalSamples; i++)
                    result[i] = BitConverter.ToInt32(raw.Slice(i * 4, 4)) / 2147483648f;
                break;
            default:
                return Array.Empty<float>();
        }
        return result;
    }

    private static float BitConverterSingle(ReadOnlySpan<byte> raw, int offset) =>
        BitConverter.ToSingle(raw.Slice(offset, 4));

    /// <summary>Pulls pre-mixed mono Float32 chunks through WdlResamplingSampleProvider.</summary>
    private sealed class MonoFeedProvider : ISampleProvider
    {
        private readonly object _gate = new();
        private float[] _pending = Array.Empty<float>();
        private int _pendingCount;
        private int _readOffset;

        public MonoFeedProvider(int sampleRate)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public void SetInput(float[] mono, int count)
        {
            lock (_gate)
            {
                if (_pendingCount - _readOffset > 0)
                {
                    // 前一段未读完则丢弃残留，避免无限累积（正常情况下恰好读完）。
                    _readOffset = 0;
                    _pendingCount = 0;
                }
                _pending = mono;
                _pendingCount = count;
                _readOffset = 0;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _readOffset = 0;
                _pendingCount = 0;
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                int available = _pendingCount - _readOffset;
                if (available <= 0)
                    return 0;
                int toRead = Math.Min(count, available);
                Array.Copy(_pending, _readOffset, buffer, offset, toRead);
                _readOffset += toRead;
                return toRead;
            }
        }
    }
}
