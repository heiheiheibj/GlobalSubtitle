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

    private const int IdMoveSubtitle = 1;
    private const int IdCycleLanguage = 2;
    private const int IdCycleDisplayMode = 3;

    private readonly MessageWindow _window;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private GlobalSubtitleOptions.HotkeysOptions _config;

    private bool _prevLeftCtrlDown;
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
        _pollTimer = new System.Windows.Forms.Timer { Interval = 30 };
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

        short state = GetAsyncKeyState(VK_LCONTROL);
        bool down = (state & 0x8000) != 0;

        // down→up 完整边沿计一次 tap（按住不放不计数，复制粘贴等组合不受影响）
        if (!down && _prevLeftCtrlDown)
        {
            _tapTimes.Add(Environment.TickCount64);
            if (_tapTimes.Count > 3)
                _tapTimes.RemoveAt(0);
        }
        _prevLeftCtrlDown = down;

        if (_tapTimes.Count == 3)
        {
            var window = _config.TripleCtrlWindowMs;
            var span = _tapTimes[2] - _tapTimes[0];
            if (span <= window + 120) // 每次按下约 100ms，给 120ms 补偿
            {
                _tapTimes.Clear();
                ToggleCaptureRequested?.Invoke();
            }
        }

        // 清理过期 tap（窗口外重新计数）
        if (_tapTimes.Count > 0 && _tapTimes.Count < 3)
        {
            var cutoff = Environment.TickCount64 - _config.TripleCtrlWindowMs - 300;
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
