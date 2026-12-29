param(
    [string]$AppPath
)
# A laboratory that moves to a new desktop copies the release folder over and finds the login page empty: its patients
# are still sitting in the predecessor program's folder. This smoke builds that situation under %TEMP% -- a fake
# predecessor database holding a patient that exists nowhere else, beside a workstation folder that has nothing of its
# own -- and drives the button. It checks the offer appears only while there is nothing to displace, that the same
# Windows account is not asked for a password, that a password that does not fit leaves both folders alone, and that
# the predecessor folder is never written to. Only this run's own folders and processes are touched.
$ErrorActionPreference = 'Stop'
# Captured before the shared helper points the predecessor search at an empty folder, so the run restores what was
# really set on the machine it started from.
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$originalLegacyDirectory = $env:MRHUMEDLIS_LEGACY_DATA_DIRECTORY
if (!$AppPath) { $AppPath = Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe' }
$AppPath = [IO.Path]::GetFullPath($AppPath)
if (!(Test-Path -LiteralPath $AppPath -PathType Leaf)) { throw "Build the app before running this smoke. Missing: $AppPath" }
if (@(Get-Process MRHUMedLIS.App -ErrorAction SilentlyContinue).Count) {
    throw 'Refusing to run while MRHUMedLIS is open: that instance holds the workstation lease.'
}
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
# The predecessor database is built and read back through the console harness, which boots the same AppConfig the
# launched application does, so what the takeover leaves behind is judged on the file rather than on the dialog.
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')

$deployFolder = Split-Path $AppPath
$settings = Get-Content -LiteralPath (Join-Path $deployFolder 'appsettings.json') -Raw | ConvertFrom-Json
$keyName = $settings.Database.KeyFile
$databaseName = (($settings.ConnectionStrings.Default -split ';') | Where-Object { $_ -match '^\s*Data Source\s*=' } | Select-Object -First 1) -replace '^\s*Data Source\s*=', ''
if (!$keyName -or !$databaseName) { throw 'appsettings.json beside the built app must name Database.KeyFile and a Data Source.' }
$legacyDatabaseName = 'MSHCMedLIS.db'

$runId = [Guid]::NewGuid().ToString('N')
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
$work = Join-Path $tempRoot ('MRHULegacyImport_' + $runId)
$legacyDirectory = Join-Path $work 'MSHCMedLIS'
$emptyDirectory = Join-Path $work 'WorkstationWithoutRecords'
$busyDirectory = Join-Path $work 'WorkstationWithRecords'
$freshDirectory = Join-Path $work 'WorkstationWithNoKey'
$legacyDatabase = Join-Path $legacyDirectory $legacyDatabaseName
$legacyKey = Join-Path $legacyDirectory $keyName
$legacySecret = 'SmokeLegacy-' + $runId
$ownSecret = 'SmokeOwn-' + $runId
$process = $null
$failures = [Collections.Generic.List[string]]::new()

function Assert([bool]$condition, [string]$description) {
    if ($condition) { Write-Output "PASS $description" }
    else { $failures.Add($description); Write-Output "FAIL $description" }
}
function Wait-For([scriptblock]$condition, [string]$description, [int]$seconds = 60) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = $null; try { $result = & $condition } catch { $result = $null } } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Get-Windows([int]$targetPid) {
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $targetPid))
}
# Panels shown after the window opened, and everything inside a ContentDialog, are published only through the raw view.
function Get-AllNodes {
    $all = New-Object System.Collections.Generic.List[object]
    if (!$process) { return $all }
    foreach ($window in @(Get-Windows $process.Id)) {
        $stack = New-Object System.Collections.Stack
        $stack.Push($window)
        while ($stack.Count -gt 0) {
            $node = $stack.Pop()
            $all.Add($node)
            $walker = [Windows.Automation.TreeWalker]::RawViewWalker
            try { $child = $walker.GetFirstChild($node) } catch { $child = $null }
            while ($null -ne $child) {
                $all.Add($child)
                $stack.Push($child)
                try { $child = $walker.GetNextSibling($child) } catch { $child = $null }
            }
        }
    }
    return $all
}
function Find-Raw([string]$automationId) {
    foreach ($node in @(Get-AllNodes)) { try { if ($node.Current.AutomationId -eq $automationId) { return $node } } catch {} }
    return $null
}
function Test-Shown([string]$automationId) {
    $node = Find-Raw $automationId
    if (!$node) { return $false }
    try { return !$node.Current.IsOffscreen } catch { return $false }
}
function Read-Text([string]$automationId) {
    $node = Find-Raw $automationId
    if (!$node) { return '' }
    try { return $node.Current.Name } catch { return '' }
}
function Test-WindowTitle([string]$title) {
    foreach ($node in @(Get-AllNodes)) { try { if ($node.Current.Name -eq $title) { return $true } } catch {} }
    return $false
}
function Press([string]$automationId) {
    $control = Wait-For {
        $node = Find-Raw $automationId
        if (!$node) { return $null }
        # The login page is a scroll area and its lower buttons sit past the fold on a short window.
        if ($node.Current.IsOffscreen) { Scroll-LoginPage | Out-Null }
        if ($node.Current.IsEnabled -and !$node.Current.IsOffscreen) { $node }
    } "enabled $automationId"
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Scroll-LoginPage {
    foreach ($node in @(Get-AllNodes)) {
        try {
            $pattern = $node.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
            if ($pattern.Current.VerticallyScrollable) { $pattern.SetScrollPercent(-1, 100); return $true }
        } catch {}
    }
    return $false
}
function Test-ShownWithin([string]$automationId, [int]$seconds = 20) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $seconds) { if (Test-Shown $automationId) { return $true }; Start-Sleep -Milliseconds 200 }
    return Test-Shown $automationId
}
# The login page writes the offer it made and the reason against it into the launch record of the folder it opened, so
# a run that does not see the offer reads that out instead of leaving the next person to reproduce the race blind.
function Test-Offered([string]$directory, [int]$seconds = 25) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $seconds) {
        if (Test-Shown 'LegacyImportButton') { return $true }
        Start-Sleep -Milliseconds 250
    }
    $diary = Join-Path $directory 'crash.log'
    if (Test-Path -LiteralPath $diary) {
        Get-Content -LiteralPath $diary -Tail 8 | ForEach-Object { Write-Output "DIARY $_" }
    }
    return Test-Shown 'LegacyImportButton'
}
function Press-Button([string]$name) {
    $control = Wait-For {
        foreach ($node in @(Get-AllNodes)) {
            try { if ($node.Current.Name -eq $name -and $node.Current.ControlType -eq [Windows.Automation.ControlType]::Button) { return $node } } catch {}
        }
        return $null
    } "button $name"
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text([string]$automationId, [string]$value) {
    $control = Wait-For { $node = Find-Raw $automationId; if ($node -and !$node.Current.IsOffscreen) { $node } } "input $automationId"
    $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Start-App([string]$directory) {
    $env:MRHUMEDLIS_DATA_DIRECTORY = $directory
    $script:process = Start-Process $AppPath -PassThru
    [void](Wait-For { Find-Raw 'UsernameInput' } 'login page' 90)
}
function Stop-App {
    if ($script:process -and !$script:process.HasExited) { $script:process.Kill(); $script:process.WaitForExit() }
    $script:process = $null
}
function File-Hash([string]$path) { return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function New-Folder([string]$path) { [void](New-Item -ItemType Directory -Path $path -Force); return $path }
# A workstation folder is made the way a deployment makes one: a protected key of its own and the seeded schema the
# first program run builds against it.
function New-Workstation([string]$directory, [string]$secret) {
    New-Folder $directory | Out-Null
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password (ConvertTo-SecureString $secret -AsPlainText -Force) -DataDirectory $directory | Out-Null
    $env:MRHUMEDLIS_DATA_DIRECTORY = $directory
    [void](Invoke-SqliteScalar 'SELECT COUNT(*) FROM Users;')
}
function Add-Request([string]$patientId, [int]$serial) {
    $creator = [int](Invoke-SqliteScalar "SELECT Id FROM Users WHERE Username = 'mrhu.superuser';")
    [void](Invoke-SqliteScalar @'
INSERT INTO laboratoryrequest(PatientId,PatientName,FirstName,LastName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
VALUES(@patient,@patient,'Legacy','Patient','Test address','1990-01-02','Female','Single','TEST-PHY','2026-10-01 09:00:00','2026-10-01 12:00:00','Serum',@creator,'LABCLCH',@serial,@submission,@hash) RETURNING EntryId;
'@ @{patient=$patientId; creator=$creator; serial=$serial; submission=[Guid]::NewGuid().ToString(); hash=('A' * 64)})
}
function Count-Patient([string]$patientId) {
    [int](Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE PatientId = @patient;' @{patient=$patientId})
}

try {
    # The predecessor folder: the program's own name for its database, with patients that no other folder holds.
    New-Workstation $legacyDirectory $legacySecret
    $firstPatient = 'LEGACY-' + $runId.Substring(0, 8) + '-1'
    $secondPatient = 'LEGACY-' + $runId.Substring(0, 8) + '-2'
    Add-Request $firstPatient 700001 | Out-Null
    Add-Request $secondPatient 700002 | Out-Null
    [void](Invoke-SqliteScalar "INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES ('LegacyImportSmoke', 'carried-over');" @{})
    # The file is renamed, not copied, because that is the name the previous program wrote it under.
    Move-Item -LiteralPath (Join-Path $legacyDirectory $databaseName) -Destination $legacyDatabase
    foreach ($suffix in @('-wal', '-shm')) {
        if (Test-Path -LiteralPath (Join-Path $legacyDirectory ($databaseName + $suffix))) {
            Move-Item -LiteralPath (Join-Path $legacyDirectory ($databaseName + $suffix)) -Destination ($legacyDatabase + $suffix)
        }
    }
    Assert ((Test-Path -LiteralPath $legacyDatabase) -and (Test-Path -LiteralPath $legacyKey)) 'the predecessor folder holds a database and a key of its own'
    $legacyDatabaseHash = File-Hash $legacyDatabase
    $legacyKeyHash = File-Hash $legacyKey

    New-Workstation $emptyDirectory $ownSecret
    New-Workstation $busyDirectory $ownSecret
    $ownPatient = 'OWN-' + $runId.Substring(0, 8)
    $env:MRHUMEDLIS_DATA_DIRECTORY = $busyDirectory
    Add-Request $ownPatient 710001 | Out-Null
    New-Folder $freshDirectory | Out-Null
    $env:MRHUMEDLIS_LEGACY_DATA_DIRECTORY = $legacyDirectory

    # One: a workstation with an empty database of its own is offered the previous records, without being asked for a
    # password, because this Windows account can already read the key the old records carry.
    Start-App $emptyDirectory
    Assert (Test-Offered $emptyDirectory) 'a workstation with no records of its own is offered the previous ones'
    Assert ((Read-Text 'LegacyImportHintText') -like '*previous program*') 'the offer says whose records are waiting'
    Press 'LegacyImportButton'
    Assert (Test-Shown 'LegacyImportStatusText') 'the takeover dialog opens'
    Assert ((Read-Text 'LegacyImportNoticeText') -like "*$legacyDatabase*") 'the dialog names the records it found and will copy'
    Assert (!(Test-Shown 'LegacyImportPasswordInput')) 'the account that owns the old key is not asked for its password'
    Assert (!(Test-Shown 'LegacyImportSetUpInsteadButton')) 'a workstation that reads its own key is not offered an empty register instead'
    Press-Button 'Cancel'
    [void](Wait-For { !(Test-Shown 'LegacyImportStatusText') } 'dialog closed by Cancel')
    Assert (!(Test-Path -LiteralPath (Join-Path $emptyDirectory 'legacy-records-imported.txt'))) 'cancelling the takeover imports nothing'
    Press 'LegacyImportButton'
    Press-Button 'Bring them in'
    # The marker is written only after the copy opened, moved into place and booted against, so it is the proof the
    # takeover really happened rather than only the dialog that says so.
    [void](Wait-For { Test-Path -LiteralPath (Join-Path $emptyDirectory 'legacy-records-imported.txt') } 'records copied in' 120)
    Assert (Test-WindowTitle 'The previous records are ready') 'the login page reports the records it brought in'
    Write-Output 'PASS the previous records are copied into this workstation and opened'
    Press-Button 'OK'
    [void](Wait-For { !(Test-Shown 'LegacyImportButton') } 'offer gone after the takeover')
    Assert (!(Test-Shown 'SetUpComputerButton')) 'a workstation that reads its records is offered no setup button'
    Stop-App
    Assert ((File-Hash $legacyDatabase) -eq $legacyDatabaseHash) 'the previous program keeps its own database file untouched'
    Assert ((File-Hash $legacyKey) -eq $legacyKeyHash) 'the previous program keeps its own key untouched'
    $env:MRHUMEDLIS_DATA_DIRECTORY = $emptyDirectory
    Assert ((Count-Patient $firstPatient) -eq 1) 'a patient of the previous program is in the database this workstation opens'
    Assert (([int](Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest;')) -eq 2) 'both requests of the previous program came over'
    Assert (([int](Invoke-SqliteScalar "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = 'LegacyImportSmoke';")) -eq 1) 'the settings of the previous program came with its records'
    Assert (([int](Invoke-SqliteScalar "SELECT COUNT(*) FROM laboratoryrequest WHERE PatientId = @patient;" @{patient=$ownPatient})) -eq 0) 'the records this workstation had are replaced rather than quietly kept'
    Assert (@(Get-ChildItem -LiteralPath $emptyDirectory -Filter ($databaseName + '.replaced-*')).Count -eq 1) 'the database this workstation displaced is kept beside the new one'
    Assert (Test-Path -LiteralPath (Join-Path $emptyDirectory 'legacy-records-imported.txt')) 'the takeover records itself so it is not repeated'
    Assert (!(Test-Path -LiteralPath (Join-Path $emptyDirectory ($databaseName + '.importing')))) 'the takeover leaves no half-copied file behind'

    # Two: the takeover is a one-time move. A second run must not offer to replace work done since the first.
    Start-App $emptyDirectory
    Assert (Test-ShownWithin 'UsernameInput') 'sign-in is ready on the records that were brought in'
    Start-Sleep -Milliseconds 1500
    Assert (!(Test-Shown 'LegacyImportButton')) 'the previous records are not offered a second time'
    Stop-App

    # Three: a workstation that has requests of its own is refused, because the copy replaces instead of merging.
    Start-App $busyDirectory
    Start-Sleep -Milliseconds 1500
    Assert (!(Test-Shown 'LegacyImportButton')) 'a workstation that already has requests is offered no takeover'
    Assert (Test-Shown 'UsernameInput') 'its own login page is untouched by the refusal'
    Stop-App
    $env:MRHUMEDLIS_DATA_DIRECTORY = $busyDirectory
    Assert ((Count-Patient $ownPatient) -eq 1) 'the request this workstation registered itself survives the refusal'

    # Four: a predecessor key this account cannot read (the folder was copied from another machine) has to be opened by
    # password, and a wrong one must cost nothing in either folder.
    $foreign = New-Object byte[] 96
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($foreign)
    [IO.File]::WriteAllBytes($legacyKey, $foreign)
    Start-App $freshDirectory
    Assert (Test-Offered $freshDirectory) 'a computer with no database of its own is offered the previous records'
    Assert (!(Test-Shown 'SetUpComputerButton')) 'the takeover page does not stack a second panel under the offer'
    Press 'LegacyImportButton'
    Assert (Test-Shown 'LegacyImportPasswordInput') 'a key this account cannot read is answered by asking for the password'
    Assert (Test-ShownWithin 'LegacyImportSetUpInsteadButton') 'the takeover dialog keeps starting an empty register reachable'
    Set-Text 'LegacyImportPasswordInput' ('Wrong-' + $runId)
    Press-Button 'Bring them in'
    [void](Wait-For { (Read-Text 'LegacyImportStatusText') -like '*different password*' } 'wrong password refused')
    Write-Output 'PASS a password that cannot open the previous records is refused with its reason'
    Press-Button 'Cancel'
    [void](Wait-For { !(Test-Shown 'LegacyImportStatusText') } 'dialog closed after the refusal')
    Stop-App
    Assert (@(Get-ChildItem -LiteralPath $freshDirectory -Filter ($databaseName + '*')).Count -eq 0) 'the refused takeover leaves no database or copy in this workstation folder'
    Assert ((File-Hash $legacyDatabase) -eq $legacyDatabaseHash) 'the refused takeover leaves the previous records byte-for-byte identical'

    Start-App $freshDirectory
    Press 'LegacyImportButton'
    Press-Button 'Set up this computer with no previous records'
    [void](Wait-For { Test-Shown 'WorkstationSetupStatusText' } 'the takeover dialog hands a keyless computer to the setup dialog')
    Write-Output 'PASS starting an empty register is reachable from the takeover itself'
    Press-Button 'Cancel'
    [void](Wait-For { !(Test-Shown 'WorkstationSetupStatusText') } 'setup dialog closed by Cancel')
    Assert (Test-Shown 'LegacyImportButton') 'the takeover offer stands after the empty register is declined'
    Assert (!(Test-Path -LiteralPath (Join-Path $freshDirectory $keyName))) 'declining the takeover writes no key of its own'
    Press 'LegacyImportButton'
    Set-Text 'LegacyImportPasswordInput' $legacySecret
    Press-Button 'Bring them in'
    [void](Wait-For { Test-WindowTitle 'The previous records are ready' } 'takeover by typed password' 90)
    Press-Button 'OK'
    [void](Wait-For { !(Test-Shown 'LegacyImportButton') } 'offer gone after the takeover by password')
    Stop-App
    Assert (Test-Path -LiteralPath (Join-Path $freshDirectory $keyName)) 'the typed password is sealed to this Windows account'
    $env:MRHUMEDLIS_DATA_DIRECTORY = $freshDirectory
    Assert ((Count-Patient $secondPatient) -eq 1) 'the records opened with the typed password are the ones of the previous program'
    Start-App $freshDirectory
    Assert ((Test-Shown 'UsernameInput') -and !(Test-Shown 'SetUpComputerButton')) 'a computer taken over by password needs no further setup'
    Stop-App
}
catch {
    $failures.Add($_.Exception.Message)
    Write-Output "FAIL $($_.Exception.Message)"
}
finally {
    Stop-App
    Get-CimInstance Win32_Process -Filter "Name = 'msedgewebview2.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($runId) } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { try { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop } catch { Start-Sleep -Milliseconds 500 } }
    while ((Test-Path -LiteralPath $work) -and $timer.Elapsed.TotalSeconds -lt 10)
    if (Test-Path -LiteralPath $work) { Write-Output "CLEANUP_INCOMPLETE $work" }
    else { Write-Output 'CLEANUP predecessor folder, workstation folders and this run folder removed' }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
    $env:MRHUMEDLIS_LEGACY_DATA_DIRECTORY = $originalLegacyDirectory
}
if ($failures.Count) { throw "$($failures.Count) legacy import assertion(s) failed: $($failures -join '; ')" }
Write-Output 'LEGACY IMPORT SMOKE PASSED'
