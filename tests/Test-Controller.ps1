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
    Click 'New'
    Click 'Toggle inspector'
    Edit 'PanelName' 'Fixture one'
    Edit 'Startup' 'http://127.0.0.1:8765/?panel=1'
    Edit 'Zoom' '75'
    $adv = Wait-For { Find-Control $name 'Advanced' } 'Advanced expander'
    $adv.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Edit 'Resolution' '1600x900'
    Click 'Apply assignment'
    Click 'Settings'
    Edit 'ProfileName' 'CI acceptance fixture'
    Click 'Save as copy'
    Wait-For { (Find-Control $id 'Notice').Current.Name -like 'Saved CI acceptance fixture*' } 'saved profile' | Out-Null
    $profileDir=Join-Path $env:LOCALAPPDATA 'DynamicDesktopConsole/profiles'
    $profile=Get-ChildItem $profileDir -Filter '*.json' | ForEach-Object { Get-Content $_.FullName -Raw | ConvertFrom-Json } | Where-Object name -eq 'CI acceptance fixture' | Select-Object -First 1
    $viewport=$profile.panels[0].viewport
    if ($viewport.width -ne 1600 -or $viewport.height -ne 900 -or $viewport.mode -ne 0) { throw 'Edited desktop viewport was not saved' }
    $second = Start-Process -FilePath $Executable -PassThru
    if (!$second.WaitForExit(10000) -or $second.ExitCode -ne 0) { throw 'Second launch did not return to the existing controller.' }
    $targets = Find-Control $id 'Targets'
    $targets.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $item = Wait-For {
        $targets.FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem))
    } 'virtual display option'
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $targets.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
    (Find-Control $id 'TestPrimary').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Click 'Toggle inspector'
    Click 'Start / Resume wall'
    Wait-For { (Find-Control $id 'PanelStatus').Current.Name -like '*Healthy*' } 'first live panel in packaged application' | Out-Null
    Wait-For { (Find-Control $id 'WallHealthSummary').Current.Name -like '*1 healthy*' } 'wall health summary' | Out-Null
    Write-Output 'PASS wall health summary reflects live panel state'
    function Assert-Zoom([string]$Expected) {
        Wait-For { (Find-Control $id 'Zoom').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -eq $Expected } "zoom $Expected" | Out-Null
        if ((Find-Control $id 'PanelStatus').Current.Name -notlike '*Healthy*') { throw 'Live zoom changed navigation state' }
    }
    Click 'Zoom in'
    Assert-Zoom '85'
    Click 'Zoom out'
    Assert-Zoom '75'
    Edit 'Zoom' '125'
    (Find-Control $id 'Zoom').SetFocus()
    (New-Object -ComObject WScript.Shell).SendKeys('{ENTER}')
    Assert-Zoom '125'
    Click 'Reset zoom'
    Assert-Zoom '100'
    Click 'Save profile'
    Wait-For { (Find-Control $id 'Notice').Current.Name -like 'Saved CI acceptance fixture*' } 'saved live zoom' | Out-Null
    $saved = Get-ChildItem $profileDir -Filter '*.json' | ForEach-Object { Get-Content $_.FullName -Raw | ConvertFrom-Json } | Where-Object name -eq 'CI acceptance fixture' | Select-Object -First 1
    if ($saved.panels[0].zoom -ne 1) { throw 'Live zoom was not persisted' }
    Write-Output 'PASS selected panel live zoom in/out, direct entry, reset and persistence'
    Click 'Focus on display'
    Wait-For { (Find-Control $id 'PanelStatus').Current.Name -like '*Display focus*' } 'focused presentation' | Out-Null
    Click 'Restore grid'
    Wait-For { (Find-Control $id 'PanelStatus').Current.Name -like '*Grid*' } 'controller restore action' | Out-Null
    # Send shortcuts to the fixture browser only after explicitly activating the test wall.
    $shell = New-Object -ComObject WScript.Shell
    if (!$shell.AppActivate('Dynamic Desktop Console presentation')) { throw 'Test wall activation failed.' }
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class FixtureMouse {
    [DllImport("user32")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, System.UIntPtr info);
    [DllImport("user32")] public static extern void keybd_event(byte key, byte scan, uint flags, System.UIntPtr extra);
}
'@
    $screen = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    [void][FixtureMouse]::SetCursorPos([int]($screen.Width / 8),[int]($screen.Height / 3))
    [FixtureMouse]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    [FixtureMouse]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
    # Inject physical key-down/up events. WScript SendKeys can leave modifier state
    # ambiguous when a hosted WebView owns focus on Windows CI.
    $shell.SendKeys('{F11}')
    Wait-For { (Find-Control $id 'PanelStatus').Current.Name -like 'Normal*' } 'F11 from live browser' | Out-Null
    Start-Sleep -Milliseconds 250
    [FixtureMouse]::keybd_event(0x11,0,0,[UIntPtr]::Zero) # Ctrl down
    [FixtureMouse]::keybd_event(0x7A,0,0,[UIntPtr]::Zero) # F11 down
    [FixtureMouse]::keybd_event(0x7A,0,2,[UIntPtr]::Zero) # F11 up
    [FixtureMouse]::keybd_event(0x11,0,2,[UIntPtr]::Zero) # Ctrl up
    Wait-For { (Find-Control $id 'PanelStatus').Current.Name -like '*Display focus*' } 'Ctrl+F11 from live browser' | Out-Null
    $shell.SendKeys('{ESC}')
    Wait-For { (Find-Control $id 'PanelStatus').Current.Name -like '*Grid*' } 'Esc restore' | Out-Null
    Click 'Stop wall'
    Wait-For { (Find-Control $id 'Notice').Current.Name -eq 'Wall stopped.' } 'visible Stop action' | Out-Null
    if (!$proc.CloseMainWindow() -or !$proc.WaitForExit(10000) -or $proc.ExitCode -ne 0) { throw 'Packaged app failed graceful exit.' }
    Write-Output 'PASS packaged launch, accessible assignment editor, profile save, second launch, stop and clean exit'
} finally {
    if (!$proc.HasExited) { [void]$proc.CloseMainWindow(); if (!$proc.WaitForExit(5000)) { $proc.Kill() } }
}
