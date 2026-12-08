# Run after the wall has been configured and warmed for at least ten minutes.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$HostProcessId,
    [Parameter(Mandatory)][ValidateSet(0,4,9)][int]$Panels,
    [ValidateRange(1,4320)][int]$Minutes = 1440,
    [ValidateRange(2,60)][int]$SampleSeconds = 30,
    [Parameter(Mandatory)][string]$OutputCsv
)
$ErrorActionPreference = 'Stop'
if (Test-Path $OutputCsv) { throw 'Choose a new CSV path for this measurement.' }
$hostProcess = Get-Process -Id $HostProcessId
if ($hostProcess.ProcessName -ne 'DynamicDesktopConsole') { throw 'Choose the running DynamicDesktopConsole host PID.' }
$started = $hostProcess.StartTime
$logical = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
$end = (Get-Date).AddMinutes($Minutes)
do {
    $liveHost = Get-Process -Id $HostProcessId
    if ($liveHost.StartTime -ne $started) { throw 'Original application process exited.' }
    $all = Get-CimInstance Win32_Process -Property ProcessId,ParentProcessId,Name
    $owned = [System.Collections.Generic.HashSet[uint32]]::new()
    [void]$owned.Add($HostProcessId)
    do {
        $count = $owned.Count
        foreach ($proc in $all) {
            if ($owned.Contains($proc.ParentProcessId) -and $proc.Name -eq 'msedgewebview2.exe') { [void]$owned.Add($proc.ProcessId) }
        }
    } while ($owned.Count -gt $count)
    $perf = @(Get-CimInstance Win32_PerfFormattedData_PerfProc_Process | Where-Object { $owned.Contains([uint32]$_.IDProcess) })
    $hostRow = $perf | Where-Object IDProcess -eq $HostProcessId
    if (!$hostRow) { throw 'Host performance counter unavailable.' }
    [pscustomobject]@{
        Utc = [DateTime]::UtcNow.ToString('o')
        Panels = $Panels
        LogicalProcessors = $logical
        SampleProcesses = $perf.Count
        HostPrivateWorkingSet = [long]$hostRow.WorkingSetPrivate
        TotalPrivateWorkingSet = ($perf | Measure-Object WorkingSetPrivate -Sum).Sum
        NormalizedCpuPercent = [math]::Round(($perf | Measure-Object PercentProcessorTime -Sum).Sum / $logical, 2)
    } | Export-Csv -NoTypeInformation -Append $OutputCsv
    Start-Sleep -Seconds $SampleSeconds
} while ((Get-Date) -lt $end)

