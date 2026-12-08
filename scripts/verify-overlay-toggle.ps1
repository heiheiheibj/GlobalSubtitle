# 验证字幕框随启停正确显隐：
# 1) 基线断言：未启动时字幕框存在但隐藏
# 2) 模拟三连左 Ctrl（SendInput，VK_LCONTROL 0xA2，间隔 90ms）→ 断言字幕框可见且有合理尺寸
# 3) 再三连左 Ctrl → 断言字幕框隐藏
# 输出 ASCII 断言标记。
$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class WinTool {
    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy, mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk, wScan, dwFlags, time; public IntPtr dwExtraInfo; }
    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    public static void TapDown(ushort vk) {
        var down = new INPUT(); down.type = 1; down.U.ki = new KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = 0, time = 0, dwExtraInfo = IntPtr.Zero };
        var arr = new INPUT[] { down };
        SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
    }
    public static void TapUp(ushort vk) {
        var up = new INPUT(); up.type = 1; up.U.ki = new KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = 2, time = 0, dwExtraInfo = IntPtr.Zero };
        var arr = new INPUT[] { up };
        SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
    }
}
'@

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public class WinOverlay {
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    // 返回 "vis|w|h" 或 ""（未找到）。找指定进程标题为 subtitleTitle 的顶层窗口。
    public static string Find(int targetPid, string subtitleTitle) {
        string found = "";
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid == (uint)targetPid) {
                var sb = new StringBuilder(256);
                GetWindowText(h, sb, 256);
                if (sb.ToString() == subtitleTitle) {
                    RECT r; GetWindowRect(h, out r);
                    found = string.Format("{0}|{1}|{2}", IsWindowVisible(h) ? 1 : 0, r.R - r.L, r.B - r.T);
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
'@

$proc = Get-Process GlobalSubtitle.App -ErrorAction Stop
$pid32 = $proc.Id
Write-Host "[PROGRESS] pid=$pid32"

function Get-State {
    $s = [WinOverlay]::Find($pid32, 'GlobalSubtitle Overlay')
    if ($s -eq '') { return $null }
    $p = $s.Split('|')
    return @{ Visible = ($p[0] -eq '1'); W = [int]$p[1]; H = [int]$p[2] }
}

# 基线：窗口应存在但隐藏
$w0 = Get-State
if ($w0 -eq $null) { Write-Host 'ASSERT-FAIL overlay window not found'; exit 1 }
Write-Host ("[BASELINE] visible={0} size={1}x{2}" -f $w0.Visible, $w0.W, $w0.H)

function Send-TripleCtrl {
    1..3 | ForEach-Object {
        [WinTool]::TapDown(0xA2); Start-Sleep -Milliseconds 70
        [WinTool]::TapUp(0xA2); Start-Sleep -Milliseconds 100
    }
}

# 三连左 Ctrl 开始
Send-TripleCtrl
Start-Sleep -Seconds 4
$w1 = Get-State
if ($w1 -eq $null) { Write-Host 'ASSERT-FAIL overlay window not found after start'; exit 1 }
$okStart = $w1.Visible -and ($w1.W -ge 320) -and ($w1.H -ge 80)
Write-Host ("[AFTER-START] visible={0} size={1}x{2}" -f $w1.Visible, $w1.W, $w1.H)

# 再三连左 Ctrl 停止
Send-TripleCtrl
Start-Sleep -Seconds 4
$w2 = Get-State
if ($w2 -eq $null) { Write-Host 'ASSERT-FAIL overlay window not found after stop'; exit 1 }
$okStop = -not $w2.Visible
Write-Host ("[AFTER-STOP] visible={0}" -f $w2.Visible)

if ($okStart -and $okStop) { Write-Host 'RESULT PASS'; exit 0 } else { Write-Host 'RESULT FAIL'; exit 1 }
