using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlobalSubtitle.Setup;

public sealed record InstallProgress(int Percent, string Message);

/// <summary>
/// Ollama 便携版一键安装：下载 → 解压 → ollama pull → 启动服务。
/// 便携版统一放在 EXE 同目录下 ollama-portable/，模型放 ollama-portable/models，
/// 不写系统盘、不写注册表，主程序会自动在这个目录找到它。
/// </summary>
public sealed class OllamaInstaller
{
    public const string DefaultModel = "hy-mt3";
    public const string Endpoint = "http://127.0.0.1:11434";

    // ModelScope 优先（国内直连）；目前官方尚未在该站提供 Windows 二进制，若 404 自动回退 GitHub 官方直链。
    private static readonly string[] DownloadUrls =
    {
        "https://www.modelscope.cn/models/ollama/ollama-windows/resolve/master/ollama-windows-amd64.zip",
        "https://github.com/ollama/ollama/releases/latest/download/ollama-windows-amd64.zip"
    };

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "ollama-portable");
    private readonly IProgress<InstallProgress> _progress;

    public OllamaInstaller(IProgress<InstallProgress> progress) => _progress = progress;

    public string ZipPath => Path.Combine(_root, "ollama-windows-amd64.zip");

    /// <summary>安装包自带官方绿色版 zip（开箱即用包）：无需询问用户，直接解压安装。</summary>
    public bool HasBundledPackage => File.Exists(ZipPath);

    /// <summary>查找已有 Ollama：便携版 → PATH → 常见安装路径（与主程序同口径）。</summary>
    public string? FindExisting()
    {
        var portable = FindPortableExe();
        if (portable is not null)
            return portable;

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
        var common = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Ollama", "ollama.exe"),
            @"C:\Ollama\ollama.exe"
        };
        return common.FirstOrDefault(File.Exists);
    }

    private string? FindPortableExe()
    {
        if (!Directory.Exists(_root))
            return null;
        try
        {
            return Directory.EnumerateFiles(_root, "ollama.exe", SearchOption.AllDirectories).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> IsServiceAliveAsync(CancellationToken token = default)
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync("127.0.0.1", 11434, cts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    public async Task InstallAsync(CancellationToken token)
    {
        Directory.CreateDirectory(_root);
        var zip = ZipPath;

        if (!File.Exists(zip) || new FileInfo(zip).Length < 10_000_000)
            await DownloadAsync(zip, token).ConfigureAwait(false);
        else
            _progress.Report(new InstallProgress(-1, "已存在下载包，跳过下载"));

        var exe = ExtractBundled();

        // 先启动服务再判模型：随包模型缓存已存在时完全离线，跳过 ollama pull
        await StartServiceAsync(exe, token).ConfigureAwait(false);
        if (!await HasModelAsync(token).ConfigureAwait(false))
            await PullModelAsync(exe, token).ConfigureAwait(false);
    }

    /// <summary>把随包 zip 解压到 ollama-portable/ 并返回 ollama.exe。安装与 --verify-unzip 共用同一段代码。</summary>
    public string ExtractBundled()
    {
        Directory.CreateDirectory(_root);
        var zip = ZipPath;
        if (!File.Exists(zip))
            throw new FileNotFoundException("未找到随包 Ollama 官方 zip", zip);
        _progress.Report(new InstallProgress(-1, "正在解压 Ollama 便携版…"));
        ZipFile.ExtractToDirectory(zip, _root, overwriteFiles: true);
        var exe = FindPortableExe()
            ?? throw new InvalidOperationException("解压后未找到 ollama.exe，请检查下载包是否完整");
        _progress.Report(new InstallProgress(100, $"解压完成：{exe}"));
        return exe;
    }

    private async Task DownloadAsync(string destination, CancellationToken token)
    {
        Exception? lastError = null;
        foreach (var url in DownloadUrls)
        {
            var host = new Uri(url).Host;
            var temp = destination + ".part";
            try
            {
                _progress.Report(new InstallProgress(0, $"从 {host} 下载 Ollama 便携版（约 1.7 GB）…"));
                using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var total = response.Content.Headers.ContentLength ?? 1_742_541_101L;
                await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                {
                    var buffer = new byte[81920];
                    long readTotal = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        readTotal += read;
                        var percent = (int)Math.Min(99, readTotal * 100 / Math.Max(1, total));
                        _progress.Report(new InstallProgress(percent,
                            $"下载中 {host}：{readTotal / 1024 / 1024} / {total / 1024 / 1024} MB"));
                    }
                }
                if (new FileInfo(temp).Length < 10_000_000)
                    throw new InvalidOperationException("下载文件过小，可能不是有效的安装包");
                File.Move(temp, destination, overwrite: true);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                _progress.Report(new InstallProgress(-1, $"{host} 下载失败（{ex.Message}），尝试下一个源…"));
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        throw new InvalidOperationException("所有下载源均失败", lastError);
    }

    public async Task PullModelAsync(string exe, CancellationToken token)
    {
        _progress.Report(new InstallProgress(0, $"正在拉取翻译模型 {DefaultModel}（首次约需几分钟）…"));
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"pull {DefaultModel}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        };
        psi.Environment["OLLAMA_MODELS"] = Path.Combine(_root, "models");

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ollama pull");
        var regex = new Regex(@"(\d{1,3})%", RegexOptions.Compiled);
        void OnLine(object? sender, DataReceivedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.Data))
                return;
            var match = regex.Match(e.Data);
            int pct = match.Success ? Math.Min(99, int.Parse(match.Groups[1].Value)) : -1;
            _progress.Report(new InstallProgress(pct, e.Data.Length > 120 ? e.Data[..120] : e.Data));
        }
        process.OutputDataReceived += OnLine;
        process.ErrorDataReceived += OnLine;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ollama pull 失败（退出码 {process.ExitCode}），请检查网络后重试");
    }

    public async Task StartServiceAsync(string exe, CancellationToken token)
    {
        _progress.Report(new InstallProgress(-1, "正在启动 Ollama 服务…"));
        if (!await IsServiceAliveAsync(token).ConfigureAwait(false))
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "serve",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!
            };
            psi.Environment["OLLAMA_MODELS"] = Path.Combine(_root, "models");
            Process.Start(psi);
        }

        for (var i = 0; i < 60; i++)
        {
            if (await IsServiceAliveAsync(token).ConfigureAwait(false))
            {
                _progress.Report(new InstallProgress(100, "Ollama 服务已就绪"));
                return;
            }
            await Task.Delay(500, token).ConfigureAwait(false);
        }
        throw new InvalidOperationException("Ollama 服务启动超时（30秒），请手动运行 ollama serve 检查错误");
    }

    /// <summary>GET /api/tags 检查模型（tag 宽容：hy-mt3 匹配 hy-mt3:latest）。</summary>
    public static async Task<bool> HasModelAsync(CancellationToken token = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var json = await http.GetStringAsync(Endpoint + "/api/tags", token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("models", out var models))
                return false;
            foreach (var m in models.EnumerateArray())
            {
                var name = m.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()?.ToLowerInvariant()
                    : null;
                if (name == DefaultModel || name?.StartsWith(DefaultModel + ":", StringComparison.Ordinal) == true)
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
