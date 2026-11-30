param(
    [Parameter(Mandatory = $true)][int]$X,
    [Parameter(Mandatory = $true)][int]$Y,
    [int]$WaitMs = 900,
    [string]$Name = "hover"
)

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class HoverShot {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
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

[void][HoverShot]::SetProcessDPIAware()
$proc = Get-Process | Where-Object { $_.MainWindowTitle -eq 'Suwayomi Aether' } | Select-Object -First 1
if (-not $proc) { Write-Output "NOPROC"; exit 1 }

$h = $proc.MainWindowHandle
[void][HoverShot]::ShowWindow($h, 9)
$fg = [HoverShot]::GetForegroundWindow()
$fgPid = 0
$fgTid = [HoverShot]::GetWindowThreadProcessId($fg, [ref]$fgPid)
$appPid = 0
$appTid = [HoverShot]::GetWindowThreadProcessId($h, [ref]$appPid)
[void][HoverShot]::AttachThreadInput($appTid, $fgTid, $true)
[void][HoverShot]::BringWindowToTop($h)
[void][HoverShot]::SetForegroundWindow($h)
[void][HoverShot]::SetFocus($h)
[void][HoverShot]::AttachThreadInput($appTid, $fgTid, $false)
Start-Sleep -Milliseconds 400

$rect = New-Object HoverShot+RECT
[void][HoverShot]::GetWindowRect($h, [ref]$rect)
$dpi = [HoverShot]::GetDpiForWindow($h)
$scale = $dpi / 96.0

$px = $rect.Left + [int]($X * $scale)
$py = $rect.Top + [int]($Y * $scale)
[void][HoverShot]::SetCursorPos($px, $py)
Start-Sleep -Milliseconds $WaitMs

$w = $rect.Right - $rect.Left
$hh = $rect.Bottom - $rect.Top
$bmp = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
$ok = [HoverShot]::PrintWindow($h, $hdc, 2)
$g.ReleaseHdc($hdc)
$g.Dispose()

$out = Join-Path 'D:\Project\Suwayomi\shots' ($Name + '.png')
$bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()

Write-Output ("OK {0} {1}x{2} cursor={3},{4} scale={5} print={6}" -f $out, $w, $hh, $px, $py, $scale, $ok)
