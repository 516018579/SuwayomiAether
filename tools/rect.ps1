param([int]$DelaySec = 6)

# Prints the live window rect (physical pixels) plus whatever the app logged while restoring
# the saved placement.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not ([System.Management.Automation.PSTypeName]'RectProbe').Type) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class RectProbe {
  public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
}
'@
}

[void][RectProbe]::SetProcessDPIAware()
Start-Sleep -Seconds $DelaySec

$proc = Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $proc) {
    "process: not running"
    return
}

$r = New-Object RectProbe+RECT
[void][RectProbe]::GetWindowRect($proc.MainWindowHandle, [ref]$r)
"actual: ($($r.Left),$($r.Top)) $($r.Right-$r.Left)x$($r.Bottom-$r.Top)"

$log = "src\SuwayomiClient\bin\Debug\net11.0\data\place.log"
if (Test-Path $log) {
    "log:"
    Get-Content $log | ForEach-Object { "  $_" }
}
