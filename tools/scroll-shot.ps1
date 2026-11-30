param(
    [Parameter(Mandatory = $true)][int]$X,
    [Parameter(Mandatory = $true)][int]$Y,
    [int]$Clicks = 6,
    [int]$WaitMs = 900,
    [string]$Name = "08-scroll"
)

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class WinScroll {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, int d, IntPtr e);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  public struct RECT { public int Left, Top, Right, Bottom; }
}
'@

[void][WinScroll]::SetProcessDPIAware()
$proc = Get-Process | Where-Object { $_.MainWindowTitle -eq 'Suwayomi Aether' } | Select-Object -First 1
if (-not $proc) { Write-Output "NOPROC"; exit 1 }

$h = $proc.MainWindowHandle
[void][WinScroll]::SetForegroundWindow($h)
Start-Sleep -Milliseconds 500

$rect = New-Object WinScroll+RECT
[void][WinScroll]::GetWindowRect($h, [ref]$rect)
$scale = [WinScroll]::GetDpiForWindow($h) / 96.0

[void][WinScroll]::SetCursorPos($rect.Left + [int]($X * $scale), $rect.Top + [int]($Y * $scale))
Start-Sleep -Milliseconds 200

for ($i = 0; $i -lt $Clicks; $i++) {
    [WinScroll]::mouse_event(0x0800, 0, 0, -120, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 120
}

Start-Sleep -Milliseconds $WaitMs
[void][WinScroll]::SetCursorPos($rect.Left + 5, $rect.Top + 5)
Start-Sleep -Milliseconds 400

$w = $rect.Right - $rect.Left
$hh = $rect.Bottom - $rect.Top
$bmp = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
$ok = [WinScroll]::PrintWindow($h, $hdc, 2)
$g.ReleaseHdc($hdc)
$g.Dispose()

$nh = [int]($hh * 1400 / $w)
$rs = New-Object System.Drawing.Bitmap 1400, $nh
$g2 = [System.Drawing.Graphics]::FromImage($rs)
$g2.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g2.DrawImage($bmp, 0, 0, 1400, $nh)
$g2.Dispose()
$out = "D:\Project\Suwayomi\shots\$Name.png"
$rs.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
$rs.Dispose(); $bmp.Dispose()
Write-Output "OK $out ${w}x${hh} print=$ok"
