using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GlobalSubtitle.Core.Update;

public sealed record UpdateAssetInfo(string Name, string DownloadUrl, string? Sha256, long? Size);

public sealed record UpdateCheckResult(
    Version CurrentVersion,
    Version LatestVersion,
    string? ReleaseNotes,
    string ReleasePageUrl,
    UpdateAssetInfo? PatchAsset,
    bool HasUpdate,
    string? Error);

/// <summary>
/// GitHub Releases 更新检查（照搬 IPTV 的机制）：版本比较 → 仅自动下载带合法 SHA-256 的 HTTPS 补丁 →
/// 哈希校验 → 外部 PowerShell 等待进程退出后覆盖文件并重启助手（助手再拉起主程序）。
/// 本文件为共享源码：App 经 Core 引用，Setup 项目以 Compile Link 直接编译，不引入 Whisper 依赖。
/// </summary>
public static class UpdateService
{
    public const string RepoOwner = "heiheiheibj";
    public const string RepoName = "GlobalSubtitle";
    private const string LatestApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";
    private const string UserAgent = "GlobalSubtitle-Updater/1.0";
    private const long MinValidExeBytes = 100 * 1024;
    private static readonly TimeSpan MetaTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static Version CurrentVersion()
    {
        // 优先取入口/调用程序集：App 与 Setup 各自设置了 <Version>；
        // Core.dll 只是共享源码的宿主，版本固定 1.0.0，不能作为用户可见版本号。
        foreach (var asm in new[] { Assembly.GetEntryAssembly(), Assembly.GetCallingAssembly(), typeof(UpdateService).Assembly })
        {
            var name = asm?.GetName();
            if (name?.Name?.StartsWith("GlobalSubtitle", StringComparison.OrdinalIgnoreCase) == true && name.Version is not null)
                return Normalize(name.Version);
        }
        return Normalize(typeof(UpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0));
    }

    private static Version Normalize(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static string FormatVersion(Version v) =>
        new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build)).ToString(3);

    public static bool TryParseTagVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        var s = tag.Trim().TrimStart('v', 'V');
        var cut = s.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0)
            s = s[..cut];
        return Version.TryParse(s, out version!);
    }

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken token = default)
    {
        var current = CurrentVersion();
        try
        {
            using var http = new HttpClient { Timeout = MetaTimeout };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await http.GetAsync(LatestApiUrl, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return await CheckViaWebRedirectAsync(current, token).ConfigureAwait(false);

            var json = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!TryParseTagVersion(root.TryGetProperty("tag_name", out var t) ? t.GetString() : null, out var latest))
                return Error(current, "发布版本号格式无法解析");
            var notes = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            var page = root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String
                ? h.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;

            UpdateAssetInfo? patch = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    var url = a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    if (name is null || url is null || !IsPatchAssetName(name) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string? sha = null;
                    if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
                    {
                        var raw = d.GetString();
                        if (raw is not null && raw.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            sha = raw["sha256:".Length..].Trim().ToLowerInvariant();
                    }
                    long? size = a.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : null;
                    patch = new UpdateAssetInfo(name, url, IsValidSha256(sha) ? sha : null, size);
                    break;
                }
            }
            return new UpdateCheckResult(current, latest, notes, page, patch, latest > current, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return await CheckViaWebRedirectAsync(current, token).ConfigureAwait(false);
        }
    }

    private static async Task<UpdateCheckResult> CheckViaWebRedirectAsync(Version current, CancellationToken token)
    {
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            using var http = new HttpClient(handler) { Timeout = MetaTimeout };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            using var resp = await http.GetAsync(ReleasesPageUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var final = resp.RequestMessage?.RequestUri?.AbsoluteUri ?? "";
            var marker = "/releases/tag/";
            var idx = final.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            var tag = idx >= 0 ? final[(idx + marker.Length)..] : null;
            if (!TryParseTagVersion(tag, out var latest))
                return Error(current, "无法从发布页读取版本号");
            // 降级路径拿不到 digest：只提示，不允许自动安装
            return new UpdateCheckResult(current, latest, null, ReleasesPageUrl, null, latest > current, null);
        }
        catch (Exception ex)
        {
            return Error(current, ex.Message);
        }
    }

    private static UpdateCheckResult Error(Version current, string message) =>
        new(current, new Version(0, 0, 0), null, ReleasesPageUrl, null, false, message);

    private static bool IsPatchAssetName(string name) =>
        name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
        (name.Contains("patch", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("GlobalSubtitle", StringComparison.OrdinalIgnoreCase));

    private static bool IsValidSha256(string? sha) =>
        sha is not null && sha.Length == 64 && sha.All(c => Uri.IsHexDigit(c));

    /// <summary>下载+校验+解压到临时目录，返回解压目录（调用方负责启动替换脚本）。</summary>
    public static async Task<string> DownloadAndPreparePatchAsync(
        UpdateAssetInfo asset, IProgress<(long Read, long? Total)>? progress, CancellationToken token)
    {
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !IsValidSha256(asset.Sha256))
            throw new InvalidDataException("补丁缺少 HTTPS 地址或有效 SHA-256，已拒绝自动下载");

        var tempRoot = Path.Combine(Path.GetTempPath(), "GlobalSubtitleUpdate", Guid.NewGuid().ToString("N"));
        var extracted = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(extracted);
        var zipPath = Path.Combine(tempRoot, asset.Name);
        try
        {
            using (var http = new HttpClient { Timeout = DownloadTimeout })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
                using var resp = await http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? asset.Size;
                await using (var src = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true))
                {
                    var buffer = new byte[64 * 1024];
                    long readTotal = 0;
                    int read;
                    while ((read = await src.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        readTotal += read;
                        progress?.Report((readTotal, total));
                    }
                }
            }

            await using (var hashStream = File.OpenRead(zipPath))
            {
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(hashStream, token).ConfigureAwait(false)).ToLowerInvariant();
                if (!string.Equals(actual, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("补丁 SHA-256 校验失败，已放弃更新");
            }

            ZipFile.ExtractToDirectory(zipPath, extracted, overwriteFiles: true);
            File.Delete(zipPath);

            var valid = Directory.EnumerateFiles(extracted, "GlobalSubtitle.*.exe", SearchOption.AllDirectories)
                .Any(f => new FileInfo(f).Length >= MinValidExeBytes);
            if (!valid)
                throw new InvalidDataException("补丁内容不完整（未找到有效的 GlobalSubtitle 程序文件）");
            return extracted;
        }
        catch
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
            throw;
        }
    }

    /// <summary>启动外部替换脚本：等待当前进程退出 → 覆盖文件 → 启动环境助手 → 清理临时目录。</summary>
    public static string LaunchUpdater(string extractedDir, IEnumerable<int> waitPids, string installDir)
    {
        var script = Path.Combine(Path.GetDirectoryName(extractedDir)!, "apply-update.ps1");
        var waits = string.Join(" ", waitPids.Distinct().Where(p => p > 0).Select(p => p.ToString()));
        var body = new StringBuilder();
        body.AppendLine("$ErrorActionPreference='Stop'");
        body.AppendLine($"foreach ($procId in @({waits})) {{ Wait-Process -Id $procId -Timeout 20 -ErrorAction SilentlyContinue }}");
        body.AppendLine("Start-Sleep -Milliseconds 500");
        body.AppendLine("$src=" + PsQuote(extractedDir));
        body.AppendLine("$dst=" + PsQuote(installDir));
        body.AppendLine("for ($try=0; $try -lt 15; $try++) { try { Get-ChildItem -LiteralPath $src -Recurse -File | ForEach-Object { $rel=$_.FullName.Substring($src.Length).TrimStart('\\','/'); $target=Join-Path $dst $rel; $dir=Split-Path -Parent $target; if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }; Copy-Item -LiteralPath $_.FullName -Destination $target -Force }; break } catch { Start-Sleep -Milliseconds 400 } }");
        body.AppendLine("$setup=Join-Path $dst 'GlobalSubtitle.Setup.exe'");
        body.AppendLine("if (Test-Path -LiteralPath $setup) { Start-Process -FilePath $setup -WorkingDirectory $dst }");
        body.AppendLine("Start-Sleep -Milliseconds 500");
        body.AppendLine("Remove-Item -LiteralPath " + PsQuote(Path.GetDirectoryName(extractedDir)!) + " -Recurse -Force -ErrorAction SilentlyContinue");
        File.WriteAllText(script, body.ToString(), new UTF8Encoding(true));
        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        return script;
    }

    private static string PsQuote(string value) => "'" + value.Replace("'", "''") + "'";

    public static void OpenReleasePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = ReleasesPageUrl, UseShellExecute = true });
        }
        catch { }
    }
}
