using System.Diagnostics;
using System.Reflection;

namespace GlobalSubtitle.Installer;

public sealed record InstallProgress(int Percent, string Message);

/// <summary>
/// 安装向导：把同目录 payload/ 里的主程序+助手+依赖+模型复制到用户选择的目录，
/// 创建桌面/开始菜单快捷方式并启动助手。支持 --dir/--no-launch 静默参数用于自动化验证。
/// </summary>
public sealed class InstallerForm : Form
{
    private readonly Panel _body = new() { Dock = DockStyle.Fill, Padding = new Padding(24) };
    private readonly Button _back = new() { Text = "上一步", Width = 90, Height = 34 };
    private readonly Button _next = new() { Text = "下一步", Width = 110, Height = 34 };
    private readonly Button _cancel = new() { Text = "取消", Width = 90, Height = 34 };
    private readonly TextBox _dirBox = new() { Dock = DockStyle.Top, Height = 34 };
    private readonly CheckBox _desktop = new() { Text = "创建桌面快捷方式", Checked = true, Dock = DockStyle.Top, Height = 30 };
    private readonly CheckBox _startMenu = new() { Text = "创建开始菜单快捷方式", Checked = true, Dock = DockStyle.Top, Height = 30 };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Top, Height = 24 };
    private readonly TextBox _log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly Label _finish = new() { Dock = DockStyle.Top, Height = 80, Font = new Font("Microsoft YaHei", 12, FontStyle.Bold) };

    private int _page;
    private readonly string _payload = Path.Combine(AppContext.BaseDirectory, "payload");
    private readonly IProgress<InstallProgress> _progress;

    public InstallerForm() : this(false) { }

    public InstallerForm(bool silent)
    {
        _progress = silent
            ? new Progress<InstallProgress>(p => Console.Error.WriteLine(p.Message))
            : new Progress<InstallProgress>(p =>
            {
                _bar.Value = Math.Clamp(p.Percent, 0, 100);
                _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {p.Message}{Environment.NewLine}");
                _log.SelectionStart = _log.TextLength;
                _log.ScrollToCaret();
            });
        if (silent)
            return; // 静默模式不建 UI：避免线程池进度回调操作控件导致卡死

        Text = "GlobalSubtitle 安装向导";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(760, 520);
        MinimumSize = new Size(600, 420);
        BackColor = Color.FromArgb(246, 247, 249);

        _dirBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GlobalSubtitle");

        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 52, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 8, 16, 0) };
        footer.Controls.Add(_next); footer.Controls.Add(_cancel); footer.Controls.Add(_back);
        Controls.Add(footer);
        Controls.Add(_body);
        _back.Click += (_, _) => { _page--; ShowPage(); };
        _next.Click += async (_, _) => await NextAsync();
        _cancel.Click += (_, _) => Close();
        ShowPage();
    }

    private void ShowPage()
    {
        _body.Controls.Clear();
        _back.Enabled = _page > 0 && _page < 2;
        _next.Enabled = _page != 2;
        switch (_page)
        {
            case 0:
                _next.Text = "下一步";
                _body.Controls.Add(new Label
                {
                    Dock = DockStyle.Fill,
                    Text = "GlobalSubtitle 安装向导\n\n" +
                           "本向导会把实时字幕程序、环境助手及全部依赖安装到您选择的目录，\n" +
                           "并在完成后自动启动环境助手（自动配置 Ollama 与翻译模型）。\n\n" +
                           "建议保持默认目录，直接点“下一步”。",
                    Font = new Font("Microsoft YaHei", 13),
                    Padding = new Padding(10)
                });
                break;
            case 1:
                _next.Text = "开始安装";
                _body.Controls.Add(_startMenu);
                _body.Controls.Add(_desktop);
                _body.Controls.Add(new Label { Text = "安装目录（可点“浏览”修改）：", Dock = DockStyle.Top, Height = 30 });
                _body.Controls.Add(_dirBox);
                var browse = new Button { Text = "浏览…", Dock = DockStyle.Right, Width = 80, Height = 34 };
                browse.Click += (_, _) =>
                {
                    using var dlg = new FolderBrowserDialog { SelectedPath = _dirBox.Text, Description = "选择安装目录" };
                    if (dlg.ShowDialog() == DialogResult.OK)
                        _dirBox.Text = dlg.SelectedPath;
                };
                _body.Controls.Add(browse);
                break;
            case 2:
                _next.Text = "安装中…";
                _body.Controls.Add(_log);
                _body.Controls.Add(_bar);
                _body.Controls.Add(new Label { Text = "正在安装，请稍候…", Dock = DockStyle.Top, Height = 30, Font = new Font("Microsoft YaHei", 12, FontStyle.Bold) });
                break;
            case 3:
                _next.Enabled = false;
                _body.Controls.Add(_finish);
                break;
        }
    }

    private async Task NextAsync()
    {
        if (_page == 1)
        {
            var target = _dirBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(target) || !Path.IsPathRooted(target))
            {
                MessageBox.Show("请选择有效的安装目录。", "安装向导", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _next.Enabled = false;
            _page = 2;
            ShowPage();
            await InstallAsync(target, _desktop.Checked, _startMenu.Checked, launch: true);
            _page = 3;
            _finish.Text = $"安装完成！\n\n程序已安装到：{target}\n环境助手已启动，它会检查并配置翻译环境，然后自动打开字幕。";
            ShowPage();
            return;
        }
        _page++;
        ShowPage();
    }

    /// <summary>静默安装（自动化验证用）。</summary>
    public async Task<int> RunSilentAsync(string target, bool shortcut, bool launch)
    {
        var trace = Path.Combine(Path.GetTempPath(), "global-subtitle-installer-trace.log");
        void Trace(string s) => File.AppendAllText(trace, $"{DateTime.Now:HH:mm:ss.fff} {s}{Environment.NewLine}");
        try
        {
            Trace("silent start");
            await InstallAsync(target, shortcut, shortcut, launch).ConfigureAwait(false);
            Trace("silent install done");
            return 0;
        }
        catch (Exception ex)
        {
            Trace("silent error: " + ex);
            return 1;
        }
    }

    private async Task InstallAsync(string target, bool desktopShortcut, bool menuShortcut, bool launch)
    {
        if (!Directory.Exists(_payload))
            throw new DirectoryNotFoundException($"安装包缺少 payload 目录：{_payload}");
        Directory.CreateDirectory(target);

        var files = Directory.EnumerateFiles(_payload, "*", SearchOption.AllDirectories).ToList();
        _progress.Report(new InstallProgress(0, $"安装到 {target}，共 {files.Count} 个文件…"));
        await Task.Run(() =>
        {
            for (var i = 0; i < files.Count; i++)
            {
                var relative = Path.GetRelativePath(_payload, files[i]);
                var dest = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(files[i], dest, overwrite: true);
                _progress.Report(new InstallProgress((i + 1) * 100 / Math.Max(1, files.Count), relative));
            }
        }).ConfigureAwait(false);

        var appExe = Path.Combine(target, "GlobalSubtitle.App.exe");
        var setupExe = Path.Combine(target, "GlobalSubtitle.Setup.exe");
        if (!File.Exists(setupExe))
            throw new FileNotFoundException("payload 中缺少 GlobalSubtitle.Setup.exe", setupExe);

        if (desktopShortcut)
            CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "GlobalSubtitle.lnk"), setupExe, target);
        if (menuShortcut)
        {
            var menuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "GlobalSubtitle");
            Directory.CreateDirectory(menuDir);
            CreateShortcut(Path.Combine(menuDir, "GlobalSubtitle.lnk"), setupExe, target);
        }
        _progress.Report(new InstallProgress(100, "文件与快捷方式已就绪"));

        if (launch)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = setupExe, WorkingDirectory = target, UseShellExecute = true });
                _progress.Report(new InstallProgress(100, "已启动环境助手"));
            }
            catch (Exception ex)
            {
                _progress.Report(new InstallProgress(100, "启动助手失败：" + ex.Message));
            }
        }
    }

    private static void CreateShortcut(string lnkPath, string exe, string workingDir)
    {
        try
        {
            dynamic wsh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic sc = wsh.CreateShortcut(lnkPath);
            sc.TargetPath = exe;
            sc.WorkingDirectory = workingDir;
            sc.Description = "GlobalSubtitle 实时字幕";
            sc.Save();
        }
        catch (Exception ex)
        {
            AppLogWarn($"创建快捷方式失败：{ex.Message}");
        }
    }

    private static void AppLogWarn(string message) => Console.Error.WriteLine(message);
}
