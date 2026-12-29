param(
    [string]$AppPath
)
# A desktop that arrives without a database key must be set up from the login page, because the scripts the
# deployment used to require are not something an operator at the clinic can find or run. This smoke starts the
# built app against a disposable folder that holds no key at all, and drives the button: it checks the offer and
# its wording for both the missing-key case and a key copied from another Windows account, that a refusal leaves
# the folder exactly as it was, and that the accepted password produces an encrypted database the app can reopen.
# Only this run's own folder and process are touched.
$ErrorActionPreference = 'Stop'
if (!$AppPath) { $AppPath = Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe' }
$AppPath = [IO.Path]::GetFullPath($AppPath)
if (!(Test-Path -LiteralPath $AppPath -PathType Leaf)) { throw "Build the app before running this smoke. Missing: $AppPath" }
if (@(Get-Process MRHUMedLIS.App -ErrorAction SilentlyContinue).Count) {
    throw 'Refusing to run while MRHUMedLIS is open: that instance holds the workstation lease.'
}
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
# The sentinel rows are written and read through the console harness, which opens the same SQLCipher database the
# launched app does, so this smoke can prove what the setup path leaves behind instead of only what it reports.
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')

$deployFolder = Split-Path $AppPath
$settings = Get-Content -LiteralPath (Join-Path $deployFolder 'appsettings.json') -Raw | ConvertFrom-Json
$keyName = $settings.Database.KeyFile
$databaseName = (($settings.ConnectionStrings.Default -split ';') | Where-Object { $_ -match '^\s*Data Source\s*=' } | Select-Object -First 1) -replace '^\s*Data Source\s*=', ''
if (!$keyName -or !$databaseName) { throw 'appsettings.json beside the built app must name Database.KeyFile and a Data Source.' }

$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$runId = [Guid]::NewGuid().ToString('N')
$dataDirectory = Join-Path ([IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')) ('MRHUWorkstationSetup_' + $runId)
$env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
New-Item -ItemType Directory -Path $dataDirectory -Force | Out-Null
$keyPath = Join-Path $dataDirectory $keyName
$databasePath = Join-Path $dataDirectory $databaseName
$first = 'SmokeSetup-' + $runId
$other = 'SmokeOther-' + $runId
$process = $null
$failures = [Collections.Generic.List[string]]::new()

function Assert([bool]$condition, [string]$description) {
    if ($condition) { Write-Output "PASS $description" }
    else { $failures.Add($description); Write-Output "FAIL $description" }
}
function Wait-For([scriptblock]$condition, [string]$description, [int]$seconds = 45) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = $null; try { $result = & $condition } catch { $result = $null } } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Get-Windows([int]$targetPid) {
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $targetPid))
}
# Controls that appear after the window opened, including one leaving Visibility=Collapsed and everything inside a
# ContentDialog, are published only through the raw view, so every lookup walks it.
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
function Press([string]$automationId) {
    $control = Wait-For { $node = Find-Raw $automationId; if ($node -and $node.Current.IsEnabled -and !$node.Current.IsOffscreen) { $node } } "enabled $automationId"
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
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
    $control = Wait-For { Find-Raw $automationId } "input $automationId"
    $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Start-App {
    $script:process = Start-Process $AppPath -PassThru
    [void](Wait-For { Find-Raw 'UsernameInput' } 'login page' 90)
}
function Stop-App {
    if ($script:process -and !$script:process.HasExited) { $script:process.Kill(); $script:process.WaitForExit() }
    $script:process = $null
}
function Has-Key { return Test-Path -LiteralPath $keyPath }
function File-Hash([string]$path) { return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }

try {
    Start-App
    Assert ((Read-Text 'SetUpComputerHintText') -like '*no database key of its own yet*') 'the login page names the missing key'
    Assert (Test-Shown 'SetUpComputerButton') 'a computer with no key is offered the setup button'

    Press 'SetUpComputerButton'
    Assert (Test-Shown 'WorkstationKeyPasswordInput') 'the dialog asks for the database password of this computer'
    Press-Button 'Cancel'
    [void](Wait-For { !(Test-Shown 'WorkstationKeyPasswordInput') } 'dialog closed by Cancel')
    Assert (-not (Has-Key)) 'cancelling writes no key'

    Press 'SetUpComputerButton'
    Set-Text 'WorkstationKeyPasswordInput' $first
    Set-Text 'WorkstationKeyConfirmInput' $other
    Press-Button 'Create the key'
    [void](Wait-For { (Read-Text 'WorkstationSetupStatusText') -eq 'The two passwords do not match.' } 'mismatch refused')
    Write-Output 'PASS a confirmation that disagrees is refused and the key stays unwritten'
    Assert (-not (Has-Key)) 'a refused attempt writes no key'

    Set-Text 'WorkstationKeyConfirmInput' $first
    Press-Button 'Create the key'
    # The accepted password also builds the schema and seeds the accounts, which is slower than the file alone.
    [void](Wait-For { (Has-Key) -and (Test-Path -LiteralPath $databasePath) } 'key and database created')
    Press-Button 'OK'
    [void](Wait-For { (Test-Shown 'UsernameInput') -and !(Test-Shown 'SetUpComputerButton') } 'login page after setup')
    Write-Output 'PASS the accepted password creates the key, seeds the database and returns to sign-in'
    Stop-App
    $header = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($databasePath)[0..15])
    Assert ($header -notlike 'SQLite format 3*') 'the database the setup wrote is encrypted'

    # Records that exist before a workstation loses its key must survive both the refused attempt and the recovery, so
    # the run stores rows of its own and hashes the file: setting up a computer may only ever touch the key.
    $sentinel = 'smoke-setup-' + $runId
    Invoke-SqliteScalar "INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES ('WorkstationSetupSmoke', @value) ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;" @{ value = $sentinel } | Out-Null
    $usersBefore = Invoke-SqliteScalar 'SELECT COUNT(*) FROM Users;'
    $requestsBefore = Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest;'

    Start-App
    Assert ((Has-Key) -and !(Test-Shown 'SetUpComputerButton')) 'a computer that reads its own key is offered no setup button'
    Assert (Test-Shown 'UsernameInput') 'the sign-in fields are ready on that relaunch'
    Stop-App

    # A key copied from another Windows account is present but unreadable, which is the deployment accident this
    # button exists for, so the wording must ask for the original password instead of a new one.
    $foreign = New-Object byte[] 96
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($foreign)
    $databaseHash = File-Hash $databasePath
    [IO.File]::WriteAllBytes($keyPath, $foreign)
    Start-App
    Assert ((Read-Text 'SetUpComputerHintText') -like '*sealed by another Windows account*') 'an unreadable key is described as protected elsewhere'
    Press 'SetUpComputerButton'
    Set-Text 'WorkstationKeyPasswordInput' $other
    Set-Text 'WorkstationKeyConfirmInput' $other
    Press-Button 'Create the key'
    [void](Wait-For { (Read-Text 'WorkstationSetupStatusText') -like '*encrypted with a different password*' } 'wrong password refused')
    Write-Output 'PASS a password that cannot open the stored records is refused with its reason'
    $kept = [IO.File]::ReadAllBytes($keyPath)
    Assert (($kept.Length -eq $foreign.Length) -and (@(Compare-Object $kept $foreign -SyncWindow 0).Count -eq 0)) 'the refused attempt puts the original key file back'
    Assert (!(Test-Path -LiteralPath ($keyPath + '.unusable'))) 'the failed attempt leaves no second key file behind'

    Press-Button 'Cancel'
    [void](Wait-For { !(Test-Shown 'WorkstationKeyPasswordInput') } 'dialog closed after the refusal')
    Stop-App
    Assert ((File-Hash $databasePath) -eq $databaseHash) 'the refused attempt leaves the stored records byte-for-byte identical'

    Start-App
    Press 'SetUpComputerButton'
    Set-Text 'WorkstationKeyPasswordInput' $first
    Set-Text 'WorkstationKeyConfirmInput' $first
    Press-Button 'Create the key'
    [void](Wait-For { (Has-Key) -and ((Read-Text 'WorkstationSetupStatusText') -eq '') } 'records reopened')
    Press-Button 'OK'
    [void](Wait-For { !(Test-Shown 'SetUpComputerButton') } 'offer gone after recovery')
    Write-Output 'PASS the records copied onto this computer open again with the password they were made with'
    Assert (!(Test-Path -LiteralPath ($keyPath + '.unusable'))) 'a successful setup removes the key it replaced'
    Stop-App
    $keptSentinel = Invoke-SqliteScalar "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = 'WorkstationSetupSmoke';"
    Assert ($keptSentinel -eq $sentinel) 'the record written before the key was lost still reads back afterwards'
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM Users;') -eq $usersBefore) 'the recovery adds and removes no account row'
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest;') -eq $requestsBefore) 'the recovery adds and removes no laboratory request row'
}
catch {
    $failures.Add($_.Exception.Message)
    Write-Output "FAIL $($_.Exception.Message)"
}
finally {
    Stop-App
    # The WebView2 host of this run, if the page started one, outlives the app briefly and keeps the folder locked.
    Get-CimInstance Win32_Process -Filter "Name = 'msedgewebview2.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($runId) } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { try { Remove-Item -LiteralPath $dataDirectory -Recurse -Force -ErrorAction Stop } catch { Start-Sleep -Milliseconds 500 } }
    while ((Test-Path -LiteralPath $dataDirectory) -and $timer.Elapsed.TotalSeconds -lt 10)
    if (Test-Path -LiteralPath $dataDirectory) { Write-Output "CLEANUP_INCOMPLETE $dataDirectory" }
    else { Write-Output 'CLEANUP isolated database, its key and this run folder removed' }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
}
if ($failures.Count) { throw "$($failures.Count) workstation setup assertion(s) failed: $($failures -join '; ')" }
Write-Output 'WORKSTATION SETUP SMOKE PASSED'
