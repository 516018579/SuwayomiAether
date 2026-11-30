param(
    [Parameter(Mandatory = $true)][int]$Up,
    [int]$Clicks = 3,
    [int]$WaitMs = 1500,
    [string]$Name = "wheel"
)
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class WH {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  public struct RECT { public int Left, Top, Right, Bottom; }
}
'@
[void][WH]::SetProcessDPIAware()
$proc = Get-Process | Where-Object { $_.MainWindowTitle -eq 'Suwayomi Aether' } | Select-Object -First 1
if (-not $proc) { Write-Output "NOPROC"; exit 1 }
$h = $proc.MainWindowHandle
[void][WH]::SetForegroundWindow($h)
Start-Sleep -Milliseconds 400
$rect = New-Object WH+RECT
[void][WH]::GetWindowRect($h, [ref]$rect)
$scale = [WH]::GetDpiForWindow($h) / 96.0
$px = $rect.Left + [int](700 * $scale)
$py = $rect.Top + [int](500 * $scale)
[void][WH]::SetCursorPos($px, $py)
Start-Sleep -Milliseconds 200
$fg = [WH]::GetForegroundWindow()
Write-Output ("fg-match=" + ($fg -eq $h))
for ($i = 0; $i -lt $Clicks; $i++) {
    if ($Up -eq 1) { $w = 120 * 65536 } else { $w = -120 * 65536 }
    [void][WH]::PostMessage($h, 0x020A, [IntPtr]$w, [IntPtr](($py -shl 16) -bor ($px -band 0xFFFF)))
    Start-Sleep -Milliseconds 150
}
Start-Sleep -Milliseconds $WaitMs
Start-Sleep -Milliseconds 300
$w2 = $rect.Right - $rect.Left
$hh = $rect.Bottom - $rect.Top
$bmp = New-Object System.Drawing.Bitmap $w2, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
$ok = [WH]::PrintWindow($h, $hdc, 2)
$g.ReleaseHdc($hdc)
$g.Dispose()
$target = 1400
$nh = [int]($hh * $target / $w2)
$rs = New-Object System.Drawing.Bitmap $target, $nh
$g2 = [System.Drawing.Graphics]::FromImage($rs)
$g2.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g2.DrawImage($bmp, 0, 0, $target, $nh)
$g2.Dispose()
$out = "D:\Project\Suwayomi\shots\$Name.png"
$rs.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
$rs.Dispose(); $bmp.Dispose()
Write-Output "OK $out print=$ok"
