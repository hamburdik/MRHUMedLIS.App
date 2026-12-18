param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$AppPath
)
$ErrorActionPreference = 'Stop'
if (!$AppPath) { $AppPath = Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe' }
if (!(Test-Path $OutputDirectory -PathType Container)) { throw 'Output directory must exist.' }
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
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
Add-Type -TypeDefinition @'
public static class StatusDesktop {
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);
}
'@
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$dataDirectory = Join-Path $OutputDirectory ('database-' + [Guid]::NewGuid().ToString('N'))
$process = $null
$window = $null
function Wait-For([scriptblock]$condition, [string]$description) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt 30)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Find-Id($id) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Controls($type) {
    $window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $type))
}
function Find-Name($name) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function Use-Window($id) {
    $script:window = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))
        foreach ($candidate in $windows) {
            $script:window = $candidate
            if (Find-Id $id) { return $candidate }
        }
    } "window containing $id"
}
function Invoke-Id($id) {
    (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id").GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text($id, $value) {
    (Find-Id $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Ready {
    [void](Wait-For { $c = Find-Id 'AdminStatusText'; $c -and $c.Current.Name -eq 'Ready' } 'administrator ready')
}
function Tab($id) {
    (Find-Id $id).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Ready
}
function Legend($heading, $label) {
    Wait-For {
        foreach ($button in (Controls ([Windows.Automation.ControlType]::Button))) {
            if ($button.Current.Name.StartsWith($heading + ': ') -and $button.Current.Name.Contains($label)) { return $button }
        }
    } "legend $heading / $label"
}
function Invoke-Legend($heading, $label) {
    (Legend $heading $label).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Ready
}
function Select-Grouping($name) {
    (Find-Id 'EntriesGroupingInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    try { (Wait-For { Find-Name $name } "group $name").GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
    catch [Windows.Automation.ElementNotEnabledException] {
        # Selecting starts the busy state and can close the popup before UI Automation returns.
        [void](Wait-For { (Find-Id 'EntriesGroupingInput').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()[0].Current.Name -eq $name } 'group selection committed')
    }
    Ready
}
function Click-Pie($heading) {
    $r = (Find-Name $heading).Current.BoundingRectangle
    [void][StatusDesktop]::DwmFlush()
    [void][StatusDesktop]::SetCursorPos([int]($r.X + $r.Width / 2 + 65), [int]($r.Bottom + 180))
    [StatusDesktop]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
    [StatusDesktop]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
}
function Expect-Entries($count, $label) {
    [void](Wait-For { $c = Find-Id 'LabFilterText'; $c -and $c.Current.Name.Contains("$count matching entries") -and $c.Current.Name.Contains($label) } "filtered $label / $count entries")
    if ((Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { throw 'Laboratory entries tab is not selected.' }
}
function Capture($name) {
    [void][StatusDesktop]::DwmFlush()
    $r = $window.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$r.Width, [int]$r.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bitmap.Size); $bitmap.Save((Join-Path $OutputDirectory $name)) }
    finally { $graphics.Dispose(); $bitmap.Dispose() }
}
try {
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $password = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    $hash = [BCrypt.Net.BCrypt]::HashPassword($password, 12)
    $users = @{}
    foreach ($name in @('statusadmin', 'statusmt', 'statusmt2')) {
        $role = if ($name -eq 'statusadmin') { 'Laboratory Administrator' } else { 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' }
        $users[$name] = [int](Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Ana','Tester',@email,@hash,RoleId,'Active' FROM Roles WHERE RoleName=@role RETURNING Id;
'@ @{name=$name;email=($name+'@example.invalid');hash=$hash;role=$role})
    }
    $process = Start-Process $AppPath -PassThru
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'login ready')
    Set-Text 'UsernameInput' 'statusadmin'
    (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Set-Text 'PasswordRevealInput' $password
    $captcha = ((Controls ([Windows.Automation.ControlType]::Text)) | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Set-Text 'CaptchaInput' $captcha
    Invoke-Id 'LoginButton'
    Use-Window 'LaboratoryStatusTab'
    Ready
    if ((Find-Id 'LaboratoryStatusTab').Current.BoundingRectangle.X -ge (Find-Id 'UsersTab').Current.BoundingRectangle.X) { throw 'Status tab is not before Users.' }
    if ((Find-Id 'LaboratoryStatusTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { throw 'Laboratory Status must be selected on dashboard startup.' }
    if ((Find-Id 'UsersTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [Windows.Automation.ToggleState]::Off) { throw 'Users must not be selected on dashboard startup.' }
    if ((Find-Id 'RefreshStatusButton').Current.IsOffscreen) { throw 'Laboratory Status must be visible on dashboard startup.' }
    [void](Wait-For { ((Controls ([Windows.Automation.ControlType]::Text)) | Where-Object { $_.Current.Name -eq 'No data' }).Count -eq 2 } 'empty laboratory charts')
    Capture 'status-empty.png'
    Write-Output 'PASS Laboratory Status is selected on startup with loaded charts; Users is not selected.'

    $entries = @()
    for ($i=0; $i -lt 3; $i++) {
        $entries += [int](Invoke-SqliteScalar @'
INSERT INTO laboratoryrequest(PatientId,PatientName,FirstName,LastName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
VALUES(@patientId,@name,'Alpha','Patient','Test address','1990-01-02','Female','Single','TEST-PHY',@received,@released,'Serum',@creator,@code,@serial,@submission,@hash) RETURNING EntryId;
'@ @{patientId="STATUS-$i";name=$(if ($i -eq 2) {'Alpha Patient Jr'} else {'Alpha Patient'});received=$(if ($i -eq 2) {'2026-10-02 09:00:00'} else {'2026-10-01 09:00:00'});released=$(if ($i -eq 0) {'2026-10-01 12:00:00'} else {$null});creator=$(if ($i -eq 2) {$users.statusmt2} else {$users.statusmt});code=$(if ($i -eq 1) {'LABHEMA'} else {'LABCLCH'});serial=($i+1);submission=[Guid]::NewGuid().ToString();hash=('A'*64)})
    }
    [void](Invoke-SqliteScalar @'
INSERT INTO ActivityLog(ActorUserId,ActorUsername,Action,EntryId,Details) VALUES
(@mt,'statusmt','LaboratoryPdfReprinted',@entry,''),
(@mt,'statusmt','LaboratoryPdfReprinted',@entry,''),
(@other,'statusmt2','LaboratoryPrintRequested',@unprinted,'Print dialog opened'),
(NULL,'','TestSystemEvent',NULL,'');
SELECT 1;
'@ @{mt=$users.statusmt;other=$users.statusmt2;entry=$entries[0];unprinted=$entries[2]})
    Invoke-Id 'RefreshStatusButton'; Ready
    Capture 'status-dashboard.png'
    Click-Pie 'Laboratory Entries'
    Expect-Entries 2 'Medical Technologist Name'
    Ready
    Tab 'LaboratoryStatusTab'
    Click-Pie 'Users Activity'
    [void](Wait-For { $c=Find-Id 'ActivityFilterText'; $c -and $c.Current.Name.Contains('2 matching events') } 'user pie slice click')
    Ready
    Invoke-Id 'ClearActivityFilterButton'; Ready
    Tab 'LaboratoryStatusTab'
    Click-Pie 'Laboratory Request'
    Expect-Entries 2 'Patient Name'
    Ready
    Tab 'LaboratoryStatusTab'
    Write-Output 'PASS mouse clicks on each pie navigate to its exact filtered tab.'
    Invoke-Legend 'Laboratory Entries' ("USER ID " + $users.statusmt + ')')
    Expect-Entries 2 'Medical Technologist Name'
    Capture 'status-technologist-filter.png'
    Set-Text 'LabSearchInput' 'no-such-patient'
    Invoke-Id 'RefreshEntriesButton'; Ready
    Expect-Entries 0 'Medical Technologist Name'
    Invoke-Id 'ClearLabFilterButton'; Ready
    if (!(Find-Id 'LabFilterText').Current.Name.StartsWith('Latest 200 matches')) { throw 'Entry filter was not cleared.' }
    Write-Output 'PASS exact technologist drill-down, search intersection, zero matches, and clear filter.'

    Tab 'LaboratoryStatusTab'
    Invoke-Legend 'Users Activity' ('statusmt (USER ID ' + $users.statusmt + ')')
    [void](Wait-For { (Find-Id 'ActivityFilterText').Current.Name.Contains('2 matching events') } 'exact actor activity')
    Set-Text 'ActivitySearchInput' 'no-such-action'
    Invoke-Id 'RefreshActivityButton'; Ready
    [void](Wait-For { (Find-Id 'ActivityFilterText').Current.Name.Contains('0 matching events') } 'activity search intersection')
    Invoke-Id 'ClearActivityFilterButton'; Ready
    Tab 'LaboratoryStatusTab'
    Invoke-Legend 'Users Activity' 'System'
    [void](Wait-For { (Find-Id 'ActivityFilterText').Current.Name.Contains('1 matching events') } 'system activity filter')
    Invoke-Id 'ClearActivityFilterButton'; Ready
    Write-Output 'PASS exact user/system activity links and clear filter.'

    Tab 'LaboratoryStatusTab'
    Invoke-Legend 'Laboratory Request' 'Alpha Patient (2)'
    Expect-Entries 2 'Patient Name'
    Tab 'LaboratoryStatusTab'
    Select-Grouping 'Laboratory Request'
    Invoke-Legend 'Laboratory Entries' 'CLINICAL CHEMISTRY'
    Expect-Entries 2 'Laboratory Request'
    Tab 'LaboratoryStatusTab'
    Select-Grouping 'Received Date and Time'
    Invoke-Legend 'Laboratory Entries' '2026-10-01 09:00'
    Expect-Entries 2 'Received Date and Time'
    Tab 'LaboratoryStatusTab'
    Select-Grouping 'Released Date and Time'
    Invoke-Legend 'Laboratory Entries' 'Not yet released'
    Expect-Entries 2 'Released Date and Time'
    Tab 'LaboratoryStatusTab'
    Invoke-Legend 'Laboratory Entries' '2026-10-01 12:00'
    Expect-Entries 1 'Released Date and Time'
    Tab 'LaboratoryStatusTab'
    Select-Grouping ('Done Print ' + [char]0x2014 + ' PDF generated')
    Invoke-Legend 'Laboratory Entries' ('Done Print ' + [char]0x2014 + ' PDF generated (1)')
    Expect-Entries 1 'Done Print'
    Tab 'LaboratoryStatusTab'
    Invoke-Legend 'Laboratory Entries' 'PDF not generated'
    Expect-Entries 2 'Done Print'
    Write-Output 'PASS patient, request, received/released timestamp, null release, and PDF-status drill-downs.'

    Invoke-Id 'ClearLabFilterButton'; Ready
    Tab 'UsersTab'
    [void](Wait-For { (Find-Id 'SaveUserButton').Current.IsEnabled } 'users editor regression')
    Tab 'PasswordRequestsTab'
    [void](Wait-For { Find-Id 'PasswordRequestsList' } 'password requests regression')
    Tab 'ActivityLogTab'
    [void](Wait-For { Find-Id 'ActivityList' } 'activity tab regression')
    Tab 'LaboratoryStatusTab'
    Select-Grouping 'Medical Technologist Name'
    Capture 'status-final.png'
    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    Write-Output 'PASS existing tabs and sign-out remain available.'
    Write-Output "SCREENSHOTS=$OutputDirectory"
} catch {
    if ($window) {
        Capture 'status-failure.png'
        Write-Output ('UI_DIAGNOSTIC=' + (((Controls ([Windows.Automation.ControlType]::Text)) | ForEach-Object { $_.Current.Name }) -join ' | '))
    }
    throw
} finally {
    if ($process -and !$process.HasExited) {
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) { $process.Kill(); [void]$process.WaitForExit(5000) }
    }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
}
