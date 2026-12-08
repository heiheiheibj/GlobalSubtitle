using System.Threading.Channels;
using GlobalSubtitle.Core.Logging;

namespace GlobalSubtitle.Core.Translation;

public sealed record TranslatedResult(
    string ChineseText,
    long GenerationId,
    bool IsPartial,
    long UtteranceSeq,
    long TranslationMs);

/// <summary>
/// Translation scheduler with two INDEPENDENT parallel workers (plan decision C):
/// - Partial path: single overwrite slot — the newest draft wins; older drafts are dropped so
///   subtitles keep up with the voice. Fast minimal-prompt requests only.
/// - Final path: bounded FIFO channel preserving order; finalized utterances are never dropped
///   silently (overload is reported with a dropped counter).
/// - Once a Final lands for an utterance, all in-flight partial translations of that utterance
///   are invalidated (by Sequence) and late partial results can never regress the fixed subtitle.
/// Capacity-1 "newest wins" of IPTV's TranslationWorker is intentionally NOT reused — it would
/// overwrite different sentences' finals.
/// </summary>
public sealed class TranslationWorker : IDisposable
{
    private readonly ITranslator _translator;
    private readonly Func<long> _getGenerationId;
    private readonly int _finalCapacity;

    private readonly Channel<TranslationJob> _finalChannel;
    private readonly object _slotGate = new();
    private TranslationJob? _partialSlot;

    private readonly object _finalizedGate = new();
    private readonly HashSet<long> _finalizedSeqs = new();
    private long _latestPartialEnqueuedSeq = -1;

    private CancellationTokenSource? _cts;
    private Task? _partialTask;
    private Task? _finalTask;
    private volatile bool _running;
    private volatile bool _disposed;
    private long _droppedFinalCount;

    public event Action<TranslatedResult>? TranslationCompleted;
    public event Action<string>? TranslationFailed;
    public event Action<long>? FinalDroppedByOverload;

    public TranslationWorker(ITranslator translator, Func<long> getGenerationId, int finalCapacity = 4)
    {
        _translator = translator ?? throw new ArgumentNullException(nameof(translator));
        _getGenerationId = getGenerationId ?? throw new ArgumentNullException(nameof(getGenerationId));
        _finalCapacity = Math.Max(1, finalCapacity);
        _finalChannel = Channel.CreateBounded<TranslationJob>(new BoundedChannelOptions(_finalCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public bool IsRunning => _running && !_disposed;
    public long DroppedFinalCount => Interlocked.Read(ref _droppedFinalCount);

    public void Start(CancellationToken cancellationToken = default)
    {
        if (_disposed || _running)
            return;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _running = true;
        var token = _cts.Token;
        _partialTask = Task.Run(() => PartialLoopAsync(token), token);
        _finalTask = Task.Run(() => FinalLoopAsync(token), token);
        AppLog.Info("[Translate] 翻译双 Worker 已启动（Partial 覆盖槽 / Final 有界 FIFO）");
    }

    public void EnqueuePartial(string sourceText, long generationId, long utteranceSeq)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sourceText))
            return;

        lock (_slotGate)
        {
            if (utteranceSeq > _latestPartialEnqueuedSeq)
                _latestPartialEnqueuedSeq = utteranceSeq;
            // 最新覆盖：同一句的旧草稿直接被替换，不排队。
            _partialSlot = new TranslationJob(sourceText, generationId, IsPartial: true, UtteranceSeq: utteranceSeq);
        }
    }

    public void EnqueueFinal(string sourceText, long generationId, long utteranceSeq)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sourceText))
            return;

        // Final 落地：标记该句已定稿，之后该句所有在途/迟到的 Partial 一律作废。
        lock (_finalizedGate)
        {
            _finalizedSeqs.Add(utteranceSeq);
        }

        lock (_slotGate)
        {
            if (_partialSlot is not null && _partialSlot.UtteranceSeq == utteranceSeq)
                _partialSlot = null; // Final 已到，丢弃同句在途草稿请求
        }

        if (!_finalChannel.Writer.TryWrite(new TranslationJob(sourceText, generationId, IsPartial: false, UtteranceSeq: utteranceSeq)))
        {
            Interlocked.Increment(ref _droppedFinalCount);
            FinalDroppedByOverload?.Invoke(_droppedFinalCount);
            AppLog.Warn($"[Translate] Final FIFO 过载（容量 {_finalCapacity}），丢弃最旧一条，累计丢弃 {Interlocked.Read(ref _droppedFinalCount)}");
        }
    }

    private async Task PartialLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && !_disposed)
            {
                TranslationJob? job = null;
                lock (_slotGate)
                {
                    job = _partialSlot;
                    _partialSlot = null;
                }

                if (job is null)
                {
                    await Task.Delay(80, token).ConfigureAwait(false);
                    continue;
                }

                if (job.GenerationId != _getGenerationId())
                {
                    AppLog.Info("[Subtitle] OldGenerationDiscarded (before partial translation)");
                    continue;
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var translated = await _translator.TranslateAsync(job.SourceText, isPartial: true, token).ConfigureAwait(false);
                sw.Stop();

                if (job.GenerationId != _getGenerationId())
                {
                    AppLog.Info("[Subtitle] OldGenerationDiscarded (after partial translation)");
                    continue;
                }

                // 该句已 Final → 迟到的 Partial 译文作废，不得回退已固定字幕。
                if (IsFinalized(job.UtteranceSeq))
                {
                    AppLog.Info($"[Translate] Seq={job.UtteranceSeq} 已 Final，迟到 Partial 译文丢弃");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(translated))
                    continue;

                TranslationCompleted?.Invoke(new TranslatedResult(translated, job.GenerationId, true, job.UtteranceSeq, sw.ElapsedMilliseconds));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("[Translate] Partial Worker 异常", ex);
            TranslationFailed?.Invoke($"翻译部分异常：{ex.Message}");
        }
    }

    private async Task FinalLoopAsync(CancellationToken token)
    {
        try
        {
            await foreach (var job in _finalChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (_disposed)
                    break;

                if (job.GenerationId != _getGenerationId())
                {
                    AppLog.Info("[Subtitle] OldGenerationDiscarded (before final translation)");
                    continue;
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var translated = await _translator.TranslateAsync(job.SourceText, isPartial: false, token).ConfigureAwait(false);
                sw.Stop();

                if (job.GenerationId != _getGenerationId())
                {
                    AppLog.Info("[Subtitle] OldGenerationDiscarded (after final translation)");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(translated))
                    continue;

                TranslationCompleted?.Invoke(new TranslatedResult(translated, job.GenerationId, false, job.UtteranceSeq, sw.ElapsedMilliseconds));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("[Translate] Final Worker 异常", ex);
            TranslationFailed?.Invoke($"翻译异常：{ex.Message}");
        }
    }

    private bool IsFinalized(long utteranceSeq)
    {
        lock (_finalizedGate)
        {
            return _finalizedSeqs.Contains(utteranceSeq);
        }
    }

    /// <summary>停止并清空所有未提交的旧任务（GenerationId 已由调用方递增，这里做物理清理）。</summary>
    public void CancelPendingAndReset()
    {
        try
        {
            while (_finalChannel.Reader.TryRead(out _)) { }
        }
        catch (ChannelClosedException)
        {
        }

        lock (_slotGate)
        {
            _partialSlot = null;
        }

        lock (_finalizedGate)
        {
            _finalizedSeqs.Clear();
        }

        _latestPartialEnqueuedSeq = -1;
    }

    public void Stop()
    {
        _running = false;
        var cts = _cts;
        _cts = null;
        try { cts?.Cancel(); } catch { }
        try { Task.WaitAll(new[] { _partialTask ?? Task.CompletedTask, _finalTask ?? Task.CompletedTask }, 2000); } catch { }
        _partialTask = null;
        _finalTask = null;
        cts?.Dispose();
        CancelPendingAndReset();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
        try { _finalChannel.Writer.Complete(); } catch { }
    }

    private sealed record TranslationJob(
        string SourceText,
        long GenerationId,
        bool IsPartial,
        long UtteranceSeq);
}
