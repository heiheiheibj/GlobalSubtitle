using System.Diagnostics;
using GlobalSubtitle.Core.Audio;
using GlobalSubtitle.Core.Logging;
using GlobalSubtitle.Core.Models;

namespace GlobalSubtitle.Core.Speech;

public sealed record RecognizedUtterance(
    string Text,
    long GenerationId,
    int ChunkMs,
    long RecognitionMs,
    bool IsPartial = false,
    long UtteranceSeq = 0);

/// <summary>
/// Background recognition pipeline: pulls device-format Float32 PCM from <see cref="AudioBuffer"/>,
/// resamples to 16kHz mono, segments speech via <see cref="SpeechChunker"/>, maintains a bounded
/// queue prioritizing finalized utterances over streaming drafts, and runs <see cref="WhisperService"/>.
/// Streaming-preview (rolling partial) is enabled for low latency — same-utterance partials
/// overwrite earlier drafts and repeated text is NOT filtered (legal updates must survive).
/// Adapted from d:/iptv/src/IptvDesktop/Speech/SpeechRecognitionWorker.cs.
/// </summary>
public sealed class SpeechRecognitionWorker : IDisposable
{
    private readonly GlobalSubtitleOptions.SpeechOptions _options;
    private readonly AudioBuffer _audioBuffer;
    private readonly AutoResetEvent _audioSignal;
    private readonly WhisperService _whisper;
    private readonly Func<long> _getGenerationId;

    private AudioResampler _resampler;
    private readonly SpeechChunker _chunker;

    private readonly object _queueGate = new();
    private readonly List<SpeechChunk> _chunkQueue = new();
    private readonly SemaphoreSlim _chunkAvailable = new(0);

    private CancellationTokenSource? _cts;
    private Task? _chunkTask;
    private Task? _inferTask;
    private volatile bool _running;
    private volatile bool _disposed;
    private int _sourceSampleRate;
    private int _sourceChannels;

    public event Action<RecognizedUtterance>? UtteranceRecognized;
    public event Action<string>? WorkerError;

    public SpeechRecognitionWorker(
        GlobalSubtitleOptions.SpeechOptions options,
        AudioBuffer audioBuffer,
        AutoResetEvent audioSignal,
        WhisperService whisper,
        Func<long> getGenerationId,
        int sourceSampleRate = 48000,
        int sourceChannels = 2)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _audioBuffer = audioBuffer ?? throw new ArgumentNullException(nameof(audioBuffer));
        _audioSignal = audioSignal ?? throw new ArgumentNullException(nameof(audioSignal));
        _whisper = whisper ?? throw new ArgumentNullException(nameof(whisper));
        _getGenerationId = getGenerationId ?? throw new ArgumentNullException(nameof(getGenerationId));
        _sourceSampleRate = sourceSampleRate;
        _sourceChannels = sourceChannels;
        _resampler = new AudioResampler(_sourceSampleRate, _sourceChannels);
        _chunker = new SpeechChunker(_options);
    }

    public bool IsRunning => _running && !_disposed;

    /// <summary>设备格式变化时重建重采样器（不能沿用旧格式）。</summary>
    public void UpdateSourceFormat(int sampleRate, int channels)
    {
        if (sampleRate == _sourceSampleRate && channels == _sourceChannels)
            return;
        _sourceSampleRate = sampleRate;
        _sourceChannels = channels;
        _resampler = new AudioResampler(sampleRate, channels);
        AppLog.Info($"[Audio] 重采样器已按新设备格式重建：{sampleRate}Hz x{channels}ch → 16kHz mono");
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _running)
            return;

        await _whisper.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _running = true;
        var token = _cts.Token;
        _chunkTask = Task.Factory.StartNew(() => ChunkLoop(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _inferTask = Task.Run(() => InferenceLoopAsync(token), token);
    }

    public void ResetForSessionRestart()
    {
        _audioBuffer.Clear();
        _resampler.Reset();
        _chunker.Reset();
        _whisper.ResetHistory();

        lock (_queueGate)
        {
            _chunkQueue.Clear();
            while (_chunkAvailable.CurrentCount > 0)
                _chunkAvailable.Wait(0);
        }
    }

    private void ChunkLoop(CancellationToken token)
    {
        // 每次读取约 100ms 的设备采样（按当前格式估算）
        int readFloats = Math.Max(1, _sourceSampleRate * _sourceChannels / 10);
        var readBuffer = new float[readFloats];

        try
        {
            while (!token.IsCancellationRequested && !_disposed)
            {
                int read = _audioBuffer.Read(readBuffer, 0, readBuffer.Length);
                if (read <= 0)
                {
                    _audioSignal.WaitOne(50);
                    continue;
                }

                long gen = _getGenerationId();
                float[] mono16k = _resampler.ProcessToMono16k(readBuffer.AsSpan(0, read));
                if (mono16k.Length == 0)
                    continue;

                var chunks = _chunker.PushSamples(mono16k, gen);
                foreach (var chunk in chunks)
                {
                    if (chunk.GenerationId != _getGenerationId())
                        continue;

                    EnqueueBounded(chunk);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("[Speech] ChunkLoop 异常", ex);
            WorkerError?.Invoke($"音频切分异常：{ex.Message}");
        }
    }

    private void EnqueueBounded(SpeechChunk chunk)
    {
        int maxQueued = _options.MaxQueuedChunks;
        bool droppedOldest = false;
        lock (_queueGate)
        {
            if (chunk.IsPartial)
            {
                // Partial 只保留最新草稿：队列里有整句待识别时草稿让位，不抢占识别资源。
                _chunkQueue.RemoveAll(c => c.IsPartial);
                if (_chunkQueue.Count >= maxQueued)
                    return;
            }
            else
            {
                // Final 落地时移除同句/更早的未开始草稿，并控制队列上限（丢旧记数，不丢 Final）。
                _chunkQueue.RemoveAll(c => c.IsPartial && c.UtteranceSeq <= chunk.UtteranceSeq);
                while (_chunkQueue.Count >= maxQueued)
                {
                    _chunkQueue.RemoveAt(0);
                    droppedOldest = true;
                }
            }

            _chunkQueue.Add(chunk);
            if (_chunkAvailable.CurrentCount < _chunkQueue.Count)
                _chunkAvailable.Release();
        }

        if (droppedOldest)
            AppLog.Warn("[Speech] 识别队列已满，已丢弃最旧音频块以控制延迟");
    }

    private async Task InferenceLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && !_disposed)
            {
                await _chunkAvailable.WaitAsync(token).ConfigureAwait(false);

                SpeechChunk? chunk = null;
                lock (_queueGate)
                {
                    if (_chunkQueue.Count > 0)
                    {
                        chunk = _chunkQueue[0];
                        _chunkQueue.RemoveAt(0);
                    }
                }

                if (chunk is null)
                    continue;

                if (chunk.GenerationId != _getGenerationId())
                {
                    AppLog.Info("[Subtitle] OldGenerationDiscarded (before Whisper)");
                    continue;
                }

                var sw = Stopwatch.StartNew();
                string text;
                try
                {
                    text = await _whisper.RecognizeAsync(chunk.Samples, chunk.IsPartial, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppLog.Error("[Speech] 单次识别异常（已跳过本段）", ex);
                    continue;
                }
                sw.Stop();

                if (chunk.GenerationId != _getGenerationId())
                {
                    AppLog.Info("[Subtitle] OldGenerationDiscarded (after Whisper)");
                    continue;
                }

                if (string.IsNullOrEmpty(text))
                    continue;

                if (AppLog.VerboseTranscriptLogging)
                    AppLog.Info($"[Speech] {(chunk.IsPartial ? "Partial" : "Final")} Seq={chunk.UtteranceSeq} ChunkMs={chunk.DurationMs} RecognitionMs={sw.ElapsedMilliseconds} Text={text}");
                else
                    AppLog.Info($"[Speech] {(chunk.IsPartial ? "Partial" : "Final")} Seq={chunk.UtteranceSeq} ChunkMs={chunk.DurationMs} RecognitionMs={sw.ElapsedMilliseconds} Len={text.Length}");

                UtteranceRecognized?.Invoke(new RecognizedUtterance(
                    text, chunk.GenerationId, chunk.DurationMs, sw.ElapsedMilliseconds,
                    chunk.IsPartial, chunk.UtteranceSeq));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("[Speech] InferenceLoop 异常", ex);
            WorkerError?.Invoke($"语音识别异常：{ex.Message}");
        }
    }

    public void Stop()
    {
        _running = false;
        var cts = _cts;
        _cts = null;
        try { cts?.Cancel(); } catch { }

        try { Task.WaitAll(new[] { _chunkTask ?? Task.CompletedTask, _inferTask ?? Task.CompletedTask }, 1500); } catch { }
        _chunkTask = null;
        _inferTask = null;
        cts?.Dispose();
        ResetForSessionRestart();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
        _chunkAvailable.Dispose();
    }
}
