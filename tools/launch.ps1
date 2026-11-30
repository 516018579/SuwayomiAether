
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400
$p = Start-Process -FilePath "D:\Project\Suwayomi\src\SuwayomiClient\bin\Debug\net11.0\SuwayomiClient.exe" -ArgumentList "--page=resume" -PassThru
Start-Sleep -Seconds 9
$p.Refresh()
$sh = New-Object -ComObject WScript.Shell
$null = $sh.AppActivate($p.Id)
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class W {
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int w, int hh, uint f);
  [StructLayout(LayoutKind.Sequential)] public struct R { public int L,T,Rr,B; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out R r);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern int GetDpiForWindow(IntPtr h);
}
"@
[void][W]::SetProcessDPIAware()
$h = $p.MainWindowHandle
[void][W]::SetWindowPos($h, [IntPtr]::Zero, 20, 10, 2100, 1250, 0x0040)
Start-Sleep -Milliseconds 800
$r = New-Object W+R
[void][W]::GetWindowRect($h, [ref]$r)
"hwnd=$h rect=$($r.L),$($r.T),$($r.Rr),$($r.B) dpi=$([W]::GetDpiForWindow($h))"
