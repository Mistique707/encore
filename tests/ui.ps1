# Drives a running Encore through UI Automation: ui.ps1 "nav:Recording" "shot:C:\x.png" "click:Clip now" "wait:2"
param([string[]]$steps, [int]$ProcId)
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -Namespace N -Name W -MemberDefinition '[DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f); [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, int[] r); [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();'
[void][N.W]::SetProcessDPIAware()
$A = [Windows.Automation.AutomationElement]; $T = [Windows.Automation.TreeScope]
function Win {
  $c = New-Object Windows.Automation.AndCondition (New-Object Windows.Automation.PropertyCondition $A::ProcessIdProperty, $ProcId), (New-Object Windows.Automation.PropertyCondition $A::NameProperty, 'Encore')
  $A::RootElement.FindFirst($T::Children, $c)
}
function Find($n) { (Win).FindFirst($T::Descendants, (New-Object Windows.Automation.PropertyCondition $A::NameProperty, $n)) }
foreach ($s in $steps) {
  $k, $v = $s -split ':', 2
  switch ($k) {
    'nav' { (Find $v).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 500 }
    'click' { $e = Find $v; if (-not $e) { "no element: $v"; break }; $e.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 400 }
    'toggle' { (Find $v).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle(); Start-Sleep -Milliseconds 300 }
    'pick' { $n, $o = $v -split '=', 2; $e = Find $n; $e.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand(); Start-Sleep -Milliseconds 300
      $i = $e.FindAll($T::Descendants, (New-Object Windows.Automation.PropertyCondition $A::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem)); $hit = $i | Where-Object { $_.Current.Name -eq $o -or $_.FindFirst($T::Descendants, (New-Object Windows.Automation.PropertyCondition $A::NameProperty, $o)) } | Select-Object -First 1
      if ($hit) { $hit.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() } else { "no option $o" }; $e.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse(); Start-Sleep -Milliseconds 300 }
    'set' { $n, $o = $v -split '=', 2; $e = Find $n; $e.SetFocus(); $e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($o); Start-Sleep -Milliseconds 200 }
    'scroll' { (Win).FindAll($T::Descendants, (New-Object Windows.Automation.PropertyCondition $A::IsScrollPatternAvailableProperty, $true)) | ForEach-Object { $p = $_.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern); if ($p.Current.VerticallyScrollable) { $p.SetScrollPercent(-1, [double]$v) } }; Start-Sleep -Milliseconds 300 }
    'close' { (Win).GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close() }
    'wait' { Start-Sleep -Seconds ([double]$v) }
    'text' { (Win).FindAll($T::Descendants, [Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name } | Where-Object { $_.Length -gt 1 } }
    'shot' { $h = [IntPtr](Win).Current.NativeWindowHandle; $r = New-Object int[] 4; [void][N.W]::GetWindowRect($h, $r); $b = New-Object Drawing.Bitmap ($r[2] - $r[0]), ($r[3] - $r[1]); $g = [Drawing.Graphics]::FromImage($b); $dc = $g.GetHdc(); [void][N.W]::PrintWindow($h, $dc, 2); $g.ReleaseHdc($dc); $b.Save($v, 'Png'); $g.Dispose(); $b.Dispose() }
  }
}
