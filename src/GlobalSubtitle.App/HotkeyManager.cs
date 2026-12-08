using System.Runtime.InteropServices;
using GlobalSubtitle.Core.Logging;
using GlobalSubtitle.Core.Models;

namespace GlobalSubtitle.App;

/// <summary>
/// Global hotkeys:
/// - Ctrl+Alt+Shift+letter via RegisterHotKey (works system-wide, no focus required).
/// - Triple-tap left Ctrl via GetAsyncKeyState edge polling (no keyboard hook, no crash risk).
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;

    private const int IdMoveSubtitle = 1;
    private const int IdCycleLanguage = 2;
    private const int IdCycleDisplayMode = 3;

    private readonly MessageWindow _window;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private GlobalSubtitleOptions.HotkeysOptions _config;

    private bool _prevAnyCtrlDown;
    private readonly List<long> _tapTimes = new();

    public event Action? ToggleCaptureRequested;
    public event Action? MoveSubtitleRequested;
    public event Action? CycleLanguageRequested;
    public event Action? CycleDisplayModeRequested;

    public HotkeyManager(GlobalSubtitleOptions.HotkeysOptions config)
    {
        _config = Clone(config);
        _window = new MessageWindow();
        _window.HotkeyPressed += OnHotkey;
        _pollTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _pollTimer.Tick += PollTripleCtrl;
        Register();
        _pollTimer.Start();
    }

    /// <summary>配置变化后重建注册。</summary>
    public void UpdateConfig(GlobalSubtitleOptions.HotkeysOptions config)
    {
        Unregister();
        _config = Clone(config);
        Register();
    }

    private void Register()
    {
        var hwnd = _window.Handle;
        if (hwnd == IntPtr.Zero)
            return;

        TryRegister(hwnd, IdMoveSubtitle, _config.MoveSubtitleKey);
        TryRegister(hwnd, IdCycleLanguage, _config.CycleLanguageKey);
        TryRegister(hwnd, IdCycleDisplayMode, _config.CycleDisplayModeKey);
        AppLog.Info($"[Hotkey] 已注册：Ctrl+Alt+Shift+{_config.MoveSubtitleKey}=拖动, " +
                    $"Ctrl+Alt+Shift+{_config.CycleLanguageKey}=切换语言, " +
                    $"Ctrl+Alt+Shift+{_config.CycleDisplayModeKey}=切换显示模式, " +
                    $"三连左Ctrl={(_config.EnableTripleCtrlToggle ? "开" : "关")}");
    }

    private bool TryRegister(IntPtr hwnd, int id, string letter)
    {
        var vk = char.ToUpperInvariant(letter[0]);
        return RegisterHotKey(hwnd, id, MOD_CONTROL | MOD_ALT | MOD_SHIFT, vk);
    }

    private void Unregister()
    {
        var hwnd = _window.Handle;
        if (hwnd == IntPtr.Zero)
            return;
        UnregisterHotKey(hwnd, IdMoveSubtitle);
        UnregisterHotKey(hwnd, IdCycleLanguage);
        UnregisterHotKey(hwnd, IdCycleDisplayMode);
    }

    private void OnHotkey(int id)
    {
        switch (id)
        {
            case IdMoveSubtitle: MoveSubtitleRequested?.Invoke(); break;
            case IdCycleLanguage: CycleLanguageRequested?.Invoke(); break;
            case IdCycleDisplayMode: CycleDisplayModeRequested?.Invoke(); break;
        }
    }

    private void PollTripleCtrl(object? sender, EventArgs e)
    {
        if (!_config.EnableTripleCtrlToggle)
            return;

        // 左右 Ctrl 都算：很多人习惯按右 Ctrl，只认左键会永远不触发。
        // 高位=当前按下，低位=自上次查询以来按过：16ms 轮询下快速点按可能错过整个
        // down 阶段，用低位补一次边沿，避免"明明按了三下却一次都没记上"。
        short ls = GetAsyncKeyState(VK_LCONTROL);
        short rs = GetAsyncKeyState(VK_RCONTROL);
        bool down = (ls & 0x8000) != 0 || (rs & 0x8000) != 0;
        bool pressedSinceLast = (ls & 0x1) != 0 || (rs & 0x1) != 0;

        // 一次完整点击：down→up 边沿，或轮询间隔内发生过的按下（低位）
        bool tapped = (!down && _prevAnyCtrlDown) || (pressedSinceLast && !down);
        if (tapped)
        {
            _tapTimes.Add(Environment.TickCount64);
            if (_tapTimes.Count > 3)
                _tapTimes.RemoveAt(0);
            AppLog.Info($"[Hotkey] 三连Ctrl 计数 {_tapTimes.Count}/3");
        }
        _prevAnyCtrlDown = down;

        if (_tapTimes.Count == 3)
        {
            var window = _config.TripleCtrlWindowMs;
            var span = _tapTimes[2] - _tapTimes[0];
            // 用户按三下的节奏普遍慢于配置值（实测到 906ms），给足宽松上限，
            // 同时设硬上限避免把零散的三次点击误判成三连（正常三连很少超过 1.6s）。
            var limit = Math.Max(window + 600, 1600);
            if (span <= limit)
            {
                _tapTimes.Clear();
                AppLog.Info($"[Hotkey] 三连Ctrl 触发（span={span}ms）→ 启停字幕");
                ToggleCaptureRequested?.Invoke();
            }
            else
            {
                AppLog.Info($"[Hotkey] 三连Ctrl 超时未触发（span={span}ms > {limit}ms）");
                _tapTimes.Clear();
            }
        }

        // 清理过期 tap（窗口外重新计数）
        if (_tapTimes.Count > 0 && _tapTimes.Count < 3)
        {
            var cutoff = Environment.TickCount64 - 2000;
            _tapTimes.RemoveAll(t => t < cutoff);
        }
    }

    public void Dispose()
    {
        _pollTimer.Stop();
        Unregister();
        _window.ReleaseHandle();
    }

    private static GlobalSubtitleOptions.HotkeysOptions Clone(GlobalSubtitleOptions.HotkeysOptions src) =>
        new()
        {
            EnableTripleCtrlToggle = src.EnableTripleCtrlToggle,
            TripleCtrlWindowMs = src.TripleCtrlWindowMs,
            MoveSubtitleKey = src.MoveSubtitleKey,
            CycleLanguageKey = src.CycleLanguageKey,
            CycleDisplayModeKey = src.CycleDisplayModeKey
        };

    /// <summary>Hidden message-only window receiving WM_HOTKEY.</summary>
    private sealed class MessageWindow : NativeWindow
    {
        public event Action<int>? HotkeyPressed;

        public MessageWindow()
        {
            var cp = new CreateParams { Caption = "GlobalSubtitle-Hotkeys", Parent = IntPtr.Zero };
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
                HotkeyPressed?.Invoke(m.WParam.ToInt32());
            base.WndProc(ref m);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
