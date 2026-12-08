using System.Diagnostics;
using System.Reflection;
using GlobalSubtitle.Core.Update;

namespace GlobalSubtitle.Setup;

public sealed class SetupForm : Form
{
    private readonly Label _status = new() { Dock = DockStyle.Top, Height = 54, Font = new Font("Microsoft YaHei", 12, FontStyle.Bold), Padding = new Padding(14, 12, 14, 4) };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Top, Height = 22, Style = ProgressBarStyle.Continuous };
    private readonly TextBox _log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.White, Font = new Font("Consolas", 10) };
    private readonly Button _retry = new() { Width = 180, Height = 40, Text = "重新开始检测 / 重试", Enabled = false };
    private readonly Button _update = new() { Width = 120, Height = 40, Text = "检查更新..." };
    private readonly IProgress<InstallProgress> _progress;
    private CancellationTokenSource? _cts;
    private volatile bool _running;
    private readonly OllamaInstaller _installer;
    private string? _exe;

    public SetupForm()
    {
        Text = $"GlobalSubtitle 环境助手 v{UpdateService.FormatVersion(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0))}（一键安装 Ollama 与翻译模型）";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(780, 520);
        MinimumSize = new Size(600, 400);
        BackColor = Color.FromArgb(245, 245, 245);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 4, 12, 0)
        };
        footer.Controls.Add(_retry);
        footer.Controls.Add(_update);

        Controls.Add(_log);
        Controls.Add(_bar);
        Controls.Add(_status);
        Controls.Add(footer);
        _retry.Click += (_, _) => _ = RunAsync();
        _update.Click += async (_, _) => await CheckUpdatesAsync();

        _progress = new Progress<InstallProgress>(p =>
        {
            _status.Text = p.Message;
            if (p.Percent < 0)
                _bar.Style = ProgressBarStyle.Marquee;
            else
            {
                _bar.Style = ProgressBarStyle.Continuous;
                _bar.Value = Math.Clamp(p.Percent, 0, 100);
            }
            Log(p.Message);
        });
        _installer = new OllamaInstaller(_progress);
        Shown += async (_, _) => await RunAsync();
        FormClosing += (_, _) => _cts?.Cancel();
    }

    private void Log(string message)
    {
        if (_log.InvokeRequired)
        {
            _log.BeginInvoke(() => Log(message));
            return;
        }
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private async Task RunAsync()
    {
        if (_running)
            return;
        _running = true;
        _retry.Enabled = false;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            Log("========== 开始环境检测 ==========");
            var gpu = GpuDetector.Detect();
            Log($"显卡：{gpu.Description}");
            _status.Text = "正在查找 Ollama（PATH / 常见路径 / 程序目录）…";

            _exe = _installer.FindExisting();
            var serviceAlive = await OllamaInstaller.IsServiceAliveAsync(token).ConfigureAwait(false);
            if (_exe is not null)
                Log($"已找到 Ollama：{_exe}");
            else
                Log("未找到 Ollama（需要下载安装）");
            Log(serviceAlive ? "Ollama 服务已在运行" : "Ollama 服务未运行");

            if (_exe is not null && serviceAlive && await OllamaInstaller.HasModelAsync(token).ConfigureAwait(false))
            {
                await FinishAsync("环境已就绪：Ollama 正在运行，翻译模型已安装。").ConfigureAwait(false);
                return;
            }

            bool proceed;
            if (_exe is null)
            {
                if (_installer.HasBundledPackage)
                {
                    // 开箱即用包自带官方 Ollama zip：自动解压安装；仅 CPU 时仍按约定先提醒
                    proceed = gpu.HasGpu || AskYesNo(
                        "未检测到可用的 CUDA/AMD 显卡，只能用 CPU 运行，翻译速度可能明显变慢。\n\n是否仍要继续安装？", "仅 CPU 模式提醒");
                    Log("检测到安装包自带的 Ollama 便携包，自动安装（无需下载）");
                }
                else
                    proceed = gpu.HasGpu
                    ? AskYesNo($"检测到 {gpu.Description}。\n\n本机没有找到 Ollama。\n是否自动下载便携版并配置好一切（约 1.7GB，全程无需动手）？", "环境助手")
                    : AskYesNo($"未检测到可用的 CUDA/AMD 显卡，只能用 CPU 运行，翻译速度可能明显变慢（每句可能慢数秒）。\n\n是否仍要自动下载 Ollama 并继续？", "仅 CPU 模式提醒");
                if (!proceed)
                {
                    _status.Text = "已取消，未安装任何内容。";
                    Log("用户取消安装");
                    return;
                }
                await _installer.InstallAsync(token).ConfigureAwait(false);
                _exe = _installer.FindExisting()
                    ?? throw new InvalidOperationException("安装后仍未找到 ollama.exe");
            }
            else
            {
                if (!serviceAlive)
                    await _installer.StartServiceAsync(_exe, token).ConfigureAwait(false);
                if (!await OllamaInstaller.HasModelAsync(token).ConfigureAwait(false))
                {
                    proceed = AskYesNo($"Ollama 已存在，但翻译模型 {OllamaInstaller.DefaultModel} 未安装。\n是否自动下载模型？", "环境助手");
                    if (proceed)
                        await _installer.PullModelAsync(_exe, token).ConfigureAwait(false);
                }
            }

            if (!await OllamaInstaller.HasModelAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException("模型仍未就绪，请检查网络后重试");
            await FinishAsync("全部完成！Ollama 服务已启动，翻译模型已安装，可以直接使用字幕程序。").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _status.Text = "已取消";
            Log("操作已取消");
        }
        catch (Exception ex)
        {
            _status.Text = "出错了：" + ex.Message;
            Log("错误：" + ex);
            MessageBox.Show($"安装未完成：{ex.Message}\n\n详细日志见窗口。可点击底部按钮重试。", "环境助手", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _running = false;
            _retry.Enabled = true;
        }
    }

    private async Task FinishAsync(string message)
    {
        _status.Text = message;
        Log(message);
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Value = 100;
        // 单文件发布时 AppContext.BaseDirectory 未必等于 EXE 所在目录，两个都试
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(exeDir, "GlobalSubtitle.App.exe"),
            Path.Combine(AppContext.BaseDirectory, "GlobalSubtitle.App.exe")
        };
        var appExe = candidates.FirstOrDefault(File.Exists);
        if (appExe is not null)
        {
            try
            {
                System.Diagnostics.Process.Start(new ProcessStartInfo
                {
                    FileName = appExe,
                    WorkingDirectory = Path.GetDirectoryName(appExe)!,
                    UseShellExecute = true
                });
                Log("已自动启动字幕程序：" + appExe);
            }
            catch (Exception ex)
            {
                Log("自动启动字幕程序失败：" + ex.Message);
            }
        }
        else
        {
            Log("未在同目录找到 GlobalSubtitle.App.exe，请把两个 EXE 放在同一文件夹");
        }

        // 交给主程序：短暂显示完成状态后助手自动退出
        BeginInvoke(() =>
        {
            var timer = new System.Windows.Forms.Timer { Interval = 900 };
            timer.Tick += (_, _) => { timer.Stop(); timer.Dispose(); Close(); };
            timer.Start();
        });
        await Task.CompletedTask;
    }

    private async Task CheckUpdatesAsync()
    {
        _status.Text = "正在检查更新…";
        try
        {
            var result = await UpdateService.CheckAsync().ConfigureAwait(false);
            if (result.Error is not null)
                _status.Text = "检查更新失败：" + result.Error;
            else if (!result.HasUpdate)
                _status.Text = $"当前已是最新版本 v{UpdateService.FormatVersion(result.CurrentVersion)}";
            else if (UpdateDialog.IsVersionSkipped(result.LatestVersion))
                _status.Text = $"已跳过版本 v{UpdateService.FormatVersion(result.LatestVersion)}";
            else
                BeginInvoke(() => UpdateDialog.Show(this, result));
        }
        catch (Exception ex)
        {
            _status.Text = "检查更新失败：" + ex.Message;
        }
    }

    private static bool AskYesNo(string text, string caption) =>
        MessageBox.Show(text, caption, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
}
