using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using GlobalSubtitle.Core.Logging;

namespace GlobalSubtitle.Core.Translation;

public enum OllamaCheckStatus
{
    NotInstalled,
    NotRunning,
    ModelMissing,
    Ready
}

public sealed record OllamaCheckResult(OllamaCheckStatus Status, string Detail);

/// <summary>
/// Detects a local Ollama endpoint and launches it when absent, so the translation
/// link never fails silently. Adapted from IPTV's OllamaLauncher concept.
/// </summary>
public static class OllamaLauncher
{
    public const string OllamaDownloadUrl = "https://ollama.com/download";
    public const string OllamaLibraryUrlPrefix = "https://ollama.com/library/";

    /// <summary>启动前一站式检查：未安装 / 未运行 / 模型缺失 / 就绪。模型名匹配兼容 tag（hy-mt3 ↔ hy-mt3:latest）。</summary>
    public static async Task<OllamaCheckResult> CheckAsync(string endpoint, string model, CancellationToken cancellationToken = default)
    {
        if (FindOllamaExe() is null)
            return new OllamaCheckResult(OllamaCheckStatus.NotInstalled, "未检测到 Ollama（PATH / 常见路径 / 程序目录均未找到）");

        if (!await IsAliveAsync(endpoint, cancellationToken).ConfigureAwait(false))
            return new OllamaCheckResult(OllamaCheckStatus.NotRunning, "Ollama 已安装但服务未运行（11434 端口无响应）");

        if (!await IsModelAvailableAsync(endpoint, model, cancellationToken).ConfigureAwait(false))
            return new OllamaCheckResult(OllamaCheckStatus.ModelMissing, $"翻译模型「{model}」未安装");
        return new OllamaCheckResult(OllamaCheckStatus.Ready, "Ollama 与翻译模型均就绪");
    }

    /// <summary>查找 ollama.exe：PATH → 常见安装路径 → 程序目录（含 ollama-portable 便携版）。</summary>
    public static string? FindOllamaExe()
    {
        // 优先找程序自带的便携版（环境助手下载到 EXE 同目录 ollama-portable/）
        var portableRoot = Path.Combine(AppContext.BaseDirectory, "ollama-portable");
        if (Directory.Exists(portableRoot))
        {
            try
            {
                var portableExe = Directory.EnumerateFiles(portableRoot, "ollama.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (portableExe is not null)
                    return portableExe;
            }
            catch { }
        }
        var localExe = Path.Combine(AppContext.BaseDirectory, "ollama.exe");
        if (File.Exists(localExe))
            return localExe;

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "ollama.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }

        var commonPaths = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Ollama", "ollama.exe"),
            @"C:\Ollama\ollama.exe"
        };
        return commonPaths.FirstOrDefault(File.Exists);
    }

    /// <summary>确保本地 Ollama 正在运行；未运行则尝试拉起。返回是否可用。</summary>
    public static async Task<bool> EnsureRunningAsync(string endpoint, int timeoutSeconds, CancellationToken cancellationToken = default)
    {
        if (!IsLocalEndpoint(endpoint))
            return true; // 远程地址交给连接测试处理

        if (await IsAliveAsync(endpoint, cancellationToken).ConfigureAwait(false))
        {
            AppLog.Info("[Ollama] 本地 Ollama 已在运行");
            return true;
        }

        var exe = FindOllamaExe();
        AppLog.Info("[Ollama] 本地 11434 端口无响应，尝试自动拉起 ollama serve ...");
        if (!TryStartOllamaServe(exe))
            return false;

        var deadline = Environment.TickCount64 + timeoutSeconds * 1000L;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            if (await IsAliveAsync(endpoint, cancellationToken).ConfigureAwait(false))
            {
                AppLog.Info("[Ollama] 本地 Ollama 已拉起并就绪");
                return true;
            }
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
        AppLog.Warn("[Ollama] 自动拉起后仍未就绪");
        return false;
    }

    /// <summary>检查所选翻译模型是否已安装（GET /api/tags；模型名匹配兼容 :latest 等任意 tag）。</summary>
    public static async Task<bool> IsModelAvailableAsync(string endpoint, string model, CancellationToken cancellationToken = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var baseUri = new Uri(endpoint);
            var tagsUrl = new Uri(baseUri, "/api/tags").ToString();
            var json = await http.GetStringAsync(tagsUrl, cancellationToken).ConfigureAwait(false);

            var target = model.Trim().ToLowerInvariant();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("models", out var models))
                return false;

            foreach (var m in models.EnumerateArray())
            {
                if (!m.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                    continue;
                var name = nameEl.GetString()?.ToLowerInvariant();
                if (string.IsNullOrEmpty(name))
                    continue;
                // 精确匹配或同 repo 任意 tag：hy-mt3 ↔ hy-mt3:latest
                if (name == target || name.StartsWith(target + ":", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>打开浏览器到指定下载页。</summary>
    public static void OpenDownloadPage(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            AppLog.Info($"[Ollama] 已打开下载页：{url}");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Ollama] 打开下载页失败：{ex.Message}");
        }
    }

    private static async Task<bool> IsAliveAsync(string endpoint, CancellationToken cancellationToken)
    {
        try
        {
            var uri = new Uri(endpoint);
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync(uri.Host, uri.Port, cts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLocalEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    private static bool TryStartOllamaServe(string? ollamaExe)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ollamaExe ?? "ollama",
                Arguments = "serve",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // 便携版：模型放在 ollama-portable/models，避免写入 C:\Users\.ollama
            if (!string.IsNullOrEmpty(ollamaExe))
            {
                var portableRoot = Path.Combine(AppContext.BaseDirectory, "ollama-portable");
                var full = Path.GetFullPath(ollamaExe);
                if (full.StartsWith(portableRoot, StringComparison.OrdinalIgnoreCase))
                    psi.Environment["OLLAMA_MODELS"] = Path.Combine(portableRoot, "models");
            }
            var process = Process.Start(psi);
            if (process is null)
            {
                AppLog.Warn("[Ollama] 启动 ollama serve 失败：请确认已安装 Ollama（https://ollama.com）");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Ollama] 启动 ollama serve 失败：{ex.Message}。请确认已安装 Ollama（https://ollama.com）");
            return false;
        }
    }
}
