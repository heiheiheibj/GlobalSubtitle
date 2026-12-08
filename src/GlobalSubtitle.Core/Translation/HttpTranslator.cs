using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GlobalSubtitle.Core.Logging;
using GlobalSubtitle.Core.Models;

namespace GlobalSubtitle.Core.Translation;

/// <summary>
/// OpenAI-compatible Chat Completions translator for local Ollama.
/// Two prompt tracks (plan decision C): a minimal prompt for fast Partial translation and a
/// full prompt with weak-reference context for Final translation.
/// Adapted from d:/iptv/src/IptvDesktop/Translation/HttpTranslator.cs.
/// </summary>
public sealed class HttpTranslator : ITranslator, IDisposable
{
    public const string FullSystemPrompt =
        "你是一个实时字幕翻译器。\n\n" +
        "请将输入的内容翻译为自然、准确的简体中文。\n\n" +
        "要求：\n" +
        "1. 只输出简体中文译文。\n" +
        "2. 不输出原文。\n" +
        "3. 不添加解释、注释和翻译说明。\n" +
        "4. 保留原文中的人名、地名、数字和专有名词。\n" +
        "5. 使用适合视频字幕的简洁表达。\n" +
        "6. 不要擅自补充原文没有的信息。\n" +
        "7. 如果输入不是有效语句，返回空字符串。";

    /// <summary>Partial 极简 prompt：只翻当前短句、不带上下文、限制输出，追求最快返回。</summary>
    public const string MinimalSystemPrompt =
        "实时字幕翻译。把输入翻译成简体中文，只输出译文，不解释。无效输入返回空。";

    public static string BuildSystemPrompt(string? sourceLanguage, bool minimal)
    {
        if (minimal)
            return MinimalSystemPrompt;

        return GlobalSubtitleOptions.NormalizeLanguage(sourceLanguage) switch
        {
            "ja" => FullSystemPrompt.Replace("翻译为自然、准确的简体中文", "将输入的日文翻译为自然、准确的简体中文"),
            "ko" => FullSystemPrompt.Replace("翻译为自然、准确的简体中文", "将输入的韩文翻译为自然、准确的简体中文"),
            "yue" =>
                "你是一个实时字幕翻译器。\n\n" +
                "请将输入的粤语（包含香港/广东口语及夹杂英文词汇）翻译为自然、流畅的简体中文普通话字幕。\n\n" +
                "要求：\n" +
                "1. 只输出简体中文普通话译文。\n" +
                "2. 将粤语方言助词与口语词（如「咗」「嘅」「哋」「唔」「喺」等）改写为自然的标准普通话表达。\n" +
                "3. 不添加解释、注释和翻译说明。\n" +
                "4. 保留原文中的人名、地名、数字和专有名词。\n" +
                "5. 使用适合视频字幕的简洁表达。\n" +
                "6. 不要擅自补充原文没有的信息。\n" +
                "7. 如果输入不是有效粤语或中文语句，返回空字符串。",
            _ => FullSystemPrompt
        };
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly GlobalSubtitleOptions.TranslationOptions _options;
    private readonly Func<string> _getSourceLanguage;
    private readonly HttpClient _httpClient;
    private readonly object _contextGate = new();

    private string? _lastSource;
    private string? _lastChinese;
    private volatile bool _disposed;

    public event Action<string>? TranslationFailed;
    public string? LastErrorMessage { get; private set; }

    public HttpTranslator(
        GlobalSubtitleOptions.TranslationOptions options,
        HttpMessageHandler? handler = null,
        Func<string>? getSourceLanguage = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _getSourceLanguage = getSourceLanguage ?? (() => "en");
        _httpClient = handler is not null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient();
    }

    public void ClearContext()
    {
        lock (_contextGate)
        {
            _lastSource = null;
            _lastChinese = null;
        }
    }

    /// <summary>Pre-warms the local Ollama model to eliminate cold-start on the first subtitle.</summary>
    public async Task WarmUpAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(_options.Endpoint) || string.IsNullOrWhiteSpace(_options.Model))
            return;

        var endpoint = ResolveChatCompletionsUrl(_options.Endpoint);
        if (!IsLocalhostUrl(endpoint))
            return;

        try
        {
            var payload = new ChatCompletionRequest
            {
                Model = _options.Model.Trim(),
                Temperature = 0.0,
                MaxTokens = 1,
                KeepAlive = "15m",
                Messages = new[] { new ChatMessage("user", "Hi") }
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Min(15, _options.TimeoutSeconds + 5)));
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            using var resp = await _httpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                AppLog.Info($"[Translate] 本地模型预热完成：{_options.Model}");
        }
        catch
        {
            // 预热失败不影响后续正常字幕流程
        }
    }

    public async Task<string> TranslateAsync(
        string sourceText,
        bool isPartial,
        CancellationToken cancellationToken)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sourceText))
            return string.Empty;

        var endpoint = ResolveChatCompletionsUrl(_options.Endpoint);
        if (string.IsNullOrEmpty(endpoint) || string.IsNullOrWhiteSpace(_options.Model))
        {
            ReportFailure("翻译未配置：请在设置中填写 Ollama Endpoint 和翻译模型");
            return string.Empty;
        }

        string sourceLang = _getSourceLanguage();
        // 方案 C：Partial 走极简 prompt + 小 max_tokens；Final 走完整 prompt + 上下文。
        string systemPrompt = BuildSystemPrompt(sourceLang, minimal: isPartial);
        string userPrompt = isPartial
            ? sourceText.Trim()
            : BuildUserPromptWithReference(sourceText.Trim(), sourceLang);
        int maxTokens = isPartial ? _options.PartialMaxTokens : _options.MaxTokens;
        bool useStream = _options.StreamOutput && !isPartial;

        var payload = new ChatCompletionRequest
        {
            Model = _options.Model.Trim(),
            Temperature = Math.Clamp(_options.Temperature, 0, 1),
            MaxTokens = Math.Clamp(maxTokens, 16, 1024),
            Stream = useStream ? true : null,
            KeepAlive = IsLocalhostUrl(endpoint) ? "15m" : null,
            Messages = new[]
            {
                new ChatMessage("system", systemPrompt),
                new ChatMessage("user", userPrompt)
            }
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        try
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                AppLog.Warn($"[Translate] HTTP {status}");
                var userMsg = status switch
                {
                    401 or 403 => $"翻译鉴权失败（HTTP {status}）：请检查 API Key 是否正确",
                    404 => $"翻译接口或模型不存在（HTTP 404）：请确认模型「{_options.Model.Trim()}」已安装（ollama pull {_options.Model.Trim()}）",
                    >= 500 => $"翻译服务端异常（HTTP {status}）：请检查 Ollama 状态",
                    _ => $"翻译请求失败（HTTP {status}）"
                };
                ReportFailure(userMsg);
                return string.Empty;
            }

            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var translated = ExtractContent(body);

            if (string.IsNullOrWhiteSpace(translated))
                return string.Empty;

            LastErrorMessage = null;
            translated = translated.Trim();
            if (!isPartial)
            {
                lock (_contextGate)
                {
                    _lastSource = sourceText.Trim();
                    _lastChinese = translated;
                }
            }
            return translated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            AppLog.Warn($"[Translate] 请求超时（>{_options.TimeoutSeconds}s），已丢弃本段");
            ReportFailure($"翻译请求超时（>{_options.TimeoutSeconds}s）：模型响应过慢或服务负载过高");
            return string.Empty;
        }
        catch (HttpRequestException ex)
        {
            AppLog.Warn($"[Translate] 请求连接失败：{ex.Message}");
            ReportFailure("无法连接翻译服务：请确认 Ollama 已启动");
            return string.Empty;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] 请求失败（已忽略）：{ex.Message}");
            ReportFailure($"翻译请求失败：{ex.Message}");
            return string.Empty;
        }
    }

    private string BuildUserPromptWithReference(string currentText, string sourceLanguage)
    {
        string? prevSource;
        string? prevZh;
        lock (_contextGate)
        {
            prevSource = _lastSource;
            prevZh = _lastChinese;
        }

        if (string.IsNullOrEmpty(prevSource) || string.IsNullOrEmpty(prevZh))
            return currentText;

        var langLabel = GlobalSubtitleOptions.GetLanguageDisplayName(sourceLanguage);
        return $"前文参考（仅用于理解代词指代，严禁把前文内容合并输出到当前译文中）：\n" +
               $"上一句{langLabel}：{prevSource}\n" +
               $"上一句中文：{prevZh}\n\n" +
               $"当前需要翻译的{langLabel}：\n{currentText}";
    }

    public static string ResolveChatCompletionsUrl(string? rawEndpoint)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
            return string.Empty;

        var trimmed = rawEndpoint.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return trimmed;

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.Query))
        {
            return trimmed;
        }

        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed.TrimEnd('/') + "/chat/completions";

        if (string.IsNullOrEmpty(path))
            return trimmed.TrimEnd('/') + "/v1/chat/completions";

        return trimmed;
    }

    private void ReportFailure(string userMessage)
    {
        LastErrorMessage = userMessage;
        TranslationFailed?.Invoke(userMessage);
    }

    private static string ExtractContent(string responseJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return string.Empty;

            var first = choices[0];
            if (first.TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString() ?? string.Empty;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] JSON 解析失败：{ex.Message}");
        }
        return string.Empty;
    }

    private static bool IsLocalhostUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _httpClient.Dispose();
    }

    private sealed class ChatCompletionRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = string.Empty;

        [JsonPropertyName("temperature")]
        public double Temperature { get; set; }

        [JsonPropertyName("max_tokens")]
        public int? MaxTokens { get; set; }

        [JsonPropertyName("stream")]
        public bool? Stream { get; set; }

        [JsonPropertyName("keep_alive")]
        public string? KeepAlive { get; set; }

        [JsonPropertyName("messages")]
        public ChatMessage[] Messages { get; set; } = Array.Empty<ChatMessage>();
    }

    private sealed record ChatMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);
}
