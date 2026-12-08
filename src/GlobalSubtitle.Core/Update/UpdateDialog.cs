using System.Diagnostics;
using System.Text;

namespace GlobalSubtitle.Core.Update;

/// <summary>更新弹窗（App 与 Setup 共用源码）。显示版本说明、下载进度，成功后启动外部替换脚本并退出自身。</summary>
public sealed class UpdateDialog : Form
{
    private readonly UpdateCheckResult _result;
    private readonly Label _info = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4, 8, 4, 12), Font = new Font("Microsoft YaHei", 10) };
    private readonly TextBox _notes = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Bottom, Height = 22 };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 26, Padding = new Padding(4, 4, 4, 0) };
    private readonly Button _install = new() { Text = "立即更新并重启", Width = 130, Height = 34 };
    private readonly Button _web = new() { Text = "打开发布页", Width = 110, Height = 34 };
    private readonly Button _skip = new() { Text = "跳过此版本", Width = 110, Height = 34 };
    private readonly Button _later = new() { Text = "稍后提醒", Width = 100, Height = 34 };

    private UpdateDialog(UpdateCheckResult result)
    {
        _result = result;
        Text = $"发现新版本 v{UpdateService.FormatVersion(result.LatestVersion)}（当前 v{UpdateService.FormatVersion(result.CurrentVersion)}）";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(580, 420);
        BackColor = Color.FromArgb(246, 247, 249);

        var sizeText = result.PatchAsset?.Size is { } s ? $"，补丁 {s / 1024 / 1024} MB" : "";
        _info.Text = $"新版本：v{UpdateService.FormatVersion(result.LatestVersion)}{sizeText}\n\n" +
                     (result.PatchAsset is null
                         ? "该发布没有可自动安装的校验补丁，请打开发布页手动下载。"
                         : "点击“立即更新并重启”将自动下载、校验并替换主程序和环境助手。");

        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 6, 12, 0) };
        footer.Controls.Add(_install);
        footer.Controls.Add(_web);
        footer.Controls.Add(_skip);
        footer.Controls.Add(_later);
        Controls.Add(footer);
        Controls.Add(_status);
        Controls.Add(_bar);
        Controls.Add(_notes);
        Controls.Add(_info);
        _notes.Text = string.IsNullOrWhiteSpace(result.ReleaseNotes) ? "（无更新说明）" : result.ReleaseNotes;

        _install.Enabled = result.PatchAsset is not null && CanWriteInstallDirectory();
        _install.Click += async (_, _) => await InstallAsync();
        _web.Click += (_, _) => UpdateService.OpenReleasePage();
        _skip.Click += (_, _) => { SkipVersion(result.LatestVersion); Close(); };
        _later.Click += (_, _) => Close();
    }

    public static void Show(IWin32Window? owner, UpdateCheckResult result)
    {
        using var dialog = new UpdateDialog(result);
        dialog.ShowDialog(owner);
    }

    private static bool CanWriteInstallDirectory()
    {
        try
        {
            var probe = Path.Combine(AppContext.BaseDirectory, ".write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task InstallAsync()
    {
        if (_result.PatchAsset is null)
            return;
        _install.Enabled = false;
        _web.Enabled = false;
        _skip.Enabled = false;
        _later.Enabled = false;
        _bar.Style = ProgressBarStyle.Continuous;
        var progress = new Progress<(long Read, long? Total)>(p =>
        {
            _status.Text = p.Total is { } total
                ? $"下载中：{p.Read / 1024 / 1024} / {total / 1024 / 1024} MB"
                : $"下载中：{p.Read / 1024 / 1024} MB";
            if (p.Total is { } t && t > 0)
                _bar.Value = (int)Math.Clamp(p.Read * 100 / t, 0, 100);
        });
        try
        {
            _status.Text = "正在下载并校验补丁…";
            var extracted = await UpdateService.DownloadAndPreparePatchAsync(_result.PatchAsset, progress, CancellationToken.None).ConfigureAwait(false);
            _status.Text = "校验通过，正在准备替换…";
            var pids = new List<int> { Environment.ProcessId };
            foreach (var name in new[] { "GlobalSubtitle.App", "GlobalSubtitle.Setup" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                    pids.Add(p.Id);
            }
            UpdateService.LaunchUpdater(extracted, pids, AppContext.BaseDirectory);
            _status.Text = "更新脚本已启动，程序即将退出…";
            await Task.Delay(500).ConfigureAwait(false);
            BeginInvoke(() => { Close(); Application.Exit(); });
        }
        catch (Exception ex)
        {
            BeginInvoke(() =>
            {
                _status.Text = "更新失败：" + ex.Message;
                _install.Enabled = true;
                _web.Enabled = true;
                _skip.Enabled = true;
                _later.Enabled = true;
            });
        }
    }

    private static string SkipFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlobalSubtitle", "v1", "skipped-update.txt");

    public static bool IsVersionSkipped(Version version)
    {
        try
        {
            return File.Exists(SkipFile) && string.Equals(File.ReadAllText(SkipFile).Trim(), UpdateService.FormatVersion(version), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void SkipVersion(Version version)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SkipFile)!);
            File.WriteAllText(SkipFile, UpdateService.FormatVersion(version), Encoding.UTF8);
        }
        catch { }
    }
}
