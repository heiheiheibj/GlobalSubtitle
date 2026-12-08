using NAudio.Wave;

namespace GlobalSubtitle.Core.Audio;

public sealed record AudioDeviceInfo(string Id, string FriendlyName, bool IsDefault);

/// <summary>
/// Data arriving from the capture callback (already converted to Float32 interleaved PCM).
/// Note: ReadOnlyMemory does NOT extend the lifetime of the underlying buffer — the capture
/// service always copies into an owned buffer before raising the event.
/// </summary>
public sealed record AudioDataEventArgs(
    ReadOnlyMemory<float> Data,
    WaveFormat Format,
    long Timestamp);

public sealed record AudioCaptureError(string Message, Exception? Exception = null);

/// <summary>设备变化类型：默认设备切换 / 指定设备被移除 / 设备列表变化。</summary>
public enum AudioDeviceChangeKind
{
    DefaultDeviceChanged,
    DeviceRemoved,
    DeviceListChanged
}

public sealed record AudioDeviceChange(AudioDeviceChangeKind Kind, string? DeviceId);

public interface ISystemAudioCapture : IAsyncDisposable
{
    event Action<AudioDataEventArgs>? DataCaptured;
    event Action<AudioCaptureError>? CaptureError;
    event Action<AudioDeviceChange>? DeviceChanged;

    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);

    IReadOnlyList<AudioDeviceInfo> EnumerateDevices();
}
