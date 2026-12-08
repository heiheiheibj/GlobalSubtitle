# 验证主程序启动即自动进入字幕状态：
# 1) 启动后 1 秒内字幕框可见且右下角有金色"正在准备字幕中…"提示
# 2) 5 秒后仍在运行、采集已启动（日志）
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public class WAuto {
  public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  public static string InfoOf(int pid, string title) {
    string found = "";
    EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p);
      if (p == (uint)pid) { var sb = new StringBuilder(256); GetWindowText(h, sb, 256);
        if (sb.ToString() == title) { RECT r; GetWindowRect(h, out r);
          found = string.Format("{0}|{1}|{2}|{3}|{4}", IsWindowVisible(h)?1:0, r.L, r.T, r.R-r.L, r.B-r.T); return false; } }
      return true; }, IntPtr.Zero);
    return found;
  }
}
'@

$appPath = 'D:\准实时系统翻译\src\GlobalSubtitle.App\bin\Debug\net8.0-windows\win-x64\GlobalSubtitle.App.exe'
$log = "$env:LOCALAPPDATA\GlobalSubtitle\v1\logs\app.log"
$before = (Get-Content $log | Measure-Object -Line).Lines
Start-Process -FilePath $appPath -WorkingDirectory (Split-Path $appPath)
Start-Sleep -Milliseconds 1200
$proc = Get-Process GlobalSubtitle.App -ErrorAction Stop
$info = [WAuto]::InfoOf($proc.Id, 'GlobalSubtitle Overlay')
if ($info -eq '') { Write-Host 'ASSERT-FAIL overlay not found'; exit 1 }
$f = $info.Split('|')
$vis = $f[0] -eq '1'; $L = [int]$f[1]; $T = [int]$f[2]; $W = [int]$f[3]; $H = [int]$f[4]
Write-Host ("[+1.2s] visible={0} size={1}x{2}" -f $vis, $W, $H)

# 窗口坐标在高 DPI 下与截图坐标不一致，直接取主屏右下区域（字幕条在屏幕下半部）
Add-Type -AssemblyName System.Windows.Forms
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$bmp = New-Object System.Drawing.Bitmap($screen.Width, $screen.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($screen.Location, [System.Drawing.Point]::Empty, $screen.Size)
$g.Dispose()
$x0 = [int]($screen.Width * 0.45); $x1 = $screen.Width
$y0 = [int]($screen.Height * 0.55); $y1 = $screen.Height
$gold = 0
for ($x=$x0; $x -lt $x1; $x+=3) { for ($y=$y0; $y -lt $y1; $y+=3) {
  $c = $bmp.GetPixel($x, $y)
  if ($c.R -gt 200 -and $c.G -gt 160 -and $c.B -lt 120) { $gold++ }
} }
$bmp.Dispose()
Write-Host "[+1.2s] goldToastPixels=$gold (准备提示应为金色角标)"

Start-Sleep -Seconds 5
$info2 = [WAuto]::InfoOf($proc.Id, 'GlobalSubtitle Overlay')
$f2 = $info2.Split('|')
$vis2 = $f2[0] -eq '1'
$tail = Get-Content $log | Select-Object -Skip $before
$started = ($tail | Select-String '采集已启动').Count
Write-Host ("[+6.2s] visible={2} logStart={0} alive={1}" -f $started, ($null -ne (Get-Process GlobalSubtitle.App -ErrorAction SilentlyContinue)), $vis2)

if ($vis -and $gold -gt 20 -and $vis2 -and $started -ge 1) { Write-Host 'RESULT PASS'; exit 0 } else { Write-Host 'RESULT FAIL'; exit 1 }
