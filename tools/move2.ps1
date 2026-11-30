param([int]$X,[int]$Y,[string]$Out)
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices;
public class Mv {
  [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint dx,uint dy,uint d,UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk,byte scan,uint f,UIntPtr e);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left,Top,Right,Bottom; }
}
"@
$p = Get-Process SuwayomiClient | Select-Object -First 1
$h = $p.MainWindowHandle
[Mv]::keybd_event(0x12,0,0,[UIntPtr]::Zero); [Mv]::SetForegroundWindow($h); [Mv]::keybd_event(0x12,0,2,[UIntPtr]::Zero)
Start-Sleep -Milliseconds 250
$r = New-Object Mv+RECT; [Mv]::GetWindowRect($h,[ref]$r) | Out-Null
$sw=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Width; $sh=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Height
$px=[int]($r.Left + $X*1.5); $py=[int]($r.Top + $Y*1.5)
[Mv]::SetCursorPos(($px-9),($py-9)); Start-Sleep -Milliseconds 90
[Mv]::mouse_event(0x8001,[uint32](65535.0*$px/$sw),[uint32](65535.0*$py/$sh),0,[UIntPtr]::Zero)
Start-Sleep -Milliseconds 700
"moved to $px,$py"