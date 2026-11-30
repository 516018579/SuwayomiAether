param([int]$X=0,[int]$Y=0,[int]$WaitMs=1000,[string]$Name="hover",[switch]$Screen)
Add-Type -AssemblyName System.Drawing,System.Windows.Forms
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class Hv {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint dx,uint dy,uint d,UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk,byte scan,uint f,UIntPtr e);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left,Top,Right,Bottom; }
}
"@
$p = Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { "NO-PROC"; exit 1 }
$hwnd = $p.MainWindowHandle
[Hv]::keybd_event(0x12,0,0,[UIntPtr]::Zero)
[Hv]::SetForegroundWindow($hwnd)
[Hv]::keybd_event(0x12,0,2,[UIntPtr]::Zero)
Start-Sleep -Milliseconds 300
$r = New-Object Hv+RECT
[Hv]::GetWindowRect($hwnd,[ref]$r) | Out-Null
$scale = 1.5
$px = [int]($r.Left + $X*$scale); $py = [int]($r.Top + $Y*$scale)
$sw = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Width
$sh = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Height
[Hv]::SetCursorPos(($px-7),($py-7))
Start-Sleep -Milliseconds 80
[Hv]::mouse_event(0x8001, [uint32](65535.0*$px/$sw), [uint32](65535.0*$py/$sh), 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds $WaitMs
$fg = [Hv]::GetForegroundWindow()
"cursor=$px,$py fgIsApp=" + ($fg -eq $hwnd) + " win=$($r.Left),$($r.Top),$($r.Right),$($r.Bottom) screen=$sw x $sh"
$dir = "D:\Project\Suwayomi\shots"
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
$w = $r.Right-$r.Left; $h = $r.Bottom-$r.Top
$bmp = New-Object System.Drawing.Bitmap($w,$h)
$g = [System.Drawing.Graphics]::FromImage($bmp)
if ($Screen) {
  $g.CopyFromScreen($r.Left,$r.Top,0,0,(New-Object System.Drawing.Size($w,$h)))
} else {
  $hdc = $g.GetHdc(); [Hv]::PrintWindow($hwnd,$hdc,2) | Out-Null; $g.ReleaseHdc($hdc)
}
$path = Join-Path $dir ($Name + ".png")
$bmp.Save($path,[System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
"OK $path $w x $h"