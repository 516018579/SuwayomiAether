param(
    [Parameter(Mandatory = $true)][int]$X,
    [Parameter(Mandatory = $true)][int]$Y,
    [int]$WaitMs = 1200,
    [string]$Name = "05-click"
)

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class WinClick {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
  [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr h);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  public struct RECT { public int Left, Top, Right, Bottom; }
}
'@

[void][WinClick]::SetProcessDPIAware()
$proc = Get-Process | Where-Object { $_.MainWindowTitle -eq 'Suwayomi Aether' } | Select-Object -First 1
if (-not $proc) { Write-Output "NOPROC"; exit 1 }

$h = $proc.MainWindowHandle
[void][WinClick]::ShowWindow($h, 9)
$fg = [WinClick]::GetForegroundWindow()
$fgPid = 0
$fgTid = [WinClick]::GetWindowThreadProcessId($fg, [ref]$fgPid)
$appPid = 0
$appTid = [WinClick]::GetWindowThreadProcessId($h, [ref]$appPid)
[void][WinClick]::AttachThreadInput($appTid, $fgTid, $true)
[void][WinClick]::BringWindowToTop($h)
[void][WinClick]::SetForegroundWindow($h)
[void][WinClick]::SetFocus($h)
[void][WinClick]::AttachThreadInput($appTid, $fgTid, $false)
Start-Sleep -Milliseconds 500

$rect = New-Object WinClick+RECT
[void][WinClick]::GetWindowRect($h, [ref]$rect)
$dpi = [WinClick]::GetDpiForWindow($h)
$scale = $dpi / 96.0

$px = $rect.Left + [int]($X * $scale)
$py = $rect.Top + [int]($Y * $scale)

[void][WinClick]::SetCursorPos($px, $py)
Start-Sleep -Milliseconds 120
[WinClick]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 60
[WinClick]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)

Start-Sleep -Milliseconds $WaitMs

# move the pointer away so hover states do not pollute the shot
[void][WinClick]::SetCursorPos($rect.Left + 4, $rect.Top + 4)
Start-Sleep -Milliseconds 350

$w = $rect.Right - $rect.Left
$hh = $rect.Bottom - $rect.Top
$bmp = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
$ok = [WinClick]::PrintWindow($h, $hdc, 2)
$g.ReleaseHdc($hdc)
$g.Dispose()

$target = 1400
$scaleDown = $target / $w
$nw = [int]$target
$nh = [int]($hh * $scaleDown)
$resized = New-Object System.Drawing.Bitmap $nw, $nh
$g2 = [System.Drawing.Graphics]::FromImage($resized)
$g2.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g2.DrawImage($bmp, 0, 0, $nw, $nh)
$g2.Dispose()

$out = "D:\Project\Suwayomi\shots\$Name.png"
$resized.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
$resized.Dispose()
$bmp.Dispose()

Write-Output "OK $out ${w}x${hh} click=$px,$py scale=$scale print=$ok"
