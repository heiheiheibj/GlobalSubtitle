# 列出指定进程的所有顶层窗口：句柄/可见性/标题/尺寸。C# 内部做 EnumWindows，避免 PS 委托问题。
param([int]$TargetPid = 0)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public class WinEnum {
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    public static List<string> List(int targetPid) {
        var results = new List<string>();
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid == (uint)targetPid) {
                var sb = new StringBuilder(256);
                GetWindowText(h, sb, 256);
                RECT r; GetWindowRect(h, out r);
                results.Add(string.Format("{0}|vis={1}|{2}x{3}|{4}", h, IsWindowVisible(h), r.R - r.L, r.B - r.T, sb));
            }
            return true;
        }, IntPtr.Zero);
        return results;
    }
}
'@
if ($TargetPid -le 0) { $TargetPid = (Get-Process GlobalSubtitle.App -ErrorAction Stop).Id }
Write-Host "[PROGRESS] pid=$TargetPid"
[WinEnum]::List($TargetPid) | ForEach-Object { Write-Host $_ }
