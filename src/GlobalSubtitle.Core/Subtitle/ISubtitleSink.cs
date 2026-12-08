using GlobalSubtitle.Core.Models;

namespace GlobalSubtitle.Core.Subtitle;

using SubtitleDisplayOptions = GlobalSubtitle.Core.Models.GlobalSubtitleOptions.SubtitleDisplayOptions;

/// <summary>A subtitle entry carrying the identity needed for ordering and invalidation.</summary>
public sealed record SubtitleItem(
    string Text,
    bool IsPartial,
    long Sequence,
    long GenerationId,
    /// <summary>识别原文（双语模式下与译文同显；中文会话为空）。</summary>
    string? SourceText = null);

public interface ISubtitleSink
{
    void ShowSubtitle(SubtitleItem item);
    void Clear();
    void SetPaused(bool paused);
    void ApplyStyle(SubtitleDisplayOptions options);
}
