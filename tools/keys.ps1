param(
    [Parameter(Mandatory = $true)][string]$Keys,
    [int]$WaitMs = 900,
    [string]$Name = ""
)

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class WinKeys {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool f);
  [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  public struct RECT { public int Left, Top, Right, Bottom; }
}
'@

[void][WinKeys]::SetProcessDPIAware()
$proc = Get-Process | Where-Object { $_.MainWindowTitle -eq 'Suwayomi Aether' } | Select-Object -First 1
if (-not $proc) { Write-Output "NOPROC"; exit 1 }

$h = $proc.MainWindowHandle
$fg = [WinKeys]::GetForegroundWindow()
$p = 0
$fgTid = [WinKeys]::GetWindowThreadProcessId($fg, [ref]$p)
$appTid = [WinKeys]::GetWindowThreadProcessId($h, [ref]$p)
[void][WinKeys]::AttachThreadInput($appTid, $fgTid, $true)
[void][WinKeys]::BringWindowToTop($h)
[void][WinKeys]::SetForegroundWindow($h)
[void][WinKeys]::SetFocus($h)
[void][WinKeys]::AttachThreadInput($appTid, $fgTid, $false)
Start-Sleep -Milliseconds 450

[System.Windows.Forms.SendKeys]::SendWait($Keys)
Start-Sleep -Milliseconds $WaitMs

if ($Name -ne "") {
    $rect = New-Object WinKeys+RECT
    [void][WinKeys]::GetWindowRect($h, [ref]$rect)
    $w = $rect.Right - $rect.Left
    $hh = $rect.Bottom - $rect.Top
    $bmp = New-Object System.Drawing.Bitmap $w, $hh
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    $ok = [WinKeys]::PrintWindow($h, $hdc, 2)
    $g.ReleaseHdc($hdc)
    $g.Dispose()

    $nw = 1400
    $nh = [int]($hh * ($nw / $w))
    $resized = New-Object System.Drawing.Bitmap $nw, $nh
    $g2 = [System.Drawing.Graphics]::FromImage($resized)
    $g2.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g2.DrawImage($bmp, 0, 0, $nw, $nh)
    $g2.Dispose()
    $out = "D:\Project\Suwayomi\shots\$Name.png"
    $resized.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
    $resized.Dispose()
    $bmp.Dispose()
    Write-Output "OK $out print=$ok"
}
else {
    Write-Output "OK keys=$Keys"
}
