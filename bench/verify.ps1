# Independent checks for the benchmark (not timed): reads through the UI Automation client of the .NET Framework,
# which none of the tools under test uses, or through Windows itself.
#   verify.ps1 notepad-text | calc-display | newest-event <log> | root-subjects | machine
param([Parameter(Mandatory)][string]$What, [string]$Arg = '')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root = [Windows.Automation.AutomationElement]::RootElement
function Top([string]$ProcessName) {
  $procs = @(Get-Process $ProcessName -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
  foreach ($w in $root.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition)) {
    if ($procs -contains $w.Current.ProcessId) { return $w }
  }
  return $null
}
switch ($What) {
  'notepad-text' {
    $w = Top 'Notepad'
    if (-not $w) { 'no window'; break }
    $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Document)
    $d = $w.FindFirst([Windows.Automation.TreeScope]::Descendants, $c)
    if (-not $d) { 'no document'; break }
    $tp = $d.GetCurrentPattern([Windows.Automation.TextPattern]::Pattern)
    $tp.DocumentRange.GetText(-1)
  }
  'calc-display' {
    $w = Top 'CalculatorApp'
    if (-not $w) { $w = Top 'ApplicationFrameHost' }
    $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, 'CalculatorResults')
    $r = $w.FindFirst([Windows.Automation.TreeScope]::Descendants, $c)
    if ($r) { $r.Current.Name } else { 'no display' }
  }
  'newest-event' {
    [xml]$x = (& wevtutil.exe qe $Arg /c:1 /rd:true /f:xml) -join ''
    $id = $x.Event.System.EventID
    if ($id -isnot [string]) { $id = $id.'#text' }   # with a Qualifiers attribute the ID is the element text
    $x.Event.System.Provider.Name + '|' + $id
  }
  'root-subjects' {
    Get-ChildItem Cert:\CurrentUser\Root | ForEach-Object { $_.GetNameInfo([Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) } | Sort-Object -Unique
  }
  'machine' {
    $os = Get-CimInstance Win32_OperatingSystem
    $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
    $cs = Get-CimInstance Win32_ComputerSystem
    Add-Type -AssemblyName System.Windows.Forms
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    [ordered]@{ os = $os.Caption; build = $os.BuildNumber; ui_language = (Get-UICulture).Name; cpu = $cpu.Name.Trim();
      logical_processors = $cs.NumberOfLogicalProcessors; memory_gb = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1);
      virtual_machine = $cs.Model; screen = "$($b.Width)x$($b.Height)" } | ConvertTo-Json -Compress
  }
}
