param(
    [int]$Notches = 3,
    [int]$GapMs = 40,
    [string]$Prefix = "smooth",
    [switch]$Up
)

# Drives the reader with real wheel input so the eased scroll can be captured mid-flight.
# Windows only delivers synthetic input to the foreground window, and SetForegroundWindow is
# refused unless the calling process already owns the foreground — AttachThreadInput is the
# standard way around that.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not ([System.Management.Automation.PSTypeName]'WheelProbe').Type) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class WheelProbe {
  public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
  [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint attach, uint to, bool on);
  [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
  [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetFocus(IntPtr h);
}
'@
}

[void][WheelProbe]::SetProcessDPIAware()

$proc = Get-Process SuwayomiClient -ErrorAction SilentlyContinue |
    Where-Object { $_.MainWindowHandle -ne 0 } |
    Select-Object -First 1
if (-not $proc) { throw "SuwayomiClient is not running." }

$h = $proc.MainWindowHandle
[void][WheelProbe]::SetWindowPos($h, [IntPtr]::Zero, 200, 120, 2182, 1372, 0x0040)
Start-Sleep -Milliseconds 1000

# Borrow the foreground thread's input queue so the OS accepts our activation request.
$fg = [WheelProbe]::GetForegroundWindow()
$fgThread = [WheelProbe]::GetWindowThreadProcessId($fg, [IntPtr]::Zero)
$myThread = [WheelProbe]::GetCurrentThreadId()
$appThread = [WheelProbe]::GetWindowThreadProcessId($h, [IntPtr]::Zero)
[void][WheelProbe]::AttachThreadInput($myThread, $fgThread, $true)
[void][WheelProbe]::AttachThreadInput($myThread, $appThread, $true)
[void][WheelProbe]::BringWindowToTop($h)
$activated = [WheelProbe]::SetForegroundWindow($h)
[void][WheelProbe]::SetFocus($h)
[void][WheelProbe]::AttachThreadInput($myThread, $fgThread, $false)
[void][WheelProbe]::AttachThreadInput($myThread, $appThread, $false)
Start-Sleep -Milliseconds 500

$foreground = [WheelProbe]::GetForegroundWindow()
"activated=$activated foregroundIsApp=$($foreground -eq $h)"

$r = New-Object WheelProbe+RECT
[void][WheelProbe]::GetWindowRect($h, [ref]$r)
"rect: ($($r.Left),$($r.Top)) $($r.Right - $r.Left)x$($r.Bottom - $r.Top)"

[void][WheelProbe]::SetCursorPos($r.Left + [int](($r.Right - $r.Left) / 2), $r.Top + [int](($r.Bottom - $r.Top) / 2))
Start-Sleep -Milliseconds 300

# 120 wheel detents per notch; 0xFFFF...88 is -120 re-interpreted as unsigned.
$delta = if ($Up) { [uint32]120 } else { [uint32]4294967176 }
for ($i = 0; $i -lt $Notches; $i++) {
    [WheelProbe]::mouse_event(0x0800, 0, 0, $delta, [IntPtr]::Zero)
    Start-Sleep -Milliseconds $GapMs
}

& "$PSScriptRoot\capture.ps1" -Name "$Prefix-mid" | Out-Null
Start-Sleep -Milliseconds 130
& "$PSScriptRoot\capture.ps1" -Name "$Prefix-mid2" | Out-Null
Start-Sleep -Seconds 2
& "$PSScriptRoot\capture.ps1" -Name "$Prefix-end" | Out-Null
"screens: shots/$Prefix-mid.png shots/$Prefix-mid2.png shots/$Prefix-end.png"
