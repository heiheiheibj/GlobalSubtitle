using GlobalSubtitle.Core.Logging;
using GlobalSubtitle.Core.Models;
using GlobalSubtitle.Core.Speech;
using GlobalSubtitle.Core.Translation;

namespace GlobalSubtitle.Core.Subtitle;

/// <summary>
/// Rewritten from IPTV's SubtitleCoordinator (the original was bound to VLC/WinForms/video
/// anchoring). Responsibilities:
/// - Owns GenerationId (session lifecycle) via <see cref="NextGeneration"/>; every async result
///   is validated against the current generation before it can reach the sink.
/// - Routes speech results: selected language zh → direct display (no translation); foreign
///   languages → translation (partial overwrite + final FIFO by Sequence).
/// - Per-utterance sequence: partials of the same utterance overwrite earlier drafts; a Final
///   pins the utterance and later partial results can never regress it.
/// - Non-Chinese final text is shown first (configurable) and replaced when its translation lands.
/// </summary>
public sealed class SubtitleCoordinator : IDisposable
{
    private readonly GlobalSubtitleOptions _options;
    private readonly ISubtitleSink _sink;
    private readonly TranslationWorker? _translationWorker;
    // GenerationId 单一真相在 AppCoordinator；这里只读它的当前值，绝不自持计数器
    // （自持计数器与 AppCoordinator 的 start/stop 递增节奏错位，会导致所有结果被判为旧会话）。
    private readonly Func<long> _currentGeneration;

    private readonly object _utteranceGate = new();
    private readonly Dictionary<long, UtteranceState> _utterances = new();

    private sealed class UtteranceState
    {
        public bool FinalPinned;
        public bool TranslatingFinal;
        public string? SourceText;
        public bool SourceFinal;
    }

    public SubtitleCoordinator(GlobalSubtitleOptions options, ISubtitleSink sink, Func<long> currentGeneration, TranslationWorker? translationWorker = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _currentGeneration = currentGeneration ?? throw new ArgumentNullException(nameof(currentGeneration));
        _translationWorker = translationWorker;
        if (_translationWorker is not null)
        {
            _translationWorker.TranslationCompleted += OnTranslationCompleted;
            _translationWorker.TranslationFailed += OnTranslationFailed;
        }
    }

    public long CurrentGenerationId => _currentGeneration();

    /// <summary>会话重置：清空状态与字幕条（GenerationId 递增由 AppCoordinator 负责）。</summary>
    public void NextGeneration()
    {
        lock (_utteranceGate)
        {
            _utterances.Clear();
        }
        _sink.Clear();
        AppLog.Info($"[Subtitle] 会话重置（GenerationId={CurrentGenerationId}），旧会话状态已清空");
    }

    /// <summary>识别结果入口：按强制语言分流（中文直接显示 / 外语进翻译链路）。</summary>
    public void OnSpeechRecognized(RecognizedUtterance utterance)
    {
        ArgumentNullException.ThrowIfNull(utterance);
        if (utterance.GenerationId != CurrentGenerationId)
        {
            AppLog.Info("[Subtitle] OldGenerationDiscarded (speech result)");
            return;
        }

        bool isChineseSource = string.Equals(_options.Speech.Language, "zh", StringComparison.OrdinalIgnoreCase);
        if (isChineseSource)
        {
            // 选中文：直接显示，不进翻译链路。
            SubmitDirect(utterance.Text, utterance.IsPartial, utterance.UtteranceSeq);
            return;
        }

        if (_translationWorker is null)
        {
            SubmitDirect(utterance.Text, utterance.IsPartial, utterance.UtteranceSeq);
            return;
        }

        MarkTranslationStarted(utterance.UtteranceSeq, utterance.IsPartial);
        RememberSourceText(utterance.UtteranceSeq, utterance.Text, utterance.IsPartial);

        // 显示模式分流：source-only / bilingual 先显示原文，translation-only 等译文
        var mode = _options.Subtitle.DisplayMode;
        if (mode != "translation-only")
        {
            ShowModeAware(utterance.Text, utterance.IsPartial, utterance.UtteranceSeq, translated: null);
        }

        if (utterance.IsPartial)
            _translationWorker.EnqueuePartial(utterance.Text, utterance.GenerationId, utterance.UtteranceSeq);
        else
            _translationWorker.EnqueueFinal(utterance.Text, utterance.GenerationId, utterance.UtteranceSeq);
    }

    private void RememberSourceText(long seq, string text, bool isPartial)
    {
        lock (_utteranceGate)
        {
            if (!_utterances.TryGetValue(seq, out var state))
            {
                state = new UtteranceState();
                _utterances[seq] = state;
            }
            state.SourceText = text;
            if (!isPartial)
                state.SourceFinal = true;
        }
    }

    /// <summary>按显示模式渲染：translation-only=只译文；bilingual=原文小字+译文两行；source-only=只原文。</summary>
    private void ShowModeAware(string sourceText, bool isPartial, long seq, string? translated)
    {
        var mode = _options.Subtitle.DisplayMode;
        string text = mode switch
        {
            "source-only" => sourceText,
            "bilingual" => translated ?? string.Empty,
            _ => translated ?? string.Empty
        };
        string? source = mode == "bilingual" ? sourceText : null;

        if (mode == "source-only")
        {
            _sink.ShowSubtitle(new SubtitleItem(text, isPartial, seq, CurrentGenerationId));
        }
        else if (translated is not null)
        {
            // 译文到达：bilingual 显示两行；translation-only 只译文
            _sink.ShowSubtitle(new SubtitleItem(text, IsPartial: false, seq, CurrentGenerationId, source));
        }
        else if (mode == "bilingual")
        {
            // 原文先行：译文未到，中文行空着
            _sink.ShowSubtitle(new SubtitleItem(string.Empty, isPartial, seq, CurrentGenerationId, source));
        }
        // translation-only 且译文未到：不显示
    }

    private void SubmitDirect(string text, bool isPartial, long seq)
    {
        if (isPartial)
            return;
        SubmitFinalLocked(seq, text);
        _sink.ShowSubtitle(new SubtitleItem(text, IsPartial: false, Sequence: seq, GenerationId: CurrentGenerationId));
    }

    private void OnTranslationCompleted(TranslatedResult result)
    {
        if (result.GenerationId != CurrentGenerationId)
        {
            AppLog.Info("[Subtitle] OldGenerationDiscarded (translation result)");
            return;
        }

        string? sourceText;
        bool sourceFinal;
        lock (_utteranceGate)
        {
            if (_utterances.TryGetValue(result.UtteranceSeq, out var state))
            {
                if (result.IsPartial && state.FinalPinned)
                {
                    // 迟到的 Partial 译文不得回退已固定的 Final 字幕。
                    AppLog.Info($"[Subtitle] Seq={result.UtteranceSeq} 已 Final，迟到 Partial 译文忽略");
                    return;
                }

                if (!result.IsPartial)
                {
                    state.FinalPinned = true;
                    state.TranslatingFinal = false;
                }
                sourceText = state.SourceText;
                sourceFinal = state.SourceFinal;
            }
            else
            {
                sourceText = null;
                sourceFinal = false;
            }
        }

        // 译文到达：translation-only / bilingual 用 ShowModeAware 重发（原文从状态取回）
        if (_options.Subtitle.DisplayMode == "source-only")
            return; // 只显示原文，译文只进字幕历史不上屏

        ShowModeAware(sourceText ?? string.Empty, result.IsPartial, result.UtteranceSeq, result.ChineseText);
        _ = sourceFinal;
    }

    private void OnTranslationFailed(string message) =>
        AppLog.Warn($"[Subtitle] 翻译失败提示：{message}");

    private void MarkTranslationStarted(long seq, bool isPartial)
    {
        lock (_utteranceGate)
        {
            if (!_utterances.TryGetValue(seq, out var state))
            {
                state = new UtteranceState();
                _utterances[seq] = state;
            }
            if (isPartial)
                return;
            state.TranslatingFinal = true;
        }
    }

    private void SubmitFinalLocked(long seq, string text)
    {
        lock (_utteranceGate)
        {
            if (!_utterances.TryGetValue(seq, out var state))
            {
                state = new UtteranceState();
                _utterances[seq] = state;
            }
            state.FinalPinned = true;
            state.TranslatingFinal = false;
        }
    }

    /// <summary>停止时调用：取消在途翻译并清空旧队列，不能只靠 UI 忽略旧结果。</summary>
    public void CancelPendingAndReset()
    {
        _translationWorker?.CancelPendingAndReset();
        lock (_utteranceGate)
        {
            _utterances.Clear();
        }
        _sink.Clear();
    }

    public void Dispose()
    {
        if (_translationWorker is not null)
        {
            _translationWorker.TranslationCompleted -= OnTranslationCompleted;
            _translationWorker.TranslationFailed -= OnTranslationFailed;
        }
    }
}
