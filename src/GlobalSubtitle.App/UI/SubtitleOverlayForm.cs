using System.Runtime.InteropServices;
using GlobalSubtitle.Core.Models;
using GlobalSubtitle.Core.Subtitle;

namespace GlobalSubtitle.App.UI;

using SubtitleDisplayOptions = GlobalSubtitle.Core.Models.GlobalSubtitleOptions.SubtitleDisplayOptions;

/// <summary>
/// Rewritten borderless topmost subtitle overlay (IPTV's SubtitleForm was bound to video
/// anchoring / WinForms handles of the player):
/// - Optimized double buffering + TextRenderer self-paint: no flicker under high-frequency
///   partial overwrites.
/// - WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED: never steals focus.
/// - Click-through (WS_EX_TRANSPARENT) is the default; the tray switches to an edit mode that
///   disables it so the bar can be dragged; drag end restores click-through.
/// - "Force topmost" toggle drives a 2s SetWindowPos(HWND_TOPMOST) timer; every subtitle refresh
///   also re-asserts topmost. Exclusive fullscreen (DirectX) is explicitly out of scope.
/// </summary>
public sealed class SubtitleOverlayForm : Form, ISubtitleSink
{
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private readonly object _textGate = new();
    private readonly Dictionary<long, SubtitleItem> _liveSubtitles = new();
    private readonly Dictionary<long, DateTime> _subtitleShownAt = new();

    private GlobalSubtitleOptions.SubtitleDisplayOptions _style = new();
    private System.Windows.Forms.Timer? _topmostTimer;
    private System.Windows.Forms.Timer? _cleanupTimer;
    private bool _positionLocked = true;
    private bool _dragging;
    private Point _dragStart;
    private long _currentSeq;
    private string? _statusToast;
    private System.Windows.Forms.Timer? _toastTimer;
    private DateTime _lastContentAt = DateTime.Now; // 最后一次有可显示字幕内容的时间（用于"暂无可译内容"提示）

    public SubtitleOverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.Black;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Text = "GlobalSubtitle Overlay";

        _topmostTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        _topmostTimer.Tick += (_, _) => ReassertTopmost();
        _cleanupTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _cleanupTimer.Tick += (_, _) =>
        {
            ExpireSubtitles();
            // 每 0.5 秒重绘一次：字幕清空满 3 秒后能及时显示"暂无可译内容，等待中"
            if (Visible)
                Invalidate();
        };
        _toastTimer = new System.Windows.Forms.Timer { Interval = 3000 };
        _toastTimer.Tick += (_, _) =>
        {
            _statusToast = null;
            _toastTimer.Stop();
            Invalidate();
        };
    }

    /// <summary>字幕条右下角状态提示，默认 3 秒后消失；可指定时长（如语言切换后显示 5 秒）。</summary>
    public void ShowStatusToast(string text, int durationMs = 3000)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowStatusToast(text, durationMs));
            return;
        }
        _statusToast = text;
        _toastTimer?.Stop();
        if (_toastTimer is not null)
            _toastTimer.Interval = Math.Max(500, durationMs);
        _toastTimer?.Start();
        Invalidate();
        ReassertTopmost();
    }

    /// <summary>
    /// 常驻状态提示：不自动消失，直到下一次 ShowStatusToast/ShowStatusHold 替换。
    /// 用于"正在准备切换语言…"等等待期——字幕框长时间空着会让用户以为死机。
    /// </summary>
    public void ShowStatusHold(string text)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowStatusHold(text));
            return;
        }
        _statusToast = text;
        _toastTimer?.Stop();
        Invalidate();
        ReassertTopmost();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED;
            if (_positionLocked)
                cp.ExStyle |= WS_EX_TRANSPARENT; // 锁定=点击穿透
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyLayoutToCurrentScreen();
        _topmostTimer?.Start();
        _cleanupTimer?.Start();
        UpdateLayeredWindowAlpha();
    }

    /// <summary>true=锁定位置（点击穿透）；false=自由拖动（穿透关闭，鼠标直接拖，不再自动回锁）。</summary>
    public void SetPositionLocked(bool locked)
    {
        _positionLocked = locked;
        if (IsHandleCreated)
        {
            RecreateHandle();
        }
        Cursor = locked ? Cursors.Default : Cursors.SizeAll;
        Invalidate();
    }

    public bool PositionLocked => _positionLocked;

    public void SetForceTopmost(bool enabled)
    {
        if (enabled)
            _topmostTimer?.Start();
        else
        {
            _topmostTimer?.Stop();
            TopMost = true; // 基础层仍保持置顶
        }
        ReassertTopmost();
    }

    private void ReassertTopmost()
    {
        // 隐藏时不得置顶：SWP_SHOWWINDOW 会把有意隐藏的窗口强行显示出来
        //（置顶定时器每 2s 触发 → 未启动字幕也会出现黑框）。
        if (!IsHandleCreated || !Visible)
            return;
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    private void UpdateLayeredWindowAlpha()
    {
        var alpha = (byte)Math.Clamp((int)(_style.BackgroundOpacity * 255), 20, 242);
        SetLayeredWindowAttributes(Handle, 0, alpha, 0x02 /*LWA_ALPHA*/);
    }

    // ---------- ISubtitleSink ----------

    public void ShowSubtitle(SubtitleItem item)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowSubtitle(item));
            return;
        }

        lock (_textGate)
        {
            // 同句多次更新：保留非空译文（空译文=原文先行的中间态）
            if (_liveSubtitles.TryGetValue(item.Sequence, out var prev) && string.IsNullOrEmpty(item.Text))
            {
                _liveSubtitles[item.Sequence] = new SubtitleItem(
                    prev.Text, item.IsPartial, item.Sequence, item.GenerationId, item.SourceText);
            }
            else
            {
                _liveSubtitles[item.Sequence] = item;
            }
            _subtitleShownAt[item.Sequence] = DateTime.Now;
            _currentSeq = item.Sequence;
            if (!string.IsNullOrEmpty(item.Text) || !string.IsNullOrEmpty(item.SourceText))
                _lastContentAt = DateTime.Now;
        }

        Invalidate();
        ReassertTopmost(); // 每次字幕刷新顺带置顶，成本极低
    }

    public void Clear()
    {
        if (InvokeRequired)
        {
            BeginInvoke(Clear);
            return;
        }
        lock (_textGate)
        {
            _liveSubtitles.Clear();
            _subtitleShownAt.Clear();
        }
        Invalidate();
    }

    public void SetPaused(bool paused)
    {
        // 句柄必须已在 UI 线程创建（TrayAppContext 构造时预创建），否则后台线程调用时
        // InvokeRequired=false 会跨线程建句柄 → 无消息循环的死窗口，字幕框永远不显示。
        if (InvokeRequired)
        {
            BeginInvoke(() => SetPaused(paused));
            return;
        }
        if (!paused)
            _lastContentAt = DateTime.Now; // 刚开始/重新显示时给 3 秒缓冲，不立刻报"等待中"
        Visible = !paused;
    }

    public void ApplyStyle(SubtitleDisplayOptions options)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ApplyStyle(options));
            return;
        }
        _style = options;
        if (IsHandleCreated)
        {
            ApplyLayoutToCurrentScreen();
            UpdateLayeredWindowAlpha();
            Invalidate();
        }
    }

    private void ExpireSubtitles()
    {
        lock (_textGate)
        {
            if (_liveSubtitles.Count == 0)
                return;
            var expired = _subtitleShownAt
                .Where(kv => (DateTime.Now - kv.Value).TotalMilliseconds > _style.DisplayMs)
                .Select(kv => kv.Key)
                .ToList();
            if (expired.Count == 0)
                return;
            foreach (var seq in expired)
            {
                _liveSubtitles.Remove(seq);
                _subtitleShownAt.Remove(seq);
            }
        }
        Invalidate();
    }

    private void ApplyLayoutToCurrentScreen()
    {
        var screen = Screen.FromHandle(Handle) ?? Screen.PrimaryScreen;
        if (screen is null)
            return;
        var work = screen.WorkingArea;
        int width = Math.Clamp(work.Width * 7 / 10, 320, 1200);
        int height = Math.Clamp(_style.FontSize * 5, 80, 220);
        int x = work.X + (int)((work.Width - width) * Math.Clamp(_style.LeftFraction, 0, 1));
        int y = work.Y + (int)((work.Height - height) * Math.Clamp(_style.TopFraction, 0, 1));
        Bounds = new Rectangle(x, y, width, height);
    }

    // ---------- 自绘（双缓冲，Partial 高频覆盖不闪烁） ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;

        SubtitleItem? latest;
        lock (_textGate)
        {
            latest = _liveSubtitles.OrderBy(kv => kv.Key).LastOrDefault().Value;
        }

        using (var bg = new SolidBrush(Color.FromArgb(
            (int)Math.Clamp(_style.BackgroundOpacity * 200, 30, 220), 12, 12, 14)))
        {
            g.FillRectangle(bg, ClientRectangle);
        }

        // 字幕内容：仅在锁定状态且有内容时绘制。
        // 注意不能用 early-return：后面的状态角标必须无条件绘制，
        // 否则切换语言后字幕清空（latest=null）时右下角提示也一起消失 → 空框像死机。
        if (latest is not null && _positionLocked)
        {
            var textColor = ParseColor(_style.TextColor, Color.White);
            var sourceColor = Color.FromArgb(180, 190, 200); // 原文小字用浅灰蓝
            var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis;

            if (!string.IsNullOrEmpty(latest.SourceText))
            {
                // 双语模式：上行原文小字（约 70% 字号），下行译文主字号；各占一半高度
                int half = ClientRectangle.Height / 2;
                using var sourceFont = new Font(_style.FontFamily, Math.Max(12, (int)(_style.FontSize * 0.7)), FontStyle.Regular, GraphicsUnit.Pixel);
                TextRenderer.DrawText(g, latest.SourceText, sourceFont,
                    new Rectangle(0, 2, ClientRectangle.Width, half - 2), sourceColor,
                    flags | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);

                if (!string.IsNullOrEmpty(latest.Text))
                {
                    using var mainFont = new Font(_style.FontFamily, _style.FontSize, FontStyle.Regular, GraphicsUnit.Pixel);
                    TextRenderer.DrawText(g, latest.Text, mainFont,
                        new Rectangle(0, half, ClientRectangle.Width, half), textColor,
                        flags | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                }
            }
            else if (!string.IsNullOrEmpty(latest.Text))
            {
                using var font = new Font(_style.FontFamily, _style.FontSize, FontStyle.Regular, GraphicsUnit.Pixel);
                TextRenderer.DrawText(g, latest.Text, font, ClientRectangle, textColor,
                    flags | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
        }

        // 左下角等待提示：超过 3 秒没有可译内容时显示，避免空框被误认为死机
        bool hasContent = latest is not null &&
                          (!string.IsNullOrEmpty(latest.Text) || !string.IsNullOrEmpty(latest.SourceText));
        if (!hasContent && (DateTime.Now - _lastContentAt).TotalSeconds > 3)
        {
            using var waitFont = new Font(_style.FontFamily, Math.Max(12, _style.FontSize - 9), FontStyle.Regular, GraphicsUnit.Pixel);
            const string waiting = "暂无可译内容，等待中…";
            TextRenderer.DrawText(g, waiting, waitFont,
                new Rectangle(14, 2, ClientRectangle.Width - 28, ClientRectangle.Height - 4),
                Color.FromArgb(170, 185, 195),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }

        // 状态角标：独立于字幕内容绘制（无字幕时也能显示，如切语言后字幕已清空）
        if (!string.IsNullOrEmpty(_statusToast))
        {
            using var toastFont = new Font(_style.FontFamily, Math.Max(12, _style.FontSize - 8), FontStyle.Bold, GraphicsUnit.Pixel);
            var size = TextRenderer.MeasureText(g, _statusToast, toastFont, ClientRectangle.Size,
                TextFormatFlags.SingleLine);
            var rect = new Rectangle(
                ClientRectangle.Width - size.Width - 14,
                ClientRectangle.Height - size.Height - 6,
                size.Width + 10, size.Height + 4);
            using var toastBg = new SolidBrush(Color.FromArgb(230, 255, 215, 0)); // Gold
            g.FillRectangle(toastBg, rect);
            TextRenderer.DrawText(g, _statusToast, toastFont, rect, Color.Black,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    private static Color ParseColor(string hex, Color fallback)
    {
        try
        {
            return ColorTranslator.FromHtml(hex);
        }
        catch
        {
            return fallback;
        }
    }

    // ---------- 编辑模式拖动 ----------

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (_positionLocked || e.Button != MouseButtons.Left)
            return;
        _dragging = true;
        _dragStart = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging)
            return;
        var screenPoint = PointToScreen(e.Location);
        Location = new Point(screenPoint.X - _dragStart.X, screenPoint.Y - _dragStart.Y);
        _style.LeftFraction = Math.Clamp((double)(Left - Screen.FromControl(this).WorkingArea.X) / Math.Max(1, Screen.FromControl(this).WorkingArea.Width - Width), 0.05, 0.95);
        _style.TopFraction = Math.Clamp((double)(Top - Screen.FromControl(this).WorkingArea.Y) / Math.Max(1, Screen.FromControl(this).WorkingArea.Height - Height), 0.05, 0.95);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _dragging = false; // 自由拖动模式：拖完保持可拖状态，锁定由托盘菜单控制
    }

    protected override void OnMove(EventArgs e)
    {
        base.OnMove(e);
        if (!_dragging)
            ApplyLayoutToCurrentScreen();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _topmostTimer?.Dispose();
        _cleanupTimer?.Dispose();
        base.OnFormClosed(e);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hWnd, uint colorKey, byte alpha, uint flags);
}
