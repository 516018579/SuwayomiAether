# Launch the app (newest build) with a startup page switch, wait, capture, then leave it running.
param([string]$Page = "library", [int]$WaitMs = 4000)

$exe = Get-ChildItem "D:\Project\Suwayomi\src\SuwayomiClient\bin\Debug" -Recurse -Filter SuwayomiClient.exe -ErrorAction SilentlyContinue |
  Sort-Object LastWriteTime -Descending |
  Select-Object -First 1

if (-not $exe) { Write-Output "EXE_NOT_FOUND"; exit 1 }

Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400

if ($Page -eq "library") {
  $p = Start-Process -FilePath $exe.FullName -PassThru
} else {
  $p = Start-Process -FilePath $exe.FullName -ArgumentList "--page=$Page" -PassThru
}

Start-Sleep -Milliseconds $WaitMs

if ($p.HasExited) { Write-Output "EXITED code=$($p.ExitCode)"; exit 1 }

powershell -NoProfile -ExecutionPolicy Bypass -File "D:\Project\Suwayomi\tools\capture.ps1" -Name ("04-" + $Page)
Write-Output ("pid=" + $p.Id + " exe=" + $exe.FullName)
