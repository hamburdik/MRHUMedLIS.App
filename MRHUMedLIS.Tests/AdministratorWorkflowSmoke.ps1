param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
if (!(Test-Path $OutputDirectory -PathType Container)) { throw 'Output directory must exist.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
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
Add-Type -TypeDefinition 'public static class AdminFrameSync { [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush(); }'
$fixture = 'adminui_' + [Guid]::NewGuid().ToString('N').Substring(0,16)
$password = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
$newPassword = 'New!26-' + [Guid]::NewGuid().ToString('N')
$hash = [BCrypt.Net.BCrypt]::HashPassword($password, 12)
$users = @{}
$entryId = $null
$process = $null
$fixturePdfs = [Collections.Generic.List[string]]::new()
$fixtureFolders = @()
$exitFailure = $null
function Wait-For([scriptblock]$condition, [string]$description = 'desktop state') {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt 30)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Find-Id($id, $parent = $window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$id))
}
function Find-Name($name, $parent = $window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name))
}
function Use-Window($id) {
    $script:window = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id))
        foreach ($candidate in $windows) { if (Find-Id $id $candidate) { return $candidate } }
    } "window containing $id"
}
function Show-RequestForm([string]$probeId) {
    # The landing dashboard load can still hold the page lock when the first tab press arrives, and a press on a
    # locked tab is a silent no-op, so keep pressing until the form control is actually published.
    [void](Wait-For {
        if (Find-Id $probeId) { return $true }
        try { (Find-Id 'RequestEntryTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() } catch { }
        Start-Sleep -Milliseconds 400
        return $false
    } ('request form forward holding ' + $probeId))
}
function Invoke-Id($id) {
    $control = Wait-For { $c=Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id"
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Invoke-Name($name) {
    (Wait-For { Find-Name $name } $name).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text($id,$value) {
    $control=Wait-For { Find-Id $id } $id
    $pattern=$control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($value)
    if (!$control.Current.IsPassword) { [void](Wait-For { $pattern.Current.Value -ceq $value } "updated $id") }
}
function Get-Text($id) { (Find-Id $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Ready {
    [void](Wait-For { $s=Find-Id 'AdminStatusText'; $s -and $s.Current.Name -eq 'Ready' } 'administrator action completion')
}
function Tab($id) {
    # The administrator window opens on its dashboard, and a press that lands while that load still owns the window
    # is refused, so wait for the tab to accept input again and press once more if the press does not take.
    [void](Wait-For {
        $tab = Find-Id $id
        if (!$tab -or !$tab.Current.IsEnabled) { return $false }
        try { $tab.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() } catch { return $false }
        return $true
    } ('tab pressed: ' + $id))
    Ready
}
function Select-Row($listId,$text) {
    $item = Wait-For { Find-Name $text (Find-Id $listId) } "row $text"
    $pattern = $null
    while ($item -and !$item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)) {
        $item = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item)
    }
    if (!$pattern) { throw "No selectable row: $text" }
    $pattern.Select()
}
function Search-User($name) {
    Set-Text 'UserSearchInput' $name
    Invoke-Id 'RefreshUsersButton'
    Ready
    Select-Row 'UsersList' $name
    [void](Wait-For { (Get-Text 'AdminUsernameInput') -eq $name } 'selected user editor')
}
function Login($name,$secret) {
    Use-Window 'LoginButton'
    [void](Wait-For { $b=Find-Id 'LoginButton'; $b -and $b.Current.IsEnabled -and !(Find-Name 'OK') } 'login ready')
    Set-Text 'UsernameInput' $name
    $toggle=(Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
    Set-Text 'PasswordRevealInput' $secret
    $texts=$window.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
    $captcha=($texts | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Set-Text 'CaptchaInput' $captcha
    Invoke-Id 'LoginButton'
}
function Capture($name) {
    [void][AdminFrameSync]::DwmFlush()
    $r=$window.Current.BoundingRectangle
    $bitmap=[Drawing.Bitmap]::new([int]$r.Width,[int]$r.Height)
    $graphics=[Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen([int]$r.X,[int]$r.Y,0,0,$bitmap.Size); $bitmap.Save((Join-Path $OutputDirectory $name)) }
    finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function Set-Time($id,$hour,$minute) {
    $picker = Find-Id $id
    (Find-Id 'FlyoutButton' $picker).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $hours=Wait-For { Find-Id 'HourLoopingSelector' }
    $minutes=Wait-For { Find-Id 'MinuteLoopingSelector' }
    (Find-Name $hour $hours).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    (Find-Name $minute $minutes).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Id 'AcceptButton'
    [void](Wait-For { !(Find-Id 'HourLoopingSelector') })
}
function Select-Day6($id) {
    (Wait-For { Find-Id $id } $id).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $calendar = Wait-For { Find-Id 'CalendarView' } 'release calendar'
    (Wait-For { Find-Name '6' $calendar } 'day 6').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { !(Find-Id 'CalendarView') } 'release calendar closed')
}
function Entries-Ready {
    [void](Wait-For { $s=Find-Id 'EntriesStatusText'; $s -and $s.Current.Name -eq 'Ready' } 'laboratory entries action completion')
}
function Get-Released($id) {
    Invoke-SqliteScalar "SELECT COALESCE(strftime('%Y-%m-%dT%H:%M:%S',DateTimeReleased),'NULL') FROM laboratoryrequest WHERE EntryId=@id" @{id=$id}
}
function Get-PatientIdPattern($code) { "^MRHU-$code-[0-9A-Z]{6,}$" }
function Assert-PatientIdShape($patientId, $code) {
    if ($patientId -cnotmatch "^MRHU-$code-[0-9A-Z]{6,}$") { throw "Patient ID '$patientId' is not MRHU-$code-<scrambled Base36>." }
    if (@($patientId.Split('-')).Count -ne 3) { throw "Patient ID '$patientId' must carry exactly three dash-separated segments." }
}
try {
    foreach ($label in @('admin','mls','super')) {
        $role = if ($label -eq 'admin') { 'Laboratory Administrator' } elseif ($label -eq 'super') { 'Superuser' } else { 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' }
        $status = if ($label -eq 'pending') { 'Pending' } else { 'Active' }
        $name=$fixture+'_'+$label
        $id=Invoke-SqliteScalar 'INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus) SELECT @name,''Desktop'',''Verification'',@email,@hash,RoleId,@status FROM Roles WHERE RoleName=@role RETURNING Id;' @{name=$name;email=$name+'@example.invalid';hash=$hash;status=$status;role=$role}
        if (!$id) { throw "Missing migrated role: $role" }
        $users[$label]=@{Id=[int]$id;Name=$name}
    }
    function New-FixtureEntry($code, $userId, $section, $test, $result) {
        $submission = [Guid]::NewGuid().ToString()
        $id = Invoke-SqliteScalar @'
BEGIN IMMEDIATE;
INSERT INTO laboratoryrequest
(PatientId,PatientName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,FirstName,MiddleName,LastName,Suffix,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
SELECT 'PENDING-' || @submission,'Desktop Middle Verification Jr.','Test address','1990-01-02','Female','Single','TEST-PHY',@received,NULL,'Serum',@user,'Desktop','Middle','Verification','Jr.',@code,
    COALESCE(MAX(SerialNumber),0)+1,@submission,@payload FROM laboratoryrequest WHERE LaboratoryCode=@code;
UPDATE laboratoryrequest SET PatientId = 'MRHU-' || LaboratoryCode || '-' || EntryId || '-' || printf('%05d',SerialNumber) WHERE SubmissionId=@submission;
INSERT INTO LaboratoryRequestResult (EntryId,RowNumber,Section,Test,Result,Unit,ReferenceRange,LowerLimit,UpperLimit,Description,AfbField)
SELECT EntryId,1,@section,@test,@result,'mmol/L','Entered range','3','6','','' FROM laboratoryrequest WHERE SubmissionId=@submission;
COMMIT;
SELECT EntryId FROM laboratoryrequest WHERE SubmissionId=@submission;
'@ @{code=$code;user=$userId;received=$fixtureReceived;section=$section;test=$test;result=$result;submission=$submission;payload=('A'*64)}
        $patient = Invoke-SqliteScalar 'SELECT PatientId FROM laboratoryrequest WHERE EntryId=@id' @{id=$id}
        if ($patient -cnotmatch "^MRHU-$code-$id-\d{5}$") { throw "Fixture Patient ID does not use the laboratory request number: $patient" }
        @{Id=[int]$id;PatientId=$patient}
    }
    # Day 6 of the current month is selectable in the default CalendarView month and is never in the future here.
    $fixtureReceived = (Get-Date).Date.AddDays(6 - (Get-Date).Day).AddHours(9)
    if ($fixtureReceived -gt (Get-Date)) { throw 'Run this smoke test after the 6th day of the month.' }
    $adminEntry = New-FixtureEntry 'LABCLCH' $users.mls.Id 'Chemistry' 'Glucose <test>' '5.2'
    $entryId = $adminEntry.Id
    $patientId = $adminEntry.PatientId
    $mlsEntry = New-FixtureEntry 'LABIMSER' $users.super.Id 'Immunoserology' 'HBsAg' 'Nonreactive'
    $process=Start-Process $AppPath -PassThru
    Use-Window 'LoginButton'
    Capture 'administrator-login.png'
    Invoke-Id 'CreateAccountLink'
    Use-Window 'RegisterButton'
    Invoke-Id 'RegisterButton'
    [void](Wait-For { Find-Name 'Please fill in all required fields.' } 'registration required-field validation')
    Invoke-Name 'OK'
    [void](Wait-For { (Find-Id 'RegisterButton').Current.IsEnabled })
    $pendingName=$fixture+'_pending'
    Set-Text 'UsernameInput' $pendingName
    Set-Text 'FirstNameInput' 'Registered'
    Set-Text 'MiddleNameInput' 'Desktop'
    Set-Text 'LastNameInput' 'Verification'
    Set-Text 'EmailInput' ($pendingName+'@example.invalid')
    Set-Text 'PasswordInput' $password
    Set-Text 'ConfirmPasswordInput' $password
    (Find-Id 'RoleInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Wait-For { Find-Name 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' } 'public registration role').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Capture 'administrator-registration.png'
    Invoke-Id 'RegisterButton'
    $pendingId=Wait-For { Invoke-SqliteScalar 'SELECT Id FROM Users WHERE Username=@name' @{name=$pendingName} } 'public registration committed'
    $users.pending=@{Id=[int]$pendingId;Name=$pendingName}
    [void](Wait-For { Find-Name 'Registration submitted. You can sign in after administrator approval.' } 'SMTP-free registration approval message')
    Capture 'administrator-registration-success.png'
    $registeredHash=Invoke-SqliteScalar 'SELECT PasswordHash FROM Users WHERE Id=@id' @{id=$pendingId}
    if ($registeredHash -notmatch '^\$2[aby]\$12\$' -or ![BCrypt.Net.BCrypt]::Verify($password,$registeredHash)) { throw 'Registration did not preserve BCrypt cost-12 password hashing.' }
    if ((Invoke-SqliteScalar 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$pendingId}) -ne 'Pending') { throw 'Public registration bypassed administrator approval.' }
    Invoke-Name 'OK'
    Use-Window 'LoginButton'
    Write-Output 'PASS actual registration works without SMTP, preserves validation and BCrypt, and requires approval.'
    Login $users.pending.Name $password
    [void](Wait-For { Find-Name 'Account approval' } 'pending account rejected')
    Invoke-Name 'OK'
    [void](Wait-For { !(Find-Name 'OK') })
    Write-Output 'PASS pending registration cannot sign in.'

    Login $users.admin.Name $password
    Use-Window 'UsersTab'
    # The administrator window opens on the dashboard, so the Users section must be selected before it can be searched.
    Tab 'UsersTab'
    Ready
    Search-User $users.pending.Name
    Invoke-Id 'ApproveUserButton'
    Invoke-Name 'Confirm'
    Ready
    if ((Invoke-SqliteScalar 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$users.pending.Id}) -ne 'Active') { throw 'Account approval was not persisted.' }
    Write-Output 'PASS administrator approves a pending MLS account.'

    Invoke-Id 'NewUserButton'
    $addedName=$fixture+'_added'
    Set-Text 'AdminUsernameInput' $addedName
    Set-Text 'AdminFirstNameInput' 'Created'
    Set-Text 'AdminLastNameInput' 'Desktop'
    Set-Text 'AdminEmailInput' ($addedName+'@example.invalid')
    Set-Text 'AdminInitialPasswordInput' $password
    Invoke-Id 'SaveUserButton'
    $addedId=Wait-For { Invoke-SqliteScalar 'SELECT Id FROM Users WHERE Username=@name' @{name=$addedName} } 'administrator-created account'
    $users['added']=@{Id=[int]$addedId;Name=$addedName}
    Ready
    if ((Invoke-SqliteScalar 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$addedId}) -ne 'Active') { throw 'Administrator-created account is not active.' }
    Write-Output 'PASS administrator adds an approved account.'

    Search-User $users.mls.Name
    Set-Text 'AdminFirstNameInput' 'EditedDesktop'
    Invoke-Id 'SaveUserButton'
    Ready
    if ((Invoke-SqliteScalar 'SELECT FirstName FROM Users WHERE Id=@id' @{id=$users.mls.Id}) -ne 'EditedDesktop') { throw 'User edit was not persisted.' }
    Search-User $users.mls.Name
    Invoke-Id 'DeactivateUserButton'; Invoke-Name 'Confirm'; Ready
    if ((Invoke-SqliteScalar 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$users.mls.Id}) -eq 'Active') { throw 'Account was not deactivated.' }
    Search-User $users.mls.Name
    Invoke-Id 'DeactivateUserButton'; Invoke-Name 'Confirm'; Ready
    if ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@id' @{id=$entryId}) -ne 1) { throw 'Deactivation removed the medical record.' }
    Capture 'administrator-users.png'
    Write-Output 'PASS user edits and deactivation/reactivation preserve laboratory records.'

    Search-User $users.super.Name
    if ((Find-Id 'SaveUserButton').Current.IsEnabled -or (Find-Id 'DeactivateUserButton').Current.IsEnabled) { throw 'Administrator can modify Superuser in UI.' }
    Write-Output 'PASS ordinary administrator cannot manage Superuser.'

    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    Invoke-Id 'ForgotPasswordLink'
    Set-Text 'RecoveryUsernameInput' $users.mls.Name
    Set-Text 'RecoveryEmailInput' ($users.mls.Name+'@example.invalid')
    Invoke-Id 'RequestResetButton'
    Invoke-Name 'OK'
    [void](Wait-For { (Find-Id 'RecoveryStatusText').Current.Name -like 'If these details*' } 'reset request response')
    Invoke-Name 'Back to login'
    [void](Wait-For { !(Find-Id 'RecoveryUsernameInput') })
    Login $users.admin.Name $password
    Use-Window 'UsersTab'; Ready
    Tab 'PasswordRequestsTab'
    Select-Row 'PasswordRequestsList' $users.mls.Name
    Invoke-Id 'ApproveResetButton'
    [void](Wait-For { (Find-Id 'AdminStatusText').Current.Name -like 'Verify this person*' } 'identity verification required')
    (Find-Id 'IdentityVerifiedCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Invoke-Id 'ApproveResetButton'
    $resetCode=Wait-For { $c=Find-Id 'IssuedResetCode'; if($c){$c.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value} } 'issued code'
    Invoke-Name 'Done'; Ready
    Capture 'administrator-password-requests.png'
    Write-Output 'PASS administrator issues a reset code only after identity verification.'

    Tab 'LaboratoryEntriesTab'
    if ((Find-Id 'SaveReceivedButton') -or (Find-Id 'AdminReceivedTimeInput')) { throw 'Received date/time is still editable after submission.' }
    if ((Find-Id 'SaveReleasedButton').Current.Name -ne 'Save Edit Released Date/Time') { throw 'Release save button has the wrong label.' }
    Set-Text 'LabSearchInput' $patientId
    Invoke-Id 'RefreshEntriesButton'; Ready
    [void](Wait-For { Find-Name 'Not Yet Released' (Find-Id 'LaboratoryEntriesList') } 'unreleased entry shown as Not Yet Released in the list')
    Select-Row 'LaboratoryEntriesList' $patientId
    [void](Wait-For { (Find-Id 'SaveReleasedButton').Current.IsEnabled })
    $details=(Find-Id 'LabDetailsText').Current.Name
    foreach ($expected in @("Patient ID: $patientId", 'Patient Laboratory Request Type:', 'Specimen Type:')) {
        if (!$details.Contains($expected)) { throw "Laboratory entry details are missing '$expected': $details" }
    }
    if (!(Find-Name 'EditedDesktop Verification' (Find-Id 'LaboratoryEntriesList'))) { throw 'The laboratory entry row does not name the person who entered the request.' }
    Invoke-Id 'SaveReleasedButton'
    [void](Wait-For { (Find-Id 'AdminStatusText').Current.Name -eq 'Select the release date and release time.' } 'missing release validation')
    Select-Day6 'ReleaseDateInput'
    Set-Time 'ReleaseTimeInput' '8' '30'
    Invoke-Id 'SaveReleasedButton'
    [void](Wait-For { (Find-Id 'AdminStatusText').Current.Name -like 'Released date and time must*earlier than the received*' } 'release-before-received validation')
    if ((Get-Released $entryId) -ne 'NULL') { throw 'An invalid release was persisted.' }
    Set-Time 'ReleaseTimeInput' '13' '45'
    Invoke-Id 'SaveReleasedButton'; Ready
    $adminReleased=$fixtureReceived.Date.AddHours(13).AddMinutes(45)
    if ((Get-Released $entryId) -ne $adminReleased.ToString('yyyy-MM-ddTHH:mm:ss')) { throw "Wrong saved release: $(Get-Released $entryId)" }
    if ((Invoke-SqliteScalar "SELECT strftime('%Y-%m-%dT%H:%M:%S',DateTimeReceived) FROM laboratoryrequest WHERE EntryId=@id" @{id=$entryId}) -ne $fixtureReceived.ToString('yyyy-MM-ddTHH:mm:ss')) { throw 'Saving the release changed the received date/time.' }
    if ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@user AND EntryId=@entry AND Action='LaboratoryReleasedUpdated'" @{user=$users.admin.Id;entry=$entryId}) -ne 1) { throw 'Release edit was not audited exactly once.' }
    Select-Row 'LaboratoryEntriesList' $patientId
    [void](Wait-For { Find-Name $adminReleased.ToString('yyyy-MM-dd HH:mm') (Find-Id 'LaboratoryEntriesList') } 'released details')
    Write-Output 'PASS administrator Laboratory Entries shows the Patient ID and entered-by name, rejects missing or early releases, and saves an audited release.'
    Capture 'administrator-laboratory-entries.png'
    $exportDate=Get-Date
    $pdfRoot=Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::MyDocuments)) 'MRHUMedLIS'
    $dailyPath=Join-Path (Join-Path $pdfRoot $exportDate.ToString('MMMM yyyy',[Globalization.CultureInfo]::InvariantCulture)) $exportDate.ToString('MMddyyyy',[Globalization.CultureInfo]::InvariantCulture)
    $pdfPath=Join-Path $dailyPath ('Verification,Desktop,M._CLINICAL CHEMISTRY' + '.pdf')
    if (Test-Path -LiteralPath $pdfPath) { throw 'Unique fixture unexpectedly has an existing PDF; refusing to overwrite it.' }
    $fixtureFolders = @($dailyPath, (Split-Path $dailyPath) | Where-Object { !(Test-Path -LiteralPath $_) })
    $fixturePdfs.Add($pdfPath)
    Invoke-Id 'ReprintPdfButton'
    Use-Window 'SavePdfButton'
    [void](Wait-For { (Test-Path $pdfPath) -and (Get-Item $pdfPath).Length -gt 1000 } 'automatic PDF save before preview')
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled } 'report ready after automatic save')
    $firstPdfHash=(Get-FileHash $pdfPath -Algorithm SHA256).Hash
    Capture 'administrator-pdf-preview.png'
    $secondPdfPath=Join-Path $dailyPath ('Verification,Desktop,M._CLINICAL CHEMISTRY (2)' + '.pdf')
    if (Test-Path -LiteralPath $secondPdfPath) { throw 'Unique fixture unexpectedly has a second PDF.' }
    $fixturePdfs.Add($secondPdfPath)
    Invoke-Id 'SavePdfButton'
    [void](Wait-For { (Test-Path $secondPdfPath) -and (Get-Item $secondPdfPath).Length -gt 1000 } 'non-overwriting second PDF save')
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled } 'second PDF save complete')
    if ((Get-FileHash $pdfPath -Algorithm SHA256).Hash -ne $firstPdfHash) { throw 'Existing PDF was overwritten.' }
    if ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@user AND EntryId=@entry AND Action='LaboratoryPdfReprinted'" @{user=$users.admin.Id;entry=$entryId}) -ne 2) { throw 'Automatic and manual PDF saves were not both audited.' }
    Write-Output "PDF_PATH=$pdfPath"
    Write-Output 'PASS selected entry automatically saves in dated Desktop folders, repeated saves preserve the original, and both saves are audited.'
    [void]$window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    Use-Window 'UsersTab'; Ready
    Write-Output 'PASS released date/time edit and actual local PDF generation.'

    Tab 'ActivityLogTab'
    Set-Text 'ActivitySearchInput' $users.admin.Name
    Invoke-Id 'RefreshActivityButton'; Ready
    if ((Find-Id 'ActivityList').FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)).Count -eq 0) { throw 'Activity log is empty.' }
    Capture 'administrator-activity-log.png'
    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    Invoke-Id 'ForgotPasswordLink'
    Set-Text 'RecoveryUsernameInput' $users.mls.Name
    Set-Text 'RecoveryCodeInput' $resetCode
    Set-Text 'RecoveryPasswordInput' $newPassword
    Set-Text 'RecoveryConfirmInput' $newPassword
    Invoke-Id 'CompleteResetButton'
    [void](Wait-For { (Find-Id 'RecoveryStatusText').Current.Name -like 'Password updated.*' } 'reset completed')
    Invoke-Name 'Back to login'
    [void](Wait-For { !(Find-Id 'RecoveryUsernameInput') })
    Login $users.mls.Name $newPassword
    Use-Window 'RequestEntryTab'
    # The entry page opens on its Laboratory Dashboard now, so bring the request form forward for the fixture.
    Show-RequestForm 'SubmitEntryButton'
    Use-Window 'SubmitEntryButton'
    $serial = Invoke-SqliteScalar @'
SELECT MAX(COALESCE((SELECT MAX(SerialNumber) FROM laboratoryrequest WHERE LaboratoryCode = 'LABCLCH'), 0),
           COALESCE((SELECT MAX(LastSerial) FROM LaboratoryRequestSerial WHERE LaboratoryCode = 'LABCLCH'), 0)) + 1;
'@
    $preview=Wait-For { $text=Get-Text 'PatientIdInput'; if($text -cmatch (Get-PatientIdPattern 'LABCLCH')){$text} } 'MLS laboratory access with scrambled Base36 preview'
    Assert-PatientIdShape $preview 'LABCLCH'
    if ((Find-Id 'EnteredByText').Current.Name -notmatch 'EditedDesktop Verification$') { throw 'MLS header does not show the complete name.' }
    if ((Find-Id 'ReleasedDateInput') -or (Find-Id 'ReleasedTimeInput')) { throw 'MLS entry form still accepts a release date/time.' }
    Write-Output 'PASS reset code changes the password and MLS opens the existing laboratory page with the new Patient ID preview.'

    (Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Entries-Ready
    if ((Find-Id 'FormScrollViewer') -and !(Find-Id 'FormScrollViewer').Current.IsOffscreen) { throw 'Entry form remains visible on the MLS Laboratory Entries tab.' }
    Set-Text 'LabSearchInput' $mlsEntry.PatientId
    Invoke-Id 'RefreshEntriesButton'; Entries-Ready
    Select-Row 'LaboratoryEntriesList' $mlsEntry.PatientId
    [void](Wait-For { (Find-Id 'SaveReleasedButton').Current.IsEnabled } 'MLS release editing')
    $details=(Find-Id 'LabDetailsText').Current.Name
    foreach ($expected in @("Patient ID: $($mlsEntry.PatientId)", 'Patient Laboratory Request Type:', 'Specimen Type:')) {
        if (!$details.Contains($expected)) { throw "MLS entry details are missing '$expected': $details" }
    }
    if (!(Find-Name 'Desktop Verification' (Find-Id 'LaboratoryEntriesList'))) { throw 'The MLS laboratory entry row does not name the person who entered the request.' }
    Select-Day6 'ReleaseDateInput'
    Set-Time 'ReleaseTimeInput' '14' '30'
    Invoke-Id 'SaveReleasedButton'; Entries-Ready
    $mlsReleased=$fixtureReceived.Date.AddHours(14).AddMinutes(30)
    if ((Get-Released $mlsEntry.Id) -ne $mlsReleased.ToString('yyyy-MM-ddTHH:mm:ss')) { throw "MLS release was not saved: $(Get-Released $mlsEntry.Id)" }
    if ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@user AND EntryId=@entry AND Action='LaboratoryReleasedUpdated'" @{user=$users.mls.Id;entry=$mlsEntry.Id}) -ne 1) { throw 'MLS release edit was not audited.' }
    Select-Row 'LaboratoryEntriesList' $mlsEntry.PatientId
    [void](Wait-For { (Find-Id 'ReprintPdfButton').Current.IsEnabled } 'MLS PDF preview')
    Capture 'mls-laboratory-entries.png'
    $mlsPdfPath=Join-Path $dailyPath ('Verification,Desktop,M._IMMUNOSEROLOGY' + '.pdf')
    if (Test-Path -LiteralPath $mlsPdfPath) { throw 'Unique MLS fixture unexpectedly has an existing PDF.' }
    $fixturePdfs.Add($mlsPdfPath)
    Invoke-Id 'ReprintPdfButton'
    Use-Window 'SavePdfButton'
    [void](Wait-For { (Test-Path $mlsPdfPath) -and (Get-Item $mlsPdfPath).Length -gt 1000 } 'MLS automatic PDF save')
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled } 'MLS report ready')
    if ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@user AND EntryId=@entry AND Action='LaboratoryPdfReprinted'" @{user=$users.mls.Id;entry=$mlsEntry.Id}) -ne 1) { throw 'MLS PDF save was not audited.' }
    [void]$window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    Use-Window 'RequestEntryTab'; Entries-Ready
    Show-RequestForm 'PatientIdInput'
    [void](Wait-For { (Get-Text 'PatientIdInput') -ceq $expectedPreview } 'MLS draft preview restored')
    Write-Output 'PASS MLS Laboratory Entries lists other staff entries, saves an audited release only on Save Edit Released Date/Time, and previews the PDF.'
    Invoke-Id 'SignOutButton'
    Use-Window 'LoginButton'
    Login $users.super.Name $password
    Use-Window 'OpenLaboratoryButton'; Ready
    Invoke-Id 'OpenLaboratoryButton'
    Use-Window 'AdministrationButton'
    & (Join-Path $PSScriptRoot 'DesktopSmoke.ps1') -AppProcessId $process.Id -CheckPendingSave
    if (!$?) { throw 'Existing laboratory desktop regression failed.' }
    Invoke-Id 'AdministrationButton'; Invoke-Name 'Switch'
    Use-Window 'UsersTab'; Ready
    Write-Output 'PASS Superuser can switch between both landing pages.'
    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    Write-Output 'PASS complete administrator desktop workflow.'
} catch {
    # The cleanup below throws when the fixture app will not exit, and that would hide the real failure.
    Write-Output ("FAILURE=" + $_.Exception.Message)
    if ($window) {
        Capture 'administrator-failure.png'
        $texts=$window.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
        Write-Output ("UI_DIAGNOSTIC=" + (($texts | ForEach-Object { $_.Current.Name }) -join ' | '))
    }
    throw
} finally {
    if ($process) {
        for ($attempt=0; $attempt -lt 3 -and !$process.HasExited; $attempt++) {
            $windows=[Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id))
            foreach ($candidate in @($windows | Sort-Object { if ($_.Current.Name -like '*PDF Preview') { 0 } else { 1 } })) {
                try { $candidate.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close() } catch {}
            }
            [void]$process.WaitForExit(3000)
            $process.Refresh()
        }
        if (!$process.HasExited) { $exitFailure = "Fixture process $($process.Id) did not exit." }
    }
    foreach ($file in $fixturePdfs) { if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file } }
    foreach ($folder in $fixtureFolders) { if ((Test-Path -LiteralPath $folder) -and !(Get-ChildItem -LiteralPath $folder -Force)) { Remove-Item -LiteralPath $folder } }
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
    if ($exitFailure) { throw $exitFailure }
}
