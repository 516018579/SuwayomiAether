param(
    [Parameter(Mandatory = $true)][int]$X,
    [Parameter(Mandatory = $true)][int]$Y,
    [int]$WaitMs = 900,
    [string]$Name = "hover",
    [switch]$Screen
)

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class HoverShot2 {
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
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
  public struct RECT { public int Left, Top, Right, Bottom; }
}
'@

[void][HoverShot2]::SetProcessDPIAware()
$proc = Get-Process | Where-Object { $_.MainWindowTitle -eq 'Suwayomi Aether' } | Select-Object -First 1
if (-not $proc) { Write-Output "NOPROC"; exit 1 }

$h = $proc.MainWindowHandle
[void][HoverShot2]::ShowWindow($h, 9)
$fg = [HoverShot2]::GetForegroundWindow()
$fgPid = 0
$fgTid = [HoverShot2]::GetWindowThreadProcessId($fg, [ref]$fgPid)
$appPid = 0
$appTid = [HoverShot2]::GetWindowThreadProcessId($h, [ref]$appPid)
[void][HoverShot2]::AttachThreadInput($appTid, $fgTid, $true)
[void][HoverShot2]::BringWindowToTop($h)
[HoverShot2]::keybd_event(0x12, 0, 0, [IntPtr]::Zero)
[void][HoverShot2]::SetForegroundWindow($h)
[HoverShot2]::keybd_event(0x12, 0, 2, [IntPtr]::Zero)
[void][HoverShot2]::SetFocus($h)
[void][HoverShot2]::AttachThreadInput($appTid, $fgTid, $false)
Start-Sleep -Milliseconds 400

$rect = New-Object HoverShot2+RECT
[void][HoverShot2]::GetWindowRect($h, [ref]$rect)
$dpi = [HoverShot2]::GetDpiForWindow($h)
$scale = $dpi / 96.0
$px = $rect.Left + [int]($X * $scale)
$py = $rect.Top + [int]($Y * $scale)
[void][HoverShot2]::SetCursorPos($px, $py)
Start-Sleep -Milliseconds $WaitMs

$w = $rect.Right - $rect.Left
$hh = $rect.Bottom - $rect.Top
$out = Join-Path 'D:\Project\Suwayomi\shots' ($Name + '.png')

if ($Screen) {
    $bmp = New-Object System.Drawing.Bitmap $w, $hh
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($rect.Left, $rect.Top, 0, 0, (New-Object System.Drawing.Size $w, $hh))
    $g.Dispose()
    $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Output ("OK-SCREEN {0} {1}x{2} cursor={3},{4} fgIsApp={5}" -f $out, $w, $hh, $px, $py, ([HoverShot2]::GetForegroundWindow() -eq $h))
} else {
    $bmp = New-Object System.Drawing.Bitmap $w, $hh
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    $ok = [HoverShot2]::PrintWindow($h, $hdc, 2)
    $g.ReleaseHdc($hdc)
    $g.Dispose()
    $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Output ("OK-PRINT {0} {1}x{2} cursor={3},{4} print={5}" -f $out, $w, $hh, $px, $py, $ok)
}
