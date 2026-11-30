param(
    [Parameter(Mandatory = $true)][int]$X,
    [Parameter(Mandatory = $true)][int]$Y,
    [int]$WaitMs = 1200,
    [string]$Name = "click",
    [switch]$Screen,
    [int]$AfterX = 6,
    [int]$AfterY = 6
)

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class Click2 {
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
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
  public struct RECT { public int Left, Top, Right, Bottom; }
}
'@

[void][Click2]::SetProcessDPIAware()
$proc = Get-Process | Where-Object { $_.MainWindowTitle -eq 'Suwayomi Aether' } | Select-Object -First 1
if (-not $proc) { Write-Output "NOPROC"; exit 1 }
$h = $proc.MainWindowHandle
[void][Click2]::ShowWindow($h, 9)
$fgPid = 0
$fgTid = [Click2]::GetWindowThreadProcessId([Click2]::GetForegroundWindow(), [ref]$fgPid)
$appPid = 0
$appTid = [Click2]::GetWindowThreadProcessId($h, [ref]$appPid)
[void][Click2]::AttachThreadInput($appTid, $fgTid, $true)
[void][Click2]::BringWindowToTop($h)
[Click2]::keybd_event(0x12, 0, 0, [IntPtr]::Zero)
[void][Click2]::SetForegroundWindow($h)
[Click2]::keybd_event(0x12, 0, 2, [IntPtr]::Zero)
[void][Click2]::SetFocus($h)
[void][Click2]::AttachThreadInput($appTid, $fgTid, $false)
Start-Sleep -Milliseconds 400

$rect = New-Object Click2+RECT
[void][Click2]::GetWindowRect($h, [ref]$rect)
$scale = [Click2]::GetDpiForWindow($h) / 96.0
$px = $rect.Left + [int]($X * $scale)
$py = $rect.Top + [int]($Y * $scale)

[void][Click2]::SetCursorPos($px, $py)
Start-Sleep -Milliseconds 250
[Click2]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 80
[Click2]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds $WaitMs

# 把指针移开，避免悬停态污染截图
[void][Click2]::SetCursorPos($rect.Left + [int]($AfterX * $scale), $rect.Top + [int]($AfterY * $scale))
Start-Sleep -Milliseconds 400

$w = $rect.Right - $rect.Left
$hh = $rect.Bottom - $rect.Top
$out = Join-Path 'D:\Project\Suwayomi\shots' ($Name + '.png')
$bmp = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
if ($Screen) {
    $g.CopyFromScreen($rect.Left, $rect.Top, 0, 0, (New-Object System.Drawing.Size $w, $hh))
} else {
    $hdc = $g.GetHdc()
    [void][System.Windows.Forms.Application]::DoEvents()
    $g.ReleaseHdc($hdc)
}
$g.Dispose()
$bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output ("OK {0} {1}x{2} click={3},{4} fgIsApp={5}" -f $out, $w, $hh, $px, $py, ([Click2]::GetForegroundWindow() -eq $h))
