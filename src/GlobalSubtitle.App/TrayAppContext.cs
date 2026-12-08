using System.Diagnostics;
using System.Reflection;
using GlobalSubtitle.App.UI;
using GlobalSubtitle.Core.Configuration;
using GlobalSubtitle.Core.Logging;
using GlobalSubtitle.Core.Models;
using GlobalSubtitle.Core.Translation;
using GlobalSubtitle.Core.Update;

namespace GlobalSubtitle.App;

/// <summary>
/// Tray context: owns the overlay, coordinator, and the tray menu
/// (start/stop, language switch, show/hide, force-topmost, edit-mode, settings, exit).
/// </summary>
public sealed class TrayAppContext : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly SubtitleOverlayForm _overlay;
    private readonly AppCoordinator _coordinator;
    private readonly HotkeyManager _hotkeys;
    /// <summary>语言/模式等"停止→重启会话"类切换的防重入闸：快速连按热键时忽略后续触发。</summary>
    private volatile bool _sessionSwitching;
    private GlobalSubtitleOptions _options;
    private SettingsForm? _settingsForm;

    public TrayAppContext()
    {
        _options = OptionsStore.Load();
        _overlay = new SubtitleOverlayForm();
        // 在 UI 线程强制预创建窗口句柄（保持隐藏）。否则首次 SetPaused(false) 在后台线程
        // 执行时会在无消息循环的线程池线程上跨线程建句柄 → 死窗口：字幕框/toast 永远不显示。
        _ = _overlay.Handle;
        _coordinator = new AppCoordinator(
            () => _options,
            status => SetTrayStatus(status));
        _coordinator.SubtitleSink = _overlay;
        _coordinator.ErrorReported += message =>
        {
            AppLog.Warn($"[App] {message}");
            try
            {
                _notifyIcon.ShowBalloonTip(4000, "GlobalSubtitle", message, ToolTipIcon.Warning);
            }
            catch { }
        };

        _notifyIcon = new NotifyIcon
        {
            Icon = TryLoadIcon(),
            Text = "GlobalSubtitle",
            Visible = true,
            ContextMenuStrip = BuildMenu()
        };
        _notifyIcon.DoubleClick += (_, _) => ToggleCapture();
        _overlay.SetPositionLocked(_options.Subtitle.PositionLocked);

        _hotkeys = new HotkeyManager(_options.Hotkeys);
        _hotkeys.ToggleCaptureRequested += ToggleCapture;
        _hotkeys.MoveSubtitleRequested += OnHotkeyMoveSubtitle;
        _hotkeys.CycleLanguageRequested += OnHotkeyCycleLanguage;
        _hotkeys.CycleDisplayModeRequested += OnHotkeyCycleDisplayMode;

        // 启动后自动进入字幕状态：UI 消息循环起来后触发一次（WinForms Timer 在 Application.Run 后才 Tick）
        var autoStart = new System.Windows.Forms.Timer { Interval = 150 };
        autoStart.Tick += (_, _) =>
        {
            autoStart.Stop();
            autoStart.Dispose();
            _ = AutoStartAsync();
        };
        autoStart.Start();

        // 启动 8 秒后静默检查一次更新（GitHub 不可达时只写日志，不打扰用户）
        var autoUpdate = new System.Windows.Forms.Timer { Interval = 8000 };
        autoUpdate.Tick += (_, _) =>
        {
            autoUpdate.Stop();
            autoUpdate.Dispose();
            _ = CheckForUpdatesAsync(manual: false);
        };
        autoUpdate.Start();
        AppLog.Info($"[Ver] 托盘菜单版本 v{DisplayVersion()}");
    }

    /// <summary>
    /// 程序启动即自动开始字幕：先显示字幕框+"正在准备字幕中…"（3 秒金色角标），
    /// 再在后台完成环境检查、模型预热和采集启动。失败时 StartCaptureAsync 会兜底隐藏字幕框。
    /// </summary>
    private async Task AutoStartAsync()
    {
        try
        {
            if (_coordinator.IsCapturing)
                return;
            _uiContextPost(() =>
            {
                _overlay.SetPaused(false);
                _overlay.ShowStatusToast("正在准备字幕中…");
            });
            SetTrayStatus("正在准备字幕中…");

            if (!await EnsureTranslationReadyAsync().ConfigureAwait(false))
                return; // 环境未就绪：助手接管，主程序退出
            await _coordinator.StartCaptureAsync().ConfigureAwait(false);
            _uiContextPost(() =>
            {
                RebuildMenuItems(_notifyIcon.ContextMenuStrip);
                _overlay.ShowStatusToast("字幕已开始（语言：" +
                    GlobalSubtitleOptions.GetLanguageDisplayName(_options.Speech.Language) + "）");
            });
        }
        catch (Exception ex)
        {
            AppLog.Error("[Tray] 自动启动字幕失败", ex);
            _uiContextPost(() =>
            {
                _overlay.SetPaused(true);
                _notifyIcon.ShowBalloonTip(4000, "GlobalSubtitle", $"自动启动失败：{ex.Message}", ToolTipIcon.Warning);
            });
        }
    }

    private Icon TryLoadIcon()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "tray-icon.ico");
            if (File.Exists(path))
                return new Icon(path, 32, 32);
            // 兜底：直接从 EXE 的 PE 图标资源提取（ApplicationIcon 已设为 logo）
            var embedded = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (embedded is not null)
                return embedded;
            return SystemIcons.Application;
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        RebuildMenuItems(menu);
        return menu;
    }

    private void RebuildMenuItems(ContextMenuStrip menu)
    {
        menu.Items.Clear();

        var startStop = new ToolStripMenuItem(_coordinator.IsCapturing ? "⏹ 停止字幕" : "▶ 开始字幕")
        {
            Font = new Font(SystemFonts.MenuFont ?? SystemFonts.DefaultFont, FontStyle.Bold)
        };
        startStop.Click += (_, _) => ToggleCapture();
        menu.Items.Add(startStop);

        var langMenu = new ToolStripMenuItem("识别语言（强制）");
        foreach (var (code, display) in new[]
                 {
                     ("zh", "中文（直接显示）"), ("en", "英文"), ("ja", "日语"),
                     ("ko", "韩语"), ("yue", "粤语（尝试识别）")
                 })
        {
            var item = new ToolStripMenuItem((GlobalSubtitleOptions.NormalizeLanguage(_options.Speech.Language) == code ? "● " : "    ") + display);
            item.Click += (_, _) => CycleToLanguage(code);
            langMenu.DropDownItems.Add(item);
        }
        menu.Items.Add(langMenu);

        var showHide = new ToolStripMenuItem(_overlay.Visible ? "隐藏字幕条" : "显示字幕条");
        showHide.Click += (_, _) => { _overlay.Visible = !_overlay.Visible; RebuildMenuItems(_notifyIcon.ContextMenuStrip); };
        menu.Items.Add(showHide);

        var topmost = new ToolStripMenuItem(_options.Subtitle.ForceTopmost ? "✓ 强制置顶" : "强制置顶");
        topmost.Click += (_, _) =>
        {
            _options.Subtitle.ForceTopmost = !_options.Subtitle.ForceTopmost;
            _overlay.SetForceTopmost(_options.Subtitle.ForceTopmost);
            OptionsStore.Save(_options);
            RebuildMenuItems(_notifyIcon.ContextMenuStrip);
        };
        menu.Items.Add(topmost);

        var positionLock = new ToolStripMenuItem(_options.Subtitle.PositionLocked
            ? "🔒 位置锁定（点击穿透）— 取消后可直接拖动字幕条"
            : "🔓 自由拖动中 — 点击锁定恢复穿透");
        positionLock.Click += (_, _) =>
        {
            _options.Subtitle.PositionLocked = !_options.Subtitle.PositionLocked;
            _overlay.SetPositionLocked(_options.Subtitle.PositionLocked);
            OptionsStore.Save(_options);
            RebuildMenuItems(_notifyIcon.ContextMenuStrip);
        };
        menu.Items.Add(positionLock);

        var displayMode = new ToolStripMenuItem("显示模式");
        foreach (var (mode, label) in new[]
                 {
                     ("translation-only", "只显示译文（中文）"),
                     ("bilingual", "双语显示（原文+中文两行）"),
                     ("source-only", "只显示原文")
                 })
        {
            var item = new ToolStripMenuItem((_options.Subtitle.DisplayMode == mode ? "● " : "    ") + label);
            item.Click += (_, _) =>
            {
                _options.Subtitle.DisplayMode = mode;
                OptionsStore.Save(_options);
                RebuildMenuItems(_notifyIcon.ContextMenuStrip);
            };
            displayMode.DropDownItems.Add(item);
        }
        menu.Items.Add(displayMode);

        var opacityItem = new ToolStripMenuItem($"背景不透明度（当前 {_options.Subtitle.BackgroundOpacity:0.00}）...");
        opacityItem.Click += (_, _) => ShowOpacityDialog();
        menu.Items.Add(opacityItem);

        var hotkeysInfo = new ToolStripMenuItem(
            $"热键：三连Ctrl=启停 ｜ Ctrl+Alt+Shift+{_options.Hotkeys.MoveSubtitleKey}=拖动 " +
            $"｜ Ctrl+Alt+Shift+{_options.Hotkeys.CycleLanguageKey}=语言 ｜ Ctrl+Alt+Shift+{_options.Hotkeys.CycleDisplayModeKey}=模式")
        {
            Enabled = false
        };
        menu.Items.Add(hotkeysInfo);

        menu.Items.Add(new ToolStripSeparator());

        var settings = new ToolStripMenuItem("设置...");
        settings.Click += (_, _) => ShowSettings();
        menu.Items.Add(settings);

        var version = new ToolStripMenuItem($"版本 v{DisplayVersion()}")
        {
            Enabled = false
        };
        menu.Items.Add(version);

        var update = new ToolStripMenuItem("检查更新...");
        update.Click += async (_, _) => await CheckForUpdatesAsync(manual: true);
        menu.Items.Add(update);

        var exit = new ToolStripMenuItem("退出");
        exit.Click += (_, _) => ExitApplication();
        menu.Items.Add(exit);
    }

    private static string DisplayVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        return UpdateService.FormatVersion(v);
    }

    /// <summary>检查 GitHub Releases：手动检查给提示，自动检查静默记录日志；跳过版本不重复打扰。</summary>
    private async Task CheckForUpdatesAsync(bool manual)
    {
        try
        {
            if (manual)
                NotifyUser("正在检查更新…");
            var result = await UpdateService.CheckAsync().ConfigureAwait(false);
            if (result.Error is not null)
            {
                if (manual)
                    NotifyUser("检查更新失败：" + result.Error);
                AppLog.Warn("[Update] " + result.Error);
                return;
            }
            if (!result.HasUpdate)
            {
                if (manual)
                    NotifyUser($"当前已是最新版本 v{UpdateService.FormatVersion(result.CurrentVersion)}");
                return;
            }
            if (UpdateDialog.IsVersionSkipped(result.LatestVersion))
                return;
            AppLog.Info($"[Update] 发现新版本 v{UpdateService.FormatVersion(result.LatestVersion)}");
            _uiContextPost(() => UpdateDialog.Show(null, result));
        }
        catch (Exception ex)
        {
            AppLog.Warn("[Update] 检查失败：" + ex.Message);
            if (manual)
                NotifyUser("检查更新失败：" + ex.Message);
        }
    }

    /// <summary>统一反馈通道：字幕运行时显示在字幕条角标；停止时字幕条是隐藏的，改用托盘气泡。</summary>
    private void NotifyUser(string message)
    {
        if (_coordinator.IsCapturing)
            _uiContextPost(() => _overlay.ShowStatusToast(message));
        else
            _uiContextPost(() => _notifyIcon.ShowBalloonTip(3000, "GlobalSubtitle", message, ToolTipIcon.Info));
    }

    private volatile bool _toggling;

    private async void ToggleCapture()
    {
        // 防重入：上一次启停还在进行时忽略（async void 处理器在 await 处可交叉执行）
        if (_toggling)
            return;
        // 会话切换（语言/模型重载）期间禁止启停，避免状态机撕裂
        if (_sessionSwitching)
        {
            NotifyUser("正在切换语言中，请稍候几秒…");
            return;
        }
        _toggling = true;
        try
        {
            if (_coordinator.IsCapturing)
            {
                await _coordinator.StopCaptureAsync().ConfigureAwait(false);
                _uiContextPost(() => _notifyIcon.ShowBalloonTip(3000, "GlobalSubtitle", "字幕已停止", ToolTipIcon.Info));
            }
            else
            {
                if (!await EnsureTranslationReadyAsync().ConfigureAwait(false))
                    return; // 环境未就绪：已交给环境助手处理（助手修好后会拉起主程序）
                await _coordinator.StartCaptureAsync().ConfigureAwait(false);
                _uiContextPost(() => _overlay.ShowStatusToast("字幕已开始（语言：" +
                    GlobalSubtitleOptions.GetLanguageDisplayName(_options.Speech.Language) + "）"));
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("[Tray] 启停失败", ex);
            _uiContextPost(() => _notifyIcon.ShowBalloonTip(3000, "GlobalSubtitle", $"启停失败：{ex.Message}", ToolTipIcon.Warning));
        }
        finally
        {
            _toggling = false;
        }
        _uiContextPost(() => RebuildMenuItems(_notifyIcon.ContextMenuStrip));
    }

    /// <summary>
    /// 轻量兜底检查：环境安装/启动已完全交给 GlobalSubtitle.Setup.exe（环境助手）。
    /// 这里只做一次快速判定；没就绪就自动拉起环境助手并退出主程序，
    /// 助手修好后会再拉起主程序（直接双击主程序的老用户也不会卡住）。
    /// 返回 false 表示本次启动已放弃、由助手接管。
    /// </summary>
    private async Task<bool> EnsureTranslationReadyAsync()
    {
        OllamaCheckResult check;
        try
        {
            check = await OllamaLauncher.CheckAsync(
                _options.Translation.Endpoint, _options.Translation.Model).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Tray] Ollama 检查失败：{ex.Message}");
            return true; // 检查异常不阻塞启动（网络抖动等），翻译失败会有明确提示
        }
        if (check.Status == OllamaCheckStatus.Ready)
        {
            AppLog.Info($"[Tray] {check.Detail}");
            return true;
        }

        AppLog.Warn($"[Tray] 翻译环境未就绪：{check.Detail}");
        var setupExe = Path.Combine(AppContext.BaseDirectory, "GlobalSubtitle.Setup.exe");
        if (File.Exists(setupExe))
        {
            _uiContextPost(() => _notifyIcon.ShowBalloonTip(4000, "GlobalSubtitle",
                $"环境未就绪（{check.Detail}），正在打开环境助手自动修复…", ToolTipIcon.Info));
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = setupExe,
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = true
                });
                AppLog.Info("[Tray] 已拉起环境助手，主程序退出等待助手接管");
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[Tray] 拉起环境助手失败：{ex.Message}");
            }
            // 退出主程序：避免与环境助手修好后拉起的新实例并存
            _uiContextPost(() =>
            {
                _notifyIcon.Visible = false;
                Application.Exit();
            });
            return false;
        }

        // 没带助手 EXE（例如仅从源码调试）：提示后仍以原文模式启动字幕
        _uiContextPost(() => _notifyIcon.ShowBalloonTip(4000, "GlobalSubtitle",
            $"环境未就绪：{check.Detail}。请把 GlobalSubtitle.Setup.exe 放在本程序同目录后运行。", ToolTipIcon.Warning));
        return true;
    }

    private async Task SwitchLanguageAsync(string code)
    {
        // 按下瞬间常驻提示（不自动消失）：重载期间字幕框不会空着，避免用户以为死机
        _uiContextPost(() => _overlay.ShowStatusHold($"正在准备切换语言为{GlobalSubtitleOptions.GetLanguageDisplayName(code)}…"));
        _options.Speech.Language = code;
        OptionsStore.Save(_options);
        SetTrayStatus($"正在切换语言为 {GlobalSubtitleOptions.GetLanguageDisplayName(code)}…");
        await _coordinator.NotifyConfigurationChangedAsync(speechConfigChanged: true).ConfigureAwait(false);
        _uiContextPost(() =>
        {
            RebuildMenuItems(_notifyIcon.ContextMenuStrip);
            // 重载后到字幕真正出现仍有几秒空窗，语言角标保留 5 秒
            _overlay.ShowStatusToast($"语言：{GlobalSubtitleOptions.GetLanguageDisplayName(code)}", 5000);
        });
    }

    // ---------- 热键处理（除启停外，仅在字幕显示时生效） ----------

    private void OnHotkeyMoveSubtitle()
    {
        if (!_coordinator.IsCapturing)
        {
            NotifyUser("字幕未运行：请先开始字幕（三连左 Ctrl）");
            return;
        }
        _options.Subtitle.PositionLocked = !_options.Subtitle.PositionLocked;
        _overlay.SetPositionLocked(_options.Subtitle.PositionLocked);
        OptionsStore.Save(_options);
        _uiContextPost(() =>
        {
            RebuildMenuItems(_notifyIcon.ContextMenuStrip);
            // 解锁：提示可拖动；锁定：提示已锁定并说明字幕即将恢复（各停 3 秒）
            _overlay.ShowStatusToast(_options.Subtitle.PositionLocked
                ? "🔒 已锁定，正在准备显示字幕…"
                : $"🔓 可以拖动了：拖动字幕条位置，再按 Ctrl+Alt+Shift+{_options.Hotkeys.MoveSubtitleKey} 锁定");
        });
    }

    private void OnHotkeyCycleLanguage()
    {
        if (!_coordinator.IsCapturing)
        {
            NotifyUser("字幕未运行：请先开始字幕（三连左 Ctrl）");
            return;
        }
        if (_sessionSwitching)
        {
            NotifyUser("正在切换中，请稍候几秒…");
            return;
        }
        var order = new[] { "zh", "en", "ja", "ko", "yue" };
        var current = GlobalSubtitleOptions.NormalizeLanguage(_options.Speech.Language);
        var idx = Array.IndexOf(order, current);
        CycleToLanguage(order[(idx + 1) % order.Length]);
    }

    /// <summary>语言切换统一入口（热键与菜单共用），走会话切换闸。</summary>
    private void CycleToLanguage(string code)
    {
        if (_sessionSwitching)
        {
            NotifyUser("正在切换中，请稍候几秒…");
            return;
        }
        _sessionSwitching = true;
        _ = RunSessionSwitchAsync(() => SwitchLanguageAsync(code));
    }

    private void OnHotkeyCycleDisplayMode()
    {
        if (!_coordinator.IsCapturing)
        {
            NotifyUser("字幕未运行：请先开始字幕（三连左 Ctrl）");
            return;
        }
        if (_sessionSwitching)
        {
            NotifyUser("正在切换中，请稍候几秒…");
            return;
        }
        _sessionSwitching = true;
        _ = RunSessionSwitchAsync(() =>
        {
            var order = new[] { ("translation-only", "只译文"), ("bilingual", "双语"), ("source-only", "只原文") };
            var idx = Array.FindIndex(order, o => o.Item1 == _options.Subtitle.DisplayMode);
            var next = order[(idx + 1) % order.Length];
            _options.Subtitle.DisplayMode = next.Item1;
            OptionsStore.Save(_options);
            _uiContextPost(() =>
            {
                RebuildMenuItems(_notifyIcon.ContextMenuStrip);
                _overlay.ShowStatusToast($"显示模式：{next.Item2}");
            });
            return Task.CompletedTask;
        });
    }

    /// <summary>串行执行会话切换，完成前忽略后续热键；异常只记录不上抛。</summary>
    private async Task RunSessionSwitchAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Error("[Tray] 会话切换失败", ex);
        }
        finally
        {
            _sessionSwitching = false;
        }
    }

    // ---------- 不透明度小弹窗（实时应用） ----------

    private void ShowOpacityDialog()
    {
        var dialog = new Form
        {
            Text = "字幕背景不透明度",
            FormBorderStyle = FormBorderStyle.FixedToolWindow,
            StartPosition = FormStartPosition.CenterScreen,
            Size = new Size(380, 120),
            ShowInTaskbar = false,
            TopMost = false
        };

        var slider = new TrackBar
        {
            Minimum = 20,
            Maximum = 95,
            TickFrequency = 5,
            Value = (int)(_options.Subtitle.BackgroundOpacity * 100),
            Dock = DockStyle.Fill
        };
        var label = new Label
        {
            Text = _options.Subtitle.BackgroundOpacity.ToString("0.00"),
            Dock = DockStyle.Top,
            TextAlign = ContentAlignment.MiddleCenter
        };
        var applyButton = new Button { Text = "保存", Dock = DockStyle.Bottom };

        slider.ValueChanged += (_, _) =>
        {
            label.Text = (slider.Value / 100d).ToString("0.00");
            _options.Subtitle.BackgroundOpacity = slider.Value / 100d;
            _overlay.ApplyStyle(_options.Subtitle); // 实时预览
        };
        applyButton.Click += (_, _) =>
        {
            OptionsStore.Save(_options);
            dialog.Close();
        };

        dialog.Controls.Add(slider);
        dialog.Controls.Add(label);
        dialog.Controls.Add(applyButton);
        dialog.Show();
    }

    private void ShowSettings()
    {
        if (_settingsForm is not null && !_settingsForm.IsDisposed)
        {
            _settingsForm.Activate();
            return;
        }
        _settingsForm = new SettingsForm(_options);
        _settingsForm.Saved += async () =>
        {
            OptionsStore.Save(_options);
            _overlay.ApplyStyle(_options.Subtitle);
            _overlay.SetForceTopmost(_options.Subtitle.ForceTopmost);
            _overlay.SetPositionLocked(_options.Subtitle.PositionLocked);
            _hotkeys.UpdateConfig(_options.Hotkeys);
            RebuildMenuItems(_notifyIcon.ContextMenuStrip);
            await _coordinator.NotifyConfigurationChangedAsync(speechConfigChanged: false).ConfigureAwait(false);
        };
        _settingsForm.Show();
    }

    private void ExitApplication()
    {
        try
        {
            _coordinator.StopCaptureAsync().GetAwaiter().GetResult();
        }
        catch { }
        _notifyIcon.Visible = false;
        Application.Exit();
    }

    private void SetTrayStatus(string status) =>
        _uiContextPost(() => _notifyIcon.Text = $"GlobalSubtitle - {status}".Truncate(63));

    private void _uiContextPost(Action action) =>
        (SynchronizationContext.Current ?? new SynchronizationContext()).Post(_ => action(), null);

    public void Dispose()
    {
        _hotkeys.Dispose();
        _coordinator.Dispose();
        _notifyIcon.Dispose();
        _overlay.Dispose();
        _settingsForm?.Dispose();
    }
}

internal static class StringExtensions
{
    public static string Truncate(this string value, int max) =>
        value.Length <= max ? value : value[..(max - 3)] + "...";
}
