param([int]$X,[int]$Y,[int]$WaitMs=1500,[string]$Name="clickabs")
Add-Type -AssemblyName System.Drawing,System.Windows.Forms
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class CL {
  [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint dx,uint dy,uint d,UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk,byte scan,uint f,UIntPtr e);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left,Top,Right,Bottom; }
}
"@
$p = Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { "NO-PROC"; exit 1 }
$h = $p.MainWindowHandle
[CL]::keybd_event(0x12,0,0,[UIntPtr]::Zero)
[CL]::SetForegroundWindow($h)
[CL]::keybd_event(0x12,0,2,[UIntPtr]::Zero)
Start-Sleep -Milliseconds 300
$r = New-Object CL+RECT
[CL]::GetWindowRect($h,[ref]$r) | Out-Null
$sw=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Width
$sh=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Height
[CL]::SetCursorPos(($X-20),($Y-20))
Start-Sleep -Milliseconds 150
[CL]::mouse_event(0x8001,[uint32](65535.0*$X/$sw),[uint32](65535.0*$Y/$sh),0,[UIntPtr]::Zero)
Start-Sleep -Milliseconds 400
[CL]::mouse_event(0x0002,0,0,0,[UIntPtr]::Zero)
Start-Sleep -Milliseconds 90
[CL]::mouse_event(0x0004,0,0,0,[UIntPtr]::Zero)
Start-Sleep -Milliseconds $WaitMs
$fg = [CL]::GetForegroundWindow()
$dir = "D:\Project\Suwayomi\shots"
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
$w = $r.Right-$r.Left; $hh = $r.Bottom-$r.Top
$bmp = New-Object System.Drawing.Bitmap($w,$hh)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r.Left,$r.Top,0,0,(New-Object System.Drawing.Size($w,$hh)))
$path = Join-Path $dir ($Name + ".png")
$bmp.Save($path,[System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
"clicked=$X,$Y fgIsApp=" + ($fg -eq $h) + " saved=$path"