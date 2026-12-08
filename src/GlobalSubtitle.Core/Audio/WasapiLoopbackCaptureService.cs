using GlobalSubtitle.Core.Logging;
using GlobalSubtitle.Core.Models;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace GlobalSubtitle.Core.Audio;

/// <summary>
/// NAudio WASAPI Endpoint Loopback capture of the system mix.
/// - Callback only copies PCM into an owned buffer (never blocks the audio thread).
/// - Registers MMDevice notifications for default-device changes / device removal.
/// - Joint silent-failure detection: N seconds without valid samples + device-list change
///   triggers a rebuild (an existing playback stream can keep writing to the old device).
/// </summary>
public sealed class WasapiLoopbackCaptureService : ISystemAudioCapture, IAsyncDisposable
{
    private readonly GlobalSubtitleOptions.AudioOptions _options;
    private readonly AudioBuffer _targetBuffer;
    private readonly AutoResetEvent _dataSignal;
    private readonly MMDeviceEnumerator _deviceEnumerator = new();
    private readonly DeviceNotificationClient _notificationClient;

    private WasapiLoopbackCapture? _capture;
    private MMDevice? _device;
    private AudioResampler? _resampler;
    private System.Threading.Timer? _silentTimer;
    private long _lastDataTick;
    private long _lastSampleCount;
    private volatile bool _running;
    private volatile bool _disposed;
    private int _rebuilding;
    private string? _boundDeviceId;

    public event Action<AudioDataEventArgs>? DataCaptured;
    public event Action<AudioCaptureError>? CaptureError;
    public event Action<AudioDeviceChange>? DeviceChanged;

    public WasapiLoopbackCaptureService(GlobalSubtitleOptions.AudioOptions options, AudioBuffer targetBuffer, AutoResetEvent dataSignal)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _targetBuffer = targetBuffer ?? throw new ArgumentNullException(nameof(targetBuffer));
        _dataSignal = dataSignal ?? throw new ArgumentNullException(nameof(dataSignal));
        _notificationClient = new DeviceNotificationClient(this);
    }

    public bool IsRunning => _running;

    public IReadOnlyList<AudioDeviceInfo> EnumerateDevices()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            var defaultId = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console)?.ID;
            foreach (var device in _deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                list.Add(new AudioDeviceInfo(device.ID, device.FriendlyName, device.ID == defaultId));
                device.Dispose();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("[Audio] 枚举播放设备失败", ex);
        }
        return list;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_running)
            return;

        await Task.Run(() =>
        {
            BindDevice();
            _lastDataTick = Environment.TickCount64;
            _lastSampleCount = _targetBuffer.Count;
            _running = true;
            _silentTimer = new System.Threading.Timer(CheckSilentFailure, null,
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
            _deviceEnumerator.RegisterEndpointNotificationCallback(_notificationClient);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!_running)
            return;
        _running = false;
        await Task.Run(() =>
        {
            try { _deviceEnumerator.UnregisterEndpointNotificationCallback(_notificationClient); } catch { }
            _silentTimer?.Dispose();
            _silentTimer = null;
            TeardownCapture();
        }, cancellationToken).ConfigureAwait(false);
    }

    private void BindDevice()
    {
        try
        {
            _device = ResolveDevice();
            if (_device is null)
            {
                CaptureError?.Invoke(new AudioCaptureError("未找到可用的播放设备，请连接音频输出设备后重试"));
                return;
            }

            _boundDeviceId = _device.ID;
            _capture = new WasapiLoopbackCapture(_device)
            {
                ShareMode = AudioClientShareMode.Shared
            };
            _capture.DataAvailable += OnDataAvailable;
            _capture.StartRecording();

            _resampler = new AudioResampler(_capture.WaveFormat.SampleRate, _capture.WaveFormat.Channels);
            AppLog.Info($"[Audio] 环回采集已启动：{_device.FriendlyName} @ {_capture.WaveFormat.SampleRate}Hz x{_capture.WaveFormat.Channels}ch {_capture.WaveFormat.BitsPerSample}bit");
        }
        catch (Exception ex)
        {
            CaptureError?.Invoke(new AudioCaptureError($"启动环回采集失败：{ex.Message}", ex));
            TeardownCapture();
        }
    }

    private MMDevice? ResolveDevice()
    {
        if (_options.DeviceMode == "fixed" && !string.IsNullOrWhiteSpace(_options.DeviceId))
        {
            foreach (var device in _deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                if (string.Equals(device.ID, _options.DeviceId, StringComparison.OrdinalIgnoreCase))
                    return device;
            }
            CaptureError?.Invoke(new AudioCaptureError("指定的播放设备不可用，已回退到系统默认设备"));
        }
        return _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
    }

    /// <summary>
    /// Capture callback: convert raw bytes to Float32 (by actual WaveFormat), push into the owned
    /// ring buffer and pulse the consumer signal. Everything here is O(n) copy — no inference,
    /// no HTTP, no UI.
    /// </summary>
    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_running || e.BytesRecorded <= 0 || _resampler is null)
            return;

        _lastDataTick = Environment.TickCount64;

        try
        {
            var format = _capture!.WaveFormat;
            var floats = AudioResampler.ConvertBytesToFloat(e.Buffer.AsSpan(0, e.BytesRecorded), format);
            if (floats.Length == 0)
                return;

            _lastSampleCount = floats.Length;
            _targetBuffer.Write(floats);
            _dataSignal.Set();

            DataCaptured?.Invoke(new AudioDataEventArgs(
                floats.AsMemory(), format, Environment.TickCount64));
        }
        catch (Exception ex)
        {
            AppLog.Error("[Audio] 采集回调处理异常", ex);
        }
    }

    /// <summary>
    /// Joint silent-failure check: if no valid samples for N seconds AND the device list changed
    /// since binding (or the default device changed), rebuild capture. Pure polling on a timer
    /// would miss the case where the old stream keeps the old device alive.
    /// </summary>
    private void CheckSilentFailure(object? state)
    {
        if (!_running)
            return;

        var silentMs = Environment.TickCount64 - _lastDataTick;
        if (silentMs < _options.SilentFailureSeconds * 1000)
            return;

        try
        {
            var currentDefault = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console)?.ID;
            if (string.Equals(currentDefault, _boundDeviceId, StringComparison.OrdinalIgnoreCase))
                return;

            AppLog.Warn("[Audio] 静默失效检测：默认设备已变化且长时间无音频样本，重建采集");
            DeviceChanged?.Invoke(new AudioDeviceChange(AudioDeviceChangeKind.DefaultDeviceChanged, currentDefault));
            _ = RebuildCaptureAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("[Audio] 静默失效检测异常", ex);
        }
    }

    private async Task RebuildCaptureAsync()
    {
        if (Interlocked.Exchange(ref _rebuilding, 1) == 1)
            return;
        try
        {
            if (!_running)
                return;
            TeardownCapture();
            await Task.Delay(300).ConfigureAwait(false);
            BindDevice();
            _lastDataTick = Environment.TickCount64;
        }
        finally
        {
            Interlocked.Exchange(ref _rebuilding, 0);
        }
    }

    private void TeardownCapture()
    {
        try
        {
            if (_capture is not null)
            {
                _capture.DataAvailable -= OnDataAvailable;
                _capture.StopRecording();
                _capture.Dispose();
            }
        }
        catch { }
        _capture = null;
        _device?.Dispose();
        _device = null;
        _resampler = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private sealed class DeviceNotificationClient : IMMNotificationClient
    {
        private readonly WasapiLoopbackCaptureService _owner;
        public DeviceNotificationClient(WasapiLoopbackCaptureService owner) => _owner = owner;

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string? defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Console)
            {
                AppLog.Info($"[Audio] 默认播放设备切换：{defaultDeviceId}");
                _owner.DeviceChanged?.Invoke(new AudioDeviceChange(AudioDeviceChangeKind.DefaultDeviceChanged, defaultDeviceId));
                _ = _owner.RebuildCaptureAsync();
            }
        }

        public void OnDeviceAdded(string deviceId) =>
            _owner.DeviceChanged?.Invoke(new AudioDeviceChange(AudioDeviceChangeKind.DeviceListChanged, deviceId));

        public void OnDeviceRemoved(string deviceId) =>
            _owner.DeviceChanged?.Invoke(new AudioDeviceChange(AudioDeviceChangeKind.DeviceRemoved, deviceId));

        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            if (newState != DeviceState.Active)
                _owner.DeviceChanged?.Invoke(new AudioDeviceChange(AudioDeviceChangeKind.DeviceRemoved, deviceId));
        }

        public void OnPropertyValueChanged(string deviceId, PropertyKey propertyKey) { }
    }
}
