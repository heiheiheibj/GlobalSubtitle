using GlobalSubtitle.Core.Configuration;
using GlobalSubtitle.Core.Models;
using GlobalSubtitle.Core.Translation;

namespace GlobalSubtitle.Tests;

public class OptionsStoreTests
{
    [Fact]
    public void Normalize_ClampsAllRanges()
    {
        var options = new GlobalSubtitleOptions();
        options.Speech.SilenceSplitMs = 99999;
        options.Speech.MaxChunkMs = 100;
        options.Speech.StreamingPreview = false; // v1 强制开启
        options.Speech.Language = "JAPANESE";
        options.Speech.ModelName = "large";
        options.Subtitle.FontSize = 999;

        options.Normalize();

        Assert.True(options.Speech.SilenceSplitMs is >= 150 and <= 2000);
        Assert.True(options.Speech.MaxChunkMs is >= 2500 and <= 15000);
        Assert.True(options.Speech.StreamingPreview); // 滚动 Partial 固定开启
        Assert.Equal("ja", options.Speech.Language);
        Assert.Equal("small", options.Speech.ModelName); // large 不在随包列表
        Assert.True(options.Subtitle.FontSize is >= 14 and <= 72);
    }

    [Fact]
    public void NormalizeLanguage_MapsChineseAliases()
    {
        Assert.Equal("zh", GlobalSubtitleOptions.NormalizeLanguage("中文"));
        Assert.Equal("zh", GlobalSubtitleOptions.NormalizeLanguage("zh"));
        Assert.Equal("yue", GlobalSubtitleOptions.NormalizeLanguage("cantonese"));
        Assert.Equal("en", GlobalSubtitleOptions.NormalizeLanguage("whatever"));
    }

    [Fact]
    public void ResolveModelPath_BundledNames()
    {
        var options = new GlobalSubtitleOptions();
        Assert.EndsWith("ggml-small.bin", options.ResolveModelFilePath());

        options.Speech.Language = "yue";
        Assert.EndsWith("ggml-small-cantonese.bin", options.ResolveModelFilePath());

        options.Speech.Language = "en";
        options.Speech.ModelName = "base";
        Assert.EndsWith("ggml-base.bin", options.ResolveModelFilePath());
    }

    [Fact]
    public void HttpTranslator_PromptSelection_MinimalForPartial()
    {
        var minimal = HttpTranslator.BuildSystemPrompt("ja", minimal: true);
        var full = HttpTranslator.BuildSystemPrompt("ja", minimal: false);

        Assert.NotEqual(minimal, full);
        Assert.Contains("实时字幕翻译", minimal);
        Assert.Contains("日文", full);
    }

    [Fact]
    public void ResolveChatCompletionsUrl_AppendsV1Path()
    {
        Assert.Equal("http://127.0.0.1:11434/v1/chat/completions",
            HttpTranslator.ResolveChatCompletionsUrl("http://127.0.0.1:11434"));
        Assert.EndsWith("/chat/completions",
            HttpTranslator.ResolveChatCompletionsUrl("http://127.0.0.1:11434/v1"));
    }
}
