param([string]$Out)
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$p = Get-Process SuwayomiClient -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { "no proc"; exit }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::IsControlElementProperty, $true)
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("cpu=" + [math]::Round($p.CPU,1) + " mem=" + [int]($p.WorkingSet64/1MB))
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
foreach ($e in $all) {
  $c = $e.Current
  if ($c.ControlType.ProgrammaticName -eq "ControlType.Text" -and $c.Name.Contains("部作品")) { $lines.Add("summary: " + $c.Name) }
  if ($c.ControlType.ProgrammaticName -eq "ControlType.List") {
    $sp = $null
    $ok = $e.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$sp)
    $r = $c.BoundingRectangle
    if ($ok -and $r.Height -gt 400) { $lines.Add("list h=" + [int]$r.Height + " scrollable=" + $sp.Current.VerticallyScrollable + " vview=" + [math]::Round($sp.Current.VerticalViewSize,3) + " vpct=" + [math]::Round($sp.Current.VerticalScrollPercent,2)) }
  }
}
[System.IO.File]::WriteAllLines($Out, $lines, (New-Object System.Text.UTF8Encoding($false)))
($lines -join " ; ")