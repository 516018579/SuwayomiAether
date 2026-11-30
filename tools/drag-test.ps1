param(
    [int]$StartX = 700,
    [int]$StartY = 40,
    [int]$Dx = 240,
    [int]$Dy = 120,
    [string]$Prefix = "drag"
)

# Measures whether the reader's top chrome really starts a window move drag.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not ([System.Management.Automation.PSTypeName]'DragProbe').Type) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class DragProbe {
  public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
  [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint t, bool on);
  [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
  [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetFocus(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
  public struct POINT { public int X, Y; }
}
'@
}

[void][DragProbe]::SetProcessDPIAware()

$proc = Get-Process SuwayomiClient -ErrorAction SilentlyContinue |
    Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $proc) { throw "SuwayomiClient is not running." }

$h = $proc.MainWindowHandle
[void][DragProbe]::SetWindowPos($h, [IntPtr]::Zero, 320, 240, 2182, 1372, 0x0040)
Start-Sleep -Milliseconds 900

$fg = [DragProbe]::GetForegroundWindow(); $my = [DragProbe]::GetCurrentThreadId()
$fgT = [DragProbe]::GetWindowThreadProcessId($fg, [IntPtr]::Zero)
$appT = [DragProbe]::GetWindowThreadProcessId($h, [IntPtr]::Zero)
[void][DragProbe]::AttachThreadInput($my, $fgT, $true)
[void][DragProbe]::AttachThreadInput($my, $appT, $true)
[void][DragProbe]::BringWindowToTop($h)
[void][DragProbe]::SetForegroundWindow($h)
[void][DragProbe]::SetFocus($h)
[void][DragProbe]::AttachThreadInput($my, $fgT, $false)
[void][DragProbe]::AttachThreadInput($my, $appT, $false)
Start-Sleep -Milliseconds 500

$before = New-Object DragProbe+RECT
[void][DragProbe]::GetWindowRect($h, [ref]$before)
"before: ($($before.Left),$($before.Top)) $($before.Right - $before.Left)x$($before.Bottom - $before.Top)"

$sx = $before.Left + $StartX
$sy = $before.Top + $StartY
[void][DragProbe]::SetCursorPos($sx, $sy)
Start-Sleep -Milliseconds 250
[DragProbe]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 120
for ($i = 1; $i -le 12; $i++) {
    [void][DragProbe]::SetCursorPos($sx + [int]($Dx * $i / 12), $sy + [int]($Dy * $i / 12))
    Start-Sleep -Milliseconds 30
}
Start-Sleep -Milliseconds 120
[DragProbe]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 600

$after = New-Object DragProbe+RECT
[void][DragProbe]::GetWindowRect($h, [ref]$after)
"after:  ($($after.Left),$($after.Top)) $($after.Right - $after.Left)x$($after.Bottom - $after.Top)"
"moved: dx=$($after.Left - $before.Left) dy=$($after.Top - $before.Top) (wanted $Dx,$Dy)"
