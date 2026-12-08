using GlobalSubtitle.Core.Audio;
using GlobalSubtitle.Core.Models;
using GlobalSubtitle.Core.Speech;

namespace GlobalSubtitle.Tests;

public class SpeechChunkerTests
{
    private static GlobalSubtitleOptions.SpeechOptions DefaultOptions() => new()
    {
        RmsSpeechThreshold = 0.015f,
        MinSpeechMs = 500,
        SilenceSplitMs = 500,
        MaxChunkMs = 8000,
        OverlapMs = 250,
        MaxQueuedChunks = 2,
        StreamingPreview = true,
        StreamingIntervalMs = 800
    };

    private static float[] Speech(float seconds, float amplitude = 0.25f)
    {
        int samples = (int)(SpeechChunker.SampleRate * seconds);
        var data = new float[samples];
        for (int i = 0; i < samples; i++)
            data[i] = (float)(Math.Sin(2 * Math.PI * 220 * i / SpeechChunker.SampleRate) * amplitude);
        return data;
    }

    private static float[] Silence(float seconds) =>
        new float[(int)(SpeechChunker.SampleRate * seconds)];

    [Fact]
    public void SpeechThenSilence_ProducesFinalChunk()
    {
        var chunker = new SpeechChunker(DefaultOptions());
        var gen = 1L;

        var emitted = new List<SpeechChunk>();
        emitted.AddRange(chunker.PushSamples(Speech(1.5f), gen));
        emitted.AddRange(chunker.PushSamples(Silence(1.0f), gen)); // 超过静音阈值 → Final

        var finals = emitted.Where(c => !c.IsPartial).ToList();
        Assert.NotEmpty(finals);
        Assert.All(finals, c => Assert.Equal(gen, c.GenerationId));
        Assert.All(finals, c => Assert.True(c.DurationMs >= 500));
    }

    [Fact]
    public void LongSpeech_EmitsStreamingPartials()
    {
        var chunker = new SpeechChunker(DefaultOptions());
        var gen = 1L;

        var emitted = new List<SpeechChunk>();
        emitted.AddRange(chunker.PushSamples(Speech(4.0f), gen));

        Assert.Contains(emitted, c => c.IsPartial);
    }

    [Fact]
    public void SilenceOnly_ProducesNoChunk()
    {
        var chunker = new SpeechChunker(DefaultOptions());
        var emitted = chunker.PushSamples(Silence(3.0f), 1L);
        Assert.DoesNotContain(emitted, c => !c.IsPartial);
    }

    [Fact]
    public void GenerationMismatch_WouldBeFilteredByCaller()
    {
        // Chunker 原样输出 GenerationId；会话过滤在 SpeechRecognitionWorker.EnqueueBounded 之前做
        var chunker = new SpeechChunker(DefaultOptions());
        var emitted = chunker.PushSamples(Speech(1.0f), 42L);
        var finals = emitted.Where(c => !c.IsPartial).ToList();
        Assert.All(finals, c => Assert.Equal(42L, c.GenerationId));
    }

    [Fact]
    public void AudioBuffer_DropsOldestWhenFull()
    {
        var buffer = new AudioBuffer(1000);
        buffer.Write(Enumerable.Repeat(0.5f, 1200).ToArray());
        Assert.Equal(1000, buffer.Count);
        Assert.Equal(200, buffer.DroppedSamples);

        var read = new float[1000];
        int n = buffer.Read(read, 0, read.Length);
        Assert.Equal(1000, n);
        Assert.Equal(0.5f, read[0]);
    }

    [Fact]
    public void AudioResampler_Converts16BitBytesToFloat()
    {
        // 16-bit PCM 正弦波样本
        var bytes = new byte[8]; // 4 个 16-bit 样本
        short[] samples = { 16384, -16384, 32767, -32768 };
        for (int i = 0; i < samples.Length; i++)
            BitConverter.GetBytes(samples[i]).CopyTo(bytes, i * 2);
        var format = new NAudio.Wave.WaveFormat(48000, 16, 1);

        var floats = AudioResampler.ConvertBytesToFloat(bytes, format);
        Assert.Equal(4, floats.Length);
        Assert.Equal(0.5f, floats[0], 2);
        Assert.Equal(-0.5f, floats[1], 2);
        Assert.Equal(1.0f, floats[2], 2);
        Assert.Equal(-1.0f, floats[3], 2);
    }

    [Fact]
    public void AudioResampler_DownmixesToMono16k()
    {
        // 2 秒 48k 双声道 → 约 2 秒 16k 单声道
        var resampler = new AudioResampler(48000, 2);
        var input = new float[48000 * 2]; // 1 秒
        Array.Fill(input, 0.2f);
        var output = resampler.ProcessToMono16k(input);
        Assert.NotEmpty(output);
        Assert.True(output.Length > 14000 && output.Length < 18000, $"实际 {output.Length}");
        // WDL 重采样器插值滤波存在轻微超调（overshoot），允许 10% 容差
        Assert.All(output, s => Assert.True(s <= 0.22f));
    }

    [Fact]
    public void WhisperFilter_BracketHallucination_IsRemoved()
    {
        Assert.Equal(string.Empty, WhisperService.FilterRecognizedText("[Music]", null));
        Assert.Equal(string.Empty, WhisperService.FilterRecognizedText("(掌声)", null));
        Assert.Equal(string.Empty, WhisperService.FilterRecognizedText("a", null));
        Assert.Equal("Hello world", WhisperService.FilterRecognizedText("  Hello   world  ", null));
    }
}
