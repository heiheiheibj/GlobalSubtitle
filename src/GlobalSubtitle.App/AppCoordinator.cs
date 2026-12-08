using GlobalSubtitle.Core.Audio;
using GlobalSubtitle.Core.Configuration;
using GlobalSubtitle.Core.Logging;
using GlobalSubtitle.Core.Models;
using GlobalSubtitle.Core.Speech;
using GlobalSubtitle.Core.Subtitle;
using GlobalSubtitle.Core.Translation;

namespace GlobalSubtitle.App;

/// <summary>
/// App-level lifecycle coordinator: builds the audio→speech→translation→subtitle pipeline,
/// owns GenerationId across start/stop/device/language/model changes, and forwards events to
/// the UI thread via SynchronizationContext.
/// </summary>
public sealed class AppCoordinator : IDisposable
{
    private readonly SynchronizationContext _uiContext;
    private readonly Func<GlobalSubtitleOptions> _optionsProvider;
    private readonly Action<string> _statusChanged;

    private AudioBuffer? _audioBuffer;
    private AutoResetEvent? _audioSignal;
    private WasapiLoopbackCaptureService? _capture;
    private WhisperService? _whisper;
    private SpeechRecognitionWorker? _speechWorker;
    private HttpTranslator? _translator;
    private TranslationWorker? _translationWorker;
    private SubtitleCoordinator? _subtitleCoordinator;

    private long _generationId;
    private int _capturing;

    public AppCoordinator(Func<GlobalSubtitleOptions> optionsProvider, Action<string> statusChanged)
    {
        _optionsProvider = optionsProvider ?? throw new ArgumentNullException(nameof(optionsProvider));
        _statusChanged = statusChanged ?? throw new ArgumentNullException(nameof(statusChanged));
        _uiContext = SynchronizationContext.Current ?? new SynchronizationContext();
    }

    public bool IsCapturing => Volatile.Read(ref _capturing) == 1;
    public long CurrentGenerationId => Interlocked.Read(ref _generationId);
    public string BackendLabel => _whisper?.ActiveBackendLabel ?? "未加载";
    public event Action<string>? ErrorReported;
    public event Action<bool>? CapturingChanged;

    public async Task StartCaptureAsync()
    {
        if (Interlocked.Exchange(ref _capturing, 1) == 1)
            return;
        try
        {
            var options = _optionsProvider();

            // 新会话：递增 GenerationId（会话生命周期），旧任务物理清空。
            Interlocked.Increment(ref _generationId);
            _subtitleCoordinator?.CancelPendingAndReset();
            _subtitleCoordinator?.NextGeneration();

            if (_audioBuffer is null)
            {
                _audioSignal = new AutoResetEvent(false);
                _audioBuffer = new AudioBuffer(AudioBufferCapacitySamples);
                _capture = new WasapiLoopbackCaptureService(options.Audio, _audioBuffer, _audioSignal);
                _capture.DataCaptured += OnAudioDataCaptured;
                _capture.CaptureError += OnCaptureError;
                _capture.DeviceChanged += OnDeviceChanged;

                _whisper = new WhisperService(options.Speech);
                _speechWorker = new SpeechRecognitionWorker(
                    options.Speech, _audioBuffer, _audioSignal, _whisper,
                    () => CurrentGenerationId);
                _speechWorker.UtteranceRecognized += OnUtteranceRecognized;
                _speechWorker.WorkerError += OnWorkerError;

                _translator = new HttpTranslator(
                    options.Translation, null,
                    () => GlobalSubtitleOptions.NormalizeLanguage(_optionsProvider().Speech.Language));
                _translator.TranslationFailed += OnTranslationFailed;

                _translationWorker = new TranslationWorker(_translator, () => CurrentGenerationId);
                _subtitleCoordinator = new SubtitleCoordinator(options, SubtitleSink!, () => CurrentGenerationId, _translationWorker);
            }

            // 首次启动 coordinator 在此才创建，会话重置必须在创建之后执行
            _subtitleCoordinator.NextGeneration();

            // 设备格式探明后再启动识别（重采样器按实际格式重建）。
            var defaultFormat = await GetDefaultFormatAsync().ConfigureAwait(false);
            _speechWorker?.UpdateSourceFormat(defaultFormat.SampleRate, defaultFormat.Channels);

            await _capture!.StartAsync().ConfigureAwait(false);

            // 采集真正起来后才显示字幕条：字幕框可见 ⇔ 采集运行中（用户的状态心智模型）
            SubtitleSink?.SetPaused(false);

            if (_speechWorker is not null)
                await _speechWorker.StartAsync().ConfigureAwait(false);
            _translationWorker?.Start();

            // 后台只做预热兜底：拉起与安装提示已在启动前弹框交互处理（TrayAppContext.EnsureTranslationReadyAsync）
            _ = Task.Run(async () =>
            {
                try
                {
                    var check = await OllamaLauncher.CheckAsync(
                        options.Translation.Endpoint, options.Translation.Model).ConfigureAwait(false);
                    if (check.Status == OllamaCheckStatus.Ready)
                        await _translator!.WarmUpAsync().ConfigureAwait(false);
                    else
                        AppLog.Info($"[App] Ollama 后台检查：{check.Detail}（字幕以原文显示）");
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[App] Ollama 后台检查异常：{ex.Message}");
                }
            });

            AppLog.Info($"[App] 采集已启动（GenerationId={CurrentGenerationId}，语言={GlobalSubtitleOptions.GetLanguageDisplayName(options.Speech.Language)}）");
            OnCapturingChanged(true);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _capturing, 0);
            AppLog.Error("[App] 启动采集失败", ex);
            SubtitleSink?.SetPaused(true);
            ReportError($"启动失败：{ex.Message}");
            throw;
        }
    }

    /// <param name="hideOverlay">false = 语言切换等场景保持字幕条可见（"正在切换"提示不被隐藏）。</param>
    public async Task StopCaptureAsync(bool hideOverlay = true)
    {
        if (Interlocked.Exchange(ref _capturing, 0) == 0)
            return;
        try
        {
            // 停止时取消旧会话任务并清空队列，不能只靠 UI 忽略旧结果。
            _translationWorker?.Stop();
            _speechWorker?.Stop();
            if (_capture is not null)
                await _capture.StopAsync().ConfigureAwait(false);
            _subtitleCoordinator?.CancelPendingAndReset();
            Interlocked.Increment(ref _generationId);
            _translator?.ClearContext();
            if (hideOverlay)
                SubtitleSink?.SetPaused(true); // 停止后隐藏字幕条（黑框不出现）
            AppLog.Info("[App] 采集已停止");
        }
        finally
        {
            OnCapturingChanged(false);
        }
    }

    /// <summary>语言/模型变化：递增 GenerationId、重置会话状态；正在采集则保持采集。</summary>
    public async Task NotifyConfigurationChangedAsync(bool speechConfigChanged)
    {
        if (!IsCapturing)
        {
            _subtitleCoordinator?.NextGeneration();
            return;
        }

        _subtitleCoordinator?.CancelPendingAndReset();
        _subtitleCoordinator?.NextGeneration();
        _whisper?.ResetHistory();
        _translator?.ClearContext();
        if (speechConfigChanged && _whisper is not null)
        {
            // 切换期间保持字幕条可见（hideOverlay=false），"正在准备显示X文"提示不被隐藏
            await StopCaptureAsync(hideOverlay: false).ConfigureAwait(false);
            await StartCaptureAsync().ConfigureAwait(false);
        }
    }

    /// <summary>设备格式变化时重建重采样器。</summary>
    public void UpdateSourceFormat(int sampleRate, int channels) =>
        _speechWorker?.UpdateSourceFormat(sampleRate, channels);

    private async Task<(int SampleRate, int Channels)> GetDefaultFormatAsync()
    {
        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(
                NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Console);
            using var probe = new NAudio.Wave.WasapiLoopbackCapture(device);
            return (probe.WaveFormat.SampleRate, probe.WaveFormat.Channels);
        }
        catch
        {
            return (48000, 2);
        }
    }

    private int AudioBufferCapacitySamples => 16000 * 4 * 5; // 约 5 秒（16k mono Float32 按 4x 余量）

    public ISubtitleSink? SubtitleSink { get; set; }

    private void OnAudioDataCaptured(AudioDataEventArgs e)
    {
        if (!IsCapturing)
            return;
        UpdateSourceFormat(e.Format.SampleRate, e.Format.Channels);
    }

    private void OnCaptureError(AudioCaptureError error)
    {
        AppLog.Warn($"[Audio] {error.Message}");
        ReportError(error.Message);
    }

    private void OnDeviceChanged(AudioDeviceChange change)
    {
        AppLog.Info($"[Audio] 设备变化：{change.Kind} {change.DeviceId}");
        if (change.Kind == AudioDeviceChangeKind.DeviceRemoved &&
            _optionsProvider().Audio.DeviceMode == "fixed")
        {
            ReportError("指定的播放设备已移除，等待设备恢复");
        }
    }

    private void OnUtteranceRecognized(RecognizedUtterance utterance)
    {
        var coordinator = _subtitleCoordinator;
        if (coordinator is null)
            return;
        _uiContext.Post(_ => coordinator.OnSpeechRecognized(utterance), null);
    }

    private void OnWorkerError(string message) => ReportError(message);

    private void OnTranslationFailed(string message) => ReportError(message);

    private void ReportError(string message)
    {
        _statusChanged(message);
        ErrorReported?.Invoke(message);
    }

    private void OnCapturingChanged(bool capturing)
    {
        _statusChanged(capturing ? "字幕运行中" : "已停止");
        CapturingChanged?.Invoke(capturing);
    }

    public void Dispose()
    {
        _subtitleCoordinator?.Dispose();
        _translationWorker?.Dispose();
        _speechWorker?.Dispose();
        _whisper?.Dispose();
        _capture?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
