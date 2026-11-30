param(
    [int]$X = 120,
    [int]$Y = 90,
    [int]$W = 1300,
    [int]$H = 820,
    [switch]$Maximize,
    [switch]$NoClose
)

# Moves/resizes the shell window (coordinates and size are DIP, the way the app stores them),
# optionally maximizes it, then closes it gracefully so the placement writer runs.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not ([System.Management.Automation.PSTypeName]'PlaceProbe').Type) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class PlaceProbe {
  public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
}
'@
}

[void][PlaceProbe]::SetProcessDPIAware()

$proc = Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $proc) {
    Start-Process "src\SuwayomiClient\bin\Debug\net11.0\SuwayomiClient.exe"
    Start-Sleep -Seconds 7
    $proc = Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $proc) { throw "SuwayomiClient did not start" }
}

$h = $proc.MainWindowHandle
$scale = [PlaceProbe]::GetDpiForWindow($h) / 96.0
$r = New-Object PlaceProbe+RECT
[void][PlaceProbe]::GetWindowRect($h, [ref]$r)
"before: ($($r.Left),$($r.Top)) $($r.Right-$r.Left)x$($r.Bottom-$r.Top) scale=$scale"

# SWP_NOZORDER(4) | SWP_NOACTIVATE(16)
$px = [int]($X * $scale)
$py = [int]($Y * $scale)
$pw = [int]($W * $scale)
$ph = [int]($H * $scale)
[void][PlaceProbe]::SetWindowPos($h, [IntPtr]::Zero, $px, $py, $pw, $ph, 20)
Start-Sleep -Milliseconds 900

[void][PlaceProbe]::GetWindowRect($h, [ref]$r)
"moved:  ($($r.Left),$($r.Top)) $($r.Right-$r.Left)x$($r.Bottom-$r.Top)"

if ($Maximize) {
    # SW_MAXIMIZE
    [void][PlaceProbe]::ShowWindow($h, 3)
    Start-Sleep -Milliseconds 900
    [void][PlaceProbe]::GetWindowRect($h, [ref]$r)
    "maximized: ($($r.Left),$($r.Top)) $($r.Right-$r.Left)x$($r.Bottom-$r.Top)"
}

if ($NoClose) { return }

# WM_CLOSE: goes through Avalonia's Closing handler, which is what writes the placement.
[void][PlaceProbe]::PostMessage($h, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)
Start-Sleep -Seconds 2

$proc = Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Select-Object -First 1
"exited: " + (-not $proc)

$saved = Get-Content "src\SuwayomiClient\bin\Debug\net11.0\data\settings.json" -Raw |
    ConvertFrom-Json | Select-Object -ExpandProperty Window
"window block: " + ($saved | ConvertTo-Json -Compress)
