# For the disposable Windows CI account. Starts the packaged application and writes a sample profile.
param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$proc = Start-Process -FilePath $Executable -PassThru
function Wait-For([scriptblock]$Probe, [string]$Description) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($proc.HasExited) { throw "Controller exited during $Description (code $($proc.ExitCode))." }
        $value = & $Probe
        if ($value) { return $value }
        Start-Sleep -Milliseconds 150
    } while ($watch.Elapsed.TotalSeconds -lt 35)
    throw "Timed out waiting for $Description."
}
try {
    $handle = Wait-For { $proc.Refresh(); if ($proc.MainWindowHandle -ne 0) { $proc.MainWindowHandle } } 'packaged controller'
    $root = [Windows.Automation.AutomationElement]::FromHandle($handle)
    function Find-Control($Property,$Value) {
        $condition = [Windows.Automation.PropertyCondition]::new($Property,$Value)
        $root.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
    }
    $name = [Windows.Automation.AutomationElement]::NameProperty
    $id = [Windows.Automation.AutomationElement]::AutomationIdProperty
    function Click([string]$Caption) {
        $control = Wait-For { Find-Control $name $Caption } $Caption
        $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    function Edit([string]$IdValue,[string]$Value) {
        $control = Wait-For { Find-Control $id $IdValue } $IdValue
        $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($Value)
    }
    Edit 'PanelName' 'Fixture one'
    Edit 'Startup' 'http://127.0.0.1:8765/?panel=1'
    Edit 'Zoom' '75'
    Click 'Apply assignment'
    Edit 'ProfileName' 'CI acceptance fixture'
    Click 'Save as copy'
    Wait-For { (Find-Control $id 'Notice').Current.Name -like 'Saved CI acceptance fixture*' } 'saved profile' | Out-Null
    $second = Start-Process -FilePath $Executable -PassThru
    if (!$second.WaitForExit(10000) -or $second.ExitCode -ne 0) { throw 'Second launch did not return to the existing controller.' }
    Click 'Stop wall'
    Wait-For { (Find-Control $id 'Notice').Current.Name -eq 'Wall stopped.' } 'visible Stop action' | Out-Null
    if (!$proc.CloseMainWindow() -or !$proc.WaitForExit(10000) -or $proc.ExitCode -ne 0) { throw 'Packaged app failed graceful exit.' }
    Write-Output 'PASS packaged launch, accessible assignment editor, profile save, second launch, stop and clean exit'
} finally {
    if (!$proc.HasExited) { [void]$proc.CloseMainWindow(); if (!$proc.WaitForExit(5000)) { $proc.Kill() } }
}

