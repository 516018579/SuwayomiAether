param([string]$Out)
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$p = Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Select-Object -First 1
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::IsControlElementProperty, $true)
$delText = -join @([char]0x79FB,[char]0x51FA,[char]0x4E66,[char]0x67B6)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
$cards = @()
foreach ($e in $all) {
  $c = $e.Current
  if ($c.ControlType.ProgrammaticName -eq "ControlType.Button" -and $c.Name -match "^[0-9]+$") { $cards += $c.Name }
}
$delRect = $null
foreach ($e in $all) { if ($e.Current.HelpText -eq $delText) { $delRect = $e.Current.BoundingRectangle; break } }
$o = "cards=" + $cards.Count
if ($null -ne $delRect) { $o = $o + " del=" + [int]$delRect.X + "," + [int]$delRect.Y + " " + [int]$delRect.Width + "x" + [int]$delRect.Height }
else { $o = $o + " del=none" }
[System.IO.File]::WriteAllText($Out, $o, (New-Object System.Text.UTF8Encoding($false)))
$o