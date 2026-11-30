# Captures the Suwayomi Aether window into shots\<name>.png.
# The process is made DPI-aware first, otherwise GetWindowRect/PrintWindow return
# virtualised (96-DPI) coordinates and only the top-left crop is captured.
param([string]$Name = "shot", [int]$MaxWidth = 1400)

Add-Type -AssemblyName System.Drawing

if (-not ([System.Management.Automation.PSTypeName]'WinCap').Type) {
  Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class WinCap {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  public struct RECT { public int Left, Top, Right, Bottom; }
}
'@
}

[void][WinCap]::SetProcessDPIAware()

$proc = Get-Process | Where-Object { $_.MainWindowTitle -eq "Suwayomi Aether" } | Select-Object -First 1
if (-not $proc) { Write-Output "NO_WINDOW"; exit 1 }

$h = $proc.MainWindowHandle
$rect = New-Object WinCap+RECT
[void][WinCap]::GetWindowRect($h, [ref]$rect)
$w = $rect.Right - $rect.Left
$hh = $rect.Bottom - $rect.Top

$dir = "D:\Project\Suwayomi\shots"
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
$out = Join-Path $dir ($Name + ".png")

$full = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($full)
$hdc = $g.GetHdc()
$ok = [WinCap]::PrintWindow($h, $hdc, 2)
$g.ReleaseHdc($hdc)
$g.Dispose()

if ($w -gt $MaxWidth) {
  $scale = $MaxWidth / $w
  $dw = [int]($w * $scale)
  $dh = [int]($hh * $scale)
  $small = New-Object System.Drawing.Bitmap $dw, $dh
  $gs = [System.Drawing.Graphics]::FromImage($small)
  $gs.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
  $gs.DrawImage($full, 0, 0, $dw, $dh)
  $gs.Dispose()
  $small.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
  $small.Dispose()
} else {
  $full.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
}

$full.Dispose()
Write-Output ("OK {0} {1}x{2} print={3}" -f $out, $w, $hh, $ok)
