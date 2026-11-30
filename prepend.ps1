
param([string]$Tag="prepend")
$ErrorActionPreference='Stop'
Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
$exe='D:\Project\Suwayomi\src\SuwayomiClient\bin\Debug\net11.0\SuwayomiClient.exe'
Get-ChildItem 'D:\Project\Suwayomi\src\SuwayomiClient\bin\Debug\net11.0\data\img' -ErrorAction SilentlyContinue | Remove-Item -Force -Recurse
$env:SUW_AT='1'
Remove-Item "$env:TEMP\suwayomi-anchor.log" -ErrorAction SilentlyContinue
$p=Start-Process $exe -ArgumentList '--page=resume' -PassThru
Start-Sleep -Seconds 11
Add-Type -Namespace W -Name U -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h,IntPtr a,int x,int y,int cx,int cy,uint f);
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
[DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
[DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
[DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, int d, IntPtr e);
'@
$hwnd=$p.MainWindowHandle
[W.U]::SetWindowPos($hwnd,[IntPtr]::Zero,0,0,1200,1000,0x0040)|Out-Null
$fg=[W.U]::GetWindowThreadProcessId([W.U]::GetForegroundWindow(),[ref]$null)
$my=[W.U]::GetCurrentThreadId()
[W.U]::AttachThreadInput($my,$fg,$true)|Out-Null
[W.U]::ShowWindow($hwnd,5)|Out-Null
[W.U]::BringWindowToTop($hwnd)|Out-Null
[W.U]::SetForegroundWindow($hwnd)|Out-Null
[W.U]::AttachThreadInput($my,$fg,$false)|Out-Null
Start-Sleep -Milliseconds 800
[W.U]::SetCursorPos(600,600)|Out-Null
Start-Sleep -Milliseconds 200
# scroll down into the strip, then run back to the top so the previous chapter is prepended
for($i=0;$i -lt 12;$i++){ [W.U]::mouse_event(0x0800,0,0,-120,[IntPtr]::Zero); Start-Sleep -Milliseconds 150 }
Start-Sleep -Milliseconds 800
for($i=0;$i -lt 40;$i++){ [W.U]::mouse_event(0x0800,0,0,120,[IntPtr]::Zero); Start-Sleep -Milliseconds 120 }
Start-Sleep -Milliseconds 1500
# nudge up to arm the prepend, then wait for the previous chapter's pictures to decode above us
for($i=0;$i -lt 6;$i++){ [W.U]::mouse_event(0x0800,0,0,120,[IntPtr]::Zero); Start-Sleep -Milliseconds 400 }
Start-Sleep -Seconds 6
$all=Get-Content "$env:TEMP\suwayomi-anchor.log"
($all | ForEach-Object { ($_ -split ' ')[1] } | Group-Object | ForEach-Object { "$($_.Name)=$($_.Count)" }) -join "  "
"nonzero shifts:"
$all | Select-String -Pattern 'correct ' | Where-Object { $_ -notmatch 'shift=0\.0 ' } | Select-Object -First 20
Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Stop-Process -Force
