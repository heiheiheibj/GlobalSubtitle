# 验证 L 切换：按下后 1 秒内右下角出现金色状态角标（toast 真的画出来了），
# 切换期间字幕框保持可见，完成后仍可见。
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class WT {
  [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public InputUnion U; }
  [StructLayout(LayoutKind.Explicit)] public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
  [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy, mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
  [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort wVk, wScan, dwFlags, time; public IntPtr dwExtraInfo; }
  [DllImport("user32.dll", SetLastError=true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
  static void Send(ushort vk, bool up) { var i = new INPUT(); i.type = 1; i.U.ki = new KEYBDINPUT { wVk = vk, dwFlags = (ushort)(up?2:0) }; var a = new INPUT[]{ i }; SendInput(1, a, Marshal.SizeOf(typeof(INPUT))); }
  public static void TripleCtrl() { for (int n = 0; n < 3; n++) { Send(0xA2, false); System.Threading.Thread.Sleep(70); Send(0xA2, true); System.Threading.Thread.Sleep(100); } }
  public static void CtrlAltShiftL() {
    Send(0xA2, false); Send(0x12, false); Send(0x10, false);
    System.Threading.Thread.Sleep(60);
    Send(0x4C, false); System.Threading.Thread.Sleep(60); Send(0x4C, true);
    System.Threading.Thread.Sleep(60);
    Send(0x10, true); Send(0x12, true); Send(0xA2, true);
  }
}
'@
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public class WO {
  public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
  public static string InfoOf(int targetPid, string title) {
    string found = "";
    EnumWindows((h, l) => { uint pid; GetWindowThreadProcessId(h, out pid);
      if (pid == (uint)targetPid) { var sb = new StringBuilder(256); GetWindowText(h, sb, 256);
        if (sb.ToString() == title) {
          RECT r; GetWindowRect(h, out r);
          found = string.Format("{0}|{1}|{2}|{3}", IsWindowVisible(h) ? 1 : 0, r.L, r.T, r.R - r.L);
          found += "|" + (r.B - r.T);
          return false; } }
      return true; }, IntPtr.Zero);
    return found;
  }
}
'@

function Get-OverlayInfo {
    $s = [WO]::InfoOf($pid32, 'GlobalSubtitle Overlay')
    if ($s -eq '') { return $null }
    $p = $s.Split('|')
    return @{ Vis = ($p[0] -eq '1'); L = [int]$p[1]; T = [int]$p[2]; W = [int]$p[3]; H = [int]$p[4] }
}

function Test-GoldToast {
    # 截取字幕框右下角区域，断言存在金色像素（toast 底色 255,215,0 alpha230）
    param($info)
    if (-not $info.Vis) { return $false }
    $w = [Math]::Min($info.W, 400); $h = [Math]::Min($info.H, 80)
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($info.L + $info.W - $w, $info.T + $info.H - $h, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $g.Dispose()
    $gold = 0
    for ($x = 0; $x -lt $w; $x += 2) { for ($y = 0; $y -lt $h; $y += 2) {
        $c = $bmp.GetPixel($x, $y)
        if ($c.R -gt 200 -and $c.G -gt 160 -and $c.B -lt 120) { $gold++ }
    } }
    $bmp.Dispose()
    return ($gold -gt 20)
}

$proc = Get-Process GlobalSubtitle.App -ErrorAction Stop
$pid32 = $proc.Id
Write-Host "[PROGRESS] pid=$pid32"

# 确保字幕运行中（三连Ctrl是开关）
if (-not (Get-OverlayInfo).Vis) { [WT]::TripleCtrl(); Start-Sleep -Seconds 4 }
$i0 = Get-OverlayInfo
if (-not $i0.Vis) { Write-Host 'ASSERT-FAIL not capturing before L'; exit 1 }
Write-Host "[BEFORE-L] visible=True"

[WT]::CtrlAltShiftL()
Start-Sleep -Milliseconds 900
$i1 = Get-OverlayInfo
$toast = Test-GoldToast $i1
Write-Host ("[DURING-SWITCH+0.9s] visible={0} goldToast={1} (toast应为True)" -f $i1.Vis, $toast)
Start-Sleep -Seconds 6
$i2 = Get-OverlayInfo
Write-Host ("[AFTER-SWITCH+6.9s] visible={0}" -f $i2.Vis)

if ($i1.Vis -and $toast -and $i2.Vis) { Write-Host 'RESULT PASS'; exit 0 } else { Write-Host 'RESULT FAIL'; exit 1 }
