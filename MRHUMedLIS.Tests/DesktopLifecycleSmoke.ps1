param(
    [ValidateSet('All','SignOut','Administration','Registration','Report')][string]$Case = 'All',
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe')
)
# Native UI regression tests. Only this run's exact-ID fixtures and process are changed.
# Credentials stay in memory; no settings, screenshots, or reports are written.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
# BCrypt 4.2.0 ships its net48 assembly as BCrypt-Net-Next.dll, and that build is .NET Standard, so
# PowerShell 5.1 needs the facade DLLs from the cache before it will hash a fixture password.
foreach ($facade in @('System.Runtime.CompilerServices.Unsafe','System.Memory')) {
    $dependency = Get-ChildItem -Path (Join-Path $env:USERPROFILE ".nuget/packages/$($facade.ToLower())") -Recurse -Filter "$facade.dll" -ErrorAction SilentlyContinue | Where-Object FullName -match 'lib.net4' | Sort-Object FullName -Descending | Select-Object -First 1
    if (!$dependency) { throw "$facade is not restored in the NuGet cache." }
    Add-Type -Path $dependency.FullName
}
$bcryptDll = Get-ChildItem -Path (Join-Path $env:USERPROFILE '.nuget/packages/bcrypt.net-next') -Recurse -Include 'BCrypt.Net-Next.dll','BCrypt-Net-Next.dll' | Where-Object FullName -match 'bcrypt.net-next.+.lib.net48.' | Sort-Object FullName -Descending | Select-Object -First 1
if (!$bcryptDll) { throw 'BCrypt.Net-Next is not restored in the NuGet cache.' }
Add-Type -Path $bcryptDll.FullName
Add-Type -TypeDefinition @'
public static class LifecycleNative {
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr SendMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint x, uint y, uint data, System.UIntPtr extra);
}
'@
$fixture = 'lifecycle_' + [Guid]::NewGuid().ToString('N').Substring(0,16)
$password = 'Life!26-' + [Guid]::NewGuid().ToString('N')
$hash = [BCrypt.Net.BCrypt]::HashPassword($password,12)
$users = @{}
$process = $null
$lockProcess = $null
$failures = [Collections.Generic.List[string]]::new()
$entryId = $null
$fixturePdfs = [Collections.Generic.List[string]]::new()
$fixtureFolders = @()
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$dataDirectory = Join-Path ([IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')) ('MRHULifecycle_' + [Guid]::NewGuid().ToString('N'))
$ownsDirectory = $false
function Wait-For([scriptblock]$condition,[string]$description = 'desktop state',[int]$seconds = 20) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Check([bool]$condition,[string]$description) {
    if (!$condition) { $failures.Add($description); Write-Output "FAIL $description" }
    else { Write-Output "PASS $description" }
}
function Find-Id($id,$parent = $null) {
    if (!$parent) { $parent = [Windows.Automation.AutomationElement]::FromHandle($script:windowHandle) }
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$id))
}
function Find-Name($name,$parent = $null) {
    if (!$parent) { $parent = [Windows.Automation.AutomationElement]::FromHandle($script:windowHandle) }
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name))
}
function App-Windows {
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id))
}
function Use-Window($id) {
    $script:window = Wait-For {
        foreach ($candidate in (App-Windows)) { if (Find-Id $id $candidate) { return $candidate } }
    } "window containing $id"
    $script:windowHandle = [IntPtr]$window.Current.NativeWindowHandle
}
function Invoke-Id($id) {
    $control = Wait-For { $c=Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id"
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Invoke-Name($name) {
    (Wait-For { Find-Name $name } $name).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text($id,$value) {
    (Wait-For { Find-Id $id } $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Get-Text($id) { (Find-Id $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Ready {
    [void](Wait-For { $s=Find-Id 'AdminStatusText'; $s -and $s.Current.Name -eq 'Ready' } 'administrator ready')
}
function Start-App {
    $script:process = Start-Process -FilePath $AppPath -PassThru
    Use-Window 'LoginButton'
}
function Stop-App {
    if ($process) {
        $process.Refresh()
        # Only terminate the process launched here, including on a red race failure.
        if (!$process.HasExited) { Stop-Process -Id $process.Id; $process.WaitForExit() }
        $script:process = $null
    }
}
function Login-As($name) {
    Set-Text 'UsernameInput' $name
    (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Set-Text 'PasswordRevealInput' $password
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
    $captcha = ($texts | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Set-Text 'CaptchaInput' $captcha
    Invoke-Id 'LoginButton'
}
function Login-Superuser {
    # A Superuser is never taken to the laboratory page, so the sign in lands on the Dashboard window that holds the
    # accounts, which is the window its own sign out button belongs to.
    Login-As $users.super.Name
    Use-Window 'AdminSignOutButton'
    Ready
}
function Login-Staff {
    Login-As $users.staff.Name
    Use-Window 'SignOutButton'
}
function Show-RequestForm {
    # The laboratory page opens on its own dashboard, so bring the request form forward for the draft checks.
    [void](Wait-For {
        if (Find-Id 'PatientFirstNameInput') { return $true }
        try { (Find-Id 'RequestEntryTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() } catch { }
        Start-Sleep -Milliseconds 400
        return $false
    } 'request form forward' 30)
}
function Open-Laboratory {
    # Only an MLS reaches the laboratory page, so the draft and sign out cases run as staff. The administration switch
    # is not anchored here because a staff session is never offered that button at all.
    Login-Staff
    Show-RequestForm
    Set-Text 'PatientFirstNameInput' 'Unsaved Lifecycle Draft'
}
function Lock-User {
    if ((Invoke-SqliteScalar 'SELECT Id FROM Users WHERE Id=@id AND Username=@name;' @{id=$users.super.Id;name=$users.super.Name}) -ne $users.super.Id) {
        throw 'Fixture identity changed before lock.'
    }
    $script:lockProcess = Start-SqliteWriteLock
}
function Wait-Blocked($controlId) {
    [void](Wait-For {
        if (!$lockProcess -or $lockProcess.HasExited) { throw 'SQLite writer lock exited during the pending action.' }
        $control = Find-Id $controlId
        $control -and !$control.Current.IsEnabled
    } "pending $controlId while SQLite writer is held" 10)
}
function Unlock-User {
    if ($lockProcess) {
        try { Stop-SqliteWriteLock $lockProcess }
        finally { $script:lockProcess=$null }
    }
}
function Check-LabBusy($stage) {
    foreach ($id in 'SubmitEntryButton','ClearEntryButton','FormScrollViewer','SignOutButton') {
        $control = Wait-For { Find-Id $id } "$stage contains $id"
        Check (!$control.Current.IsEnabled) "$stage disables $id"
    }
    # A staff session is never offered the administration switch, so the stage can only be judged by it being absent or
    # sitting disabled; the Administration case proves the rank rule behind that.
    $switch = Find-Id 'AdministrationButton'
    Check (!$switch -or !$switch.Current.IsEnabled) "$stage leaves no live administration switch"
}
function Try-Close($stage) {
    $handle = $script:windowHandle
    if (!$handle -or ![LifecycleNative]::IsWindow($handle)) { throw "No live native window before close: $stage" }
    [void][LifecycleNative]::SendMessage($handle,0x10,[IntPtr]::Zero,[IntPtr]::Zero)
    [void]$process.WaitForInputIdle(5000)
    Check ([LifecycleNative]::IsWindow($handle)) "$stage blocks native WM_CLOSE"
}
function Check-SingleLogin($oldHandle) {
    Use-Window 'LoginButton'
    [void](Wait-For { ![LifecycleNative]::IsWindow($oldHandle) } 'source window closes on successful navigation')
    Check (@(App-Windows).Count -eq 1) 'successful return leaves exactly one login window'
}
function Registration-Form($name) {
    Invoke-Id 'CreateAccountLink'
    Use-Window 'RegisterButton'
    Set-Text 'UsernameInput' $name
    Set-Text 'FirstNameInput' 'Lifecycle'
    Set-Text 'LastNameInput' 'Fixture'
    Set-Text 'EmailInput' ($fixture+'_new@example.invalid')
    Set-Text 'PasswordInput' $password
    Set-Text 'ConfirmPasswordInput' $password
    (Find-Id 'RoleInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $role = Wait-For { Find-Name 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' } 'registration roles loaded'
    $role.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
}
try {
    # The titles this smoke reads are the ones the application was built with, and its fixtures are accounts, entries
    # and audit rows, so the run opens a disposable database of its own. A clinic that renamed its own name on the
    # vendor card would otherwise fail the title assertions, and an interrupted run would leave its fixtures behind in
    # the records the workstation keeps.
    if (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($AppPath)) -ErrorAction SilentlyContinue) {
        throw 'Another MRHUMedLIS instance is running and holds the single-instance lease. Close it before this smoke.'
    }
    if (Test-Path -LiteralPath $dataDirectory) { throw 'Unique temporary directory already exists.' }
    [void][IO.Directory]::CreateDirectory($dataDirectory)
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $databasePath = [IO.Path]::GetFullPath((Invoke-SqliteScalar "SELECT file FROM pragma_database_list WHERE name='main';"))
    if ([IO.Path]::GetDirectoryName($databasePath) -ine $dataDirectory) { throw 'Harness did not use the isolated database.' }
    Set-SmokePdfDirectory (Join-Path $dataDirectory 'reports')
    $runStarted = (Get-Date).ToUniversalTime()
    $id = Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Lifecycle','Fixture',@email,@hash,RoleId,'Active' FROM Roles WHERE RoleName='Superuser' RETURNING Id;
'@ @{name=$fixture+'_super';email=$fixture+'@example.invalid';hash=$hash}
    if (!$id) { throw 'Superuser role is not installed.' }
    $users.super = @{Id=[int]$id;Name=$fixture+'_super'}
    $staffId = Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Lifecycle','Scientist',@email,@hash,RoleId,'Active' FROM Roles
WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' RETURNING Id;
'@ @{name=$fixture+'_staff';email=$fixture+'-staff@example.invalid';hash=$hash}
    if (!$staffId) { throw 'Medical laboratory role is not installed.' }
    $users.staff = @{Id=[int]$staffId;Name=$fixture+'_staff'}
    $cases = if ($Case -eq 'All') { @('SignOut','Administration','Registration','Report') } else { @($Case) }
    foreach ($test in $cases) {
        try {
            Start-App
            switch ($test) {
                'SignOut' {
                    Open-Laboratory
                    $sourceHandle = [IntPtr]$window.Current.NativeWindowHandle
                    Lock-User
                    Invoke-Id 'SignOutButton'
                    Wait-Blocked 'SignOutButton'
                    Check-LabBusy 'pending sign out'
                    Try-Close 'pending sign out'
                    Unlock-User
                    Check-SingleLogin $sourceHandle
                    Check ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@id AND Action='Logout';" @{id=$users.staff.Id}) -eq 1) 'sign out writes exactly one logout audit'
                }
                'Administration' {
                    Open-Laboratory
                    # The switch is shown only to a Superuser and a Superuser is never taken to this page, so a staff
                    # session must not be offered the button at all. A collapsed control stays out of a control view
                    # search, which is the same thing the operator sees.
                    Check (!(Find-Id 'AdministrationButton')) 'a staff laboratory session is not offered the administration switch'
                    Check (@(App-Windows).Count -eq 1) 'the staff session keeps exactly one window'
                    Check ((Get-Text 'PatientFirstNameInput') -eq 'Unsaved Lifecycle Draft') 'the staff draft is untouched by the missing switch'
                }
                'Registration' {
                    Registration-Form $users.super.Name
                    $sourceHandle = [IntPtr]$window.Current.NativeWindowHandle
                    Check ($window.Current.Name -eq ('Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' Create Account')) 'registration window title is preserved'
                    # Username lookup is not blocked: exercise its error-dialog guard,
                    # then hold a writer for deterministic hash/create lifecycle coverage.
                    Invoke-Id 'RegisterButton'
                    [void](Wait-For { Find-Name 'That username is already taken. Please choose another one.' })
                    Check (!(Find-Id 'RegisterButton').Current.IsEnabled) 'username error dialog disables duplicate registration'
                    Check (!(Find-Id 'CancelButton').Current.IsEnabled) 'username error dialog retains registration guard'
                    Try-Close 'duplicate username registration'
                    if (![LifecycleNative]::IsWindow($sourceHandle)) { break }
                    Invoke-Name 'OK'
                    [void](Wait-For { (Find-Id 'RegisterButton').Current.IsEnabled -and (Find-Id 'CancelButton').Current.IsEnabled })
                    Set-Text 'UsernameInput' ($fixture+'_new')
                    Lock-User
                    Invoke-Id 'RegisterButton'
                    Wait-Blocked 'RegisterButton'
                    Check (!(Find-Id 'CancelButton').Current.IsEnabled) 'hash/create lifecycle disables Cancel'
                    Try-Close 'hash/create lifecycle'
                    Unlock-User
                    try { $newId = Wait-For { Invoke-SqliteScalar 'SELECT Id FROM Users WHERE Username=@name;' @{name=$fixture+'_new'} } 'registration committed' 30 }
                    catch {
                        $root=[Windows.Automation.AutomationElement]::FromHandle($windowHandle)
                        $texts=$root.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
                        throw "Registration did not commit; UI: $(($texts | ForEach-Object { $_.Current.Name }) -join ' | ')"
                    }
                    $users.registered = @{Id=[int]$newId;Name=$fixture+'_new'}
                    [void](Wait-For { Find-Name 'Approval required' } 'registration success/email outcome' 90)
                    Check ((Invoke-SqliteScalar 'SELECT AccountStatus FROM Users WHERE Id=@id AND Username=@name;' @{id=$newId;name=$fixture+'_new'}) -eq 'Pending') 'successful registration remains pending approval'
                    Invoke-Name 'OK'
                    Check-SingleLogin $sourceHandle
                    Check ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM Users WHERE Username=@name;' @{name=$fixture+'_new'}) -eq 1) 'registration created exactly one account'
                }
                'Report' {
                    Login-Superuser
                    $submission = [Guid]::NewGuid().ToString()
                    $entryId = Invoke-SqliteScalar @'
BEGIN IMMEDIATE;
INSERT INTO laboratoryrequest
(PatientId,PatientName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,FirstName,MiddleName,LastName,Suffix,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
SELECT 'PENDING-' || @submission,'Lifecycle Fixture','Test address','1990-01-02','Female','Single','TEST','2026-01-06 09:00:00','2026-01-06 13:45:00','Serum',@id,'Lifecycle','','Fixture','','LABCLCH',COALESCE(MAX(SerialNumber),0)+1,@submission,@payload
FROM laboratoryrequest WHERE LaboratoryCode='LABCLCH';
UPDATE laboratoryrequest SET PatientId='MRHU-' || LaboratoryCode || '-' || EntryId || '-' || printf('%05d',SerialNumber) WHERE SubmissionId=@submission;
COMMIT;
SELECT EntryId FROM laboratoryrequest WHERE SubmissionId=@submission;
'@ @{id=$id;submission=$submission;payload=('A'*64)}
                    $patient = Invoke-SqliteScalar 'SELECT PatientId FROM laboratoryrequest WHERE EntryId=@entry AND CreatedByUserId=@id;' @{entry=$entryId;id=$id}
                    $reportDate=Get-Date
                    $dailyPath=Join-Path (Join-Path (Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::MyDocuments)) 'MRHUMedLIS') $reportDate.ToString('MMMM yyyy',[Globalization.CultureInfo]::InvariantCulture)) $reportDate.ToString('MMddyyyy',[Globalization.CultureInfo]::InvariantCulture)
                    $reportPdf=Join-Path $dailyPath ($patient+'.pdf')
                    if (Test-Path -LiteralPath $reportPdf) { throw 'Unique fixture unexpectedly has an existing PDF; refusing to overwrite it.' }
                    $fixtureFolders = @($dailyPath, (Split-Path $dailyPath) | Where-Object { !(Test-Path -LiteralPath $_) })
                    $fixturePdfs.Add($reportPdf)
                    (Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle(); Ready
                    Set-Text 'LabSearchInput' $patient
                    Invoke-Id 'RefreshEntriesButton'; Ready
                    $row = Wait-For { Find-Name $patient (Find-Id 'LaboratoryEntriesList') }
                    $pattern = $null
                    while ($row -and !$row.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)) { $row=[Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($row) }
                    $pattern.Select()
                    Invoke-Id 'ReprintPdfButton'
                    Use-Window 'PrintReportButton'
                    $previewLoaded = $false
                    # The preview renders slowly on a cold database, and a request saved without signatories is asked
                    # about the VALIDATOR on the way, which holds the page busy until that prompt is answered.
                    $previewTimer = [Diagnostics.Stopwatch]::StartNew()
                    while ($previewTimer.Elapsed.TotalSeconds -lt 90) {
                        if (Find-Name 'Available VALIDATOR?') {
                            $decline = Find-Name 'No'
                            if ($decline) { try { $decline.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { } }
                        }
                        $print = Find-Id 'PrintReportButton'
                        if ($print -and $print.Current.IsEnabled) { $previewLoaded = $true; break }
                        Start-Sleep -Milliseconds 400
                    }
                    if (!$previewLoaded) { throw ("Report preview not ready: " + (Find-Id 'ReportStatusText').Current.Name) }
                    [void](Invoke-SqliteScalar "UPDATE Users SET AccountStatus='Inactive' WHERE Id=@id AND Username=@name;" @{id=$id;name=$users.super.Name})
                    $browser = Wait-For { Find-Id 'ReportBrowser' }
                    [void][LifecycleNative]::SetForegroundWindow($windowHandle)
                    $bounds=$browser.Current.BoundingRectangle
                    [Windows.Forms.Cursor]::Position=[Drawing.Point]::new([int]($bounds.X+$bounds.Width/2),[int]($bounds.Y+$bounds.Height/2))
                    [LifecycleNative]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
                    [LifecycleNative]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
                    $before=[Drawing.Bitmap]::new(240,200)
                    $graphics=[Drawing.Graphics]::FromImage($before)
                    try { $graphics.CopyFromScreen([int]$bounds.X,[int]$bounds.Y,0,0,$before.Size) }
                    finally { $graphics.Dispose() }
                    [Windows.Forms.SendKeys]::SendWait('^p')
                    $timer = [Diagnostics.Stopwatch]::StartNew()
                    $printUi = $null
                    do {
                        $printUi = Find-Name 'Print' (Find-Id 'ReportBrowser')
                        if (!$printUi) { $printUi = Find-Name 'Print preview' (Find-Id 'ReportBrowser') }
                    } while (!$printUi -and $timer.Elapsed.TotalSeconds -lt 4)
                    $after=[Drawing.Bitmap]::new(240,200)
                    $graphics=[Drawing.Graphics]::FromImage($after)
                    try { $graphics.CopyFromScreen([int]$bounds.X,[int]$bounds.Y,0,0,$after.Size) }
                    finally { $graphics.Dispose() }
                    $changed=0; $samples=0
                    try {
                        for ($x=0; $x -lt 240; $x+=10) { for ($y=0; $y -lt 200; $y+=10) {
                            $a=$before.GetPixel($x,$y); $b=$after.GetPixel($x,$y)
                            if ([Math]::Abs($a.R-$b.R)+[Math]::Abs($a.G-$b.G)+[Math]::Abs($a.B-$b.B) -gt 80) { $changed++ }
                            $samples++
                        } }
                    } finally { $before.Dispose(); $after.Dispose() }
                    Check ($changed/$samples -lt 0.15) 'Ctrl+P cannot replace the saved report with an unaudited browser print overlay'
                    Check (!$printUi) 'Ctrl+P cannot open browser-native print UI after account revocation'
                    if ($printUi) { break }
                    Invoke-Id 'PrintReportButton'
                    try { [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -eq 'An active Medical Laboratory Scientist(MLS)/Medical Technologist(MT) or administrator account is required.' } 'authorized print handler rejects revoked account') }
                    catch {
                        $texts=$window.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
                        throw "$($_.Exception.Message); window open: $([LifecycleNative]::IsWindow($windowHandle)); UI: $(($texts | ForEach-Object { $_.Current.AutomationId + '=' + $_.Current.Name }) -join ' | ')"
                    }
                    Check ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@id AND EntryId=@entry AND Action='Print dialog opened';" @{id=$id;entry=$entryId}) -eq 0) 'revoked printing does not open/audit a print dialog'
                }
            }
        } catch { $failures.Add("${test}: $($_.Exception.Message)"); Write-Output "FAIL ${test}: $($_.Exception.Message)" }
        finally {
            Unlock-User
            Stop-App
            [void](Invoke-SqliteScalar "UPDATE Users SET AccountStatus='Active' WHERE Id=@id AND Username=@name;" @{id=$id;name=$users.super.Name})
            [void](Invoke-SqliteScalar "UPDATE Users SET AccountStatus='Active' WHERE Id=@id AND Username=@name;" @{id=$users.staff.Id;name=$users.staff.Name})
            # Signing out keeps the unfinished form as a draft, and the next sign in is asked about it before the page can
            # be brought forward, so every case has to start without one.
            [void](Invoke-SqliteScalar 'DELETE FROM AccountEntryDraft WHERE UserId=@id;' @{id=$users.staff.Id})
        }
    }
} finally {
    Unlock-User
    Stop-App
    foreach ($file in $fixturePdfs) { if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file } }
    foreach ($folder in $fixtureFolders) { if ((Test-Path -LiteralPath $folder) -and !(Get-ChildItem -LiteralPath $folder -Force)) { Remove-Item -LiteralPath $folder } }
    # Capture an account committed just before a timeout, without prefix-based deletion.
    $newId = Invoke-SqliteScalar 'SELECT Id FROM Users WHERE Username=@name;' @{name=$fixture+'_new'}
    if ($newId) { $users.registered=@{Id=[int]$newId;Name=$fixture+'_new'} }
    foreach ($user in $users.Values) {
        if ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM Users WHERE Id=@id AND Username=@name;' @{id=$user.Id;name=$user.Name}) -ne 1) {
            throw 'Fixture identity changed; refusing cleanup.'
        }
        [void](Invoke-SqliteScalar @'
BEGIN IMMEDIATE;
DELETE FROM PasswordResetRequests WHERE UserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM ActivityLog WHERE (ActorUserId=@id OR TargetUserId=@id) AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM laboratoryrequest WHERE CreatedByUserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM LaboratoryRequestSerial WHERE CreatedByUserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM Users WHERE Id=@id AND Username=@name;
COMMIT;
'@ @{id=$user.Id;name=$user.Name})
    }
    # The WinUI host can hand a window to a second process, so any instance of this exact build that started after this
    # run began is stopped too. Nothing older, and no window the operator had already opened, is touched.
    if ($runStarted) {
        foreach ($orphan in (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($AppPath)) -ErrorAction SilentlyContinue)) {
            if ($orphan.StartTime -lt $runStarted) { continue }
            if ((Get-CimInstance Win32_Process -Filter "ProcessId=$($orphan.Id)").ExecutablePath -ne $AppPath) { continue }
            Stop-Process -Id $orphan.Id -ErrorAction SilentlyContinue
        }
    }
    if ($ownsDirectory -and (Test-Path -LiteralPath $dataDirectory)) {
        # Every account, entry, draft and audit row this run wrote leaves with the database file and its key.
        Remove-Item -LiteralPath $dataDirectory -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $dataDirectory) { Write-Output "CLEANUP_INCOMPLETE $dataDirectory" }
        else { Write-Output 'CLEANUP isolated database and its protected key removed' }
    }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
}
if ($failures.Count) { throw "$($failures.Count) lifecycle regression assertion(s) failed: $($failures -join '; ')" }
Write-Output 'PASS desktop lifecycle smoke; exact-ID fixtures removed.'
