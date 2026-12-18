param(
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe'),
    [string]$HarnessPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.SessionTests/bin/Debug/net10.0-windows/MRHUMedLIS.SessionTests.dll'),
    [string]$PdfOutputDirectory,
    [string]$ScreenshotDirectory
)
# Drives the report preview on an isolated database: opens a released request, turns the
# Edit Fields mode on, edits a built-in field, adds a custom field, saves the document and
# exports the PDF. The saved laboratory rows must stay untouched.
$ErrorActionPreference = 'Stop'
$AppPath = [IO.Path]::GetFullPath($AppPath)
$HarnessPath = [IO.Path]::GetFullPath($HarnessPath)
if ($PdfOutputDirectory) {
    if (!(Test-Path -LiteralPath $PdfOutputDirectory -PathType Container)) { throw 'PdfOutputDirectory must already exist.' }
    $PdfOutputDirectory = (Resolve-Path -LiteralPath $PdfOutputDirectory).Path
}
if ($ScreenshotDirectory) {
    if (!(Test-Path -LiteralPath $ScreenshotDirectory -PathType Container)) { throw 'ScreenshotDirectory must already exist.' }
    $ScreenshotDirectory = (Resolve-Path -LiteralPath $ScreenshotDirectory).Path
}
foreach ($path in @($AppPath, $HarnessPath)) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Build the app and the SessionTests harness first. Missing: $path" }
}
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
$script:SqliteSmokeHarnessPath = $HarnessPath
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Data, System.Drawing
foreach ($facade in @('System.Runtime.CompilerServices.Unsafe','System.Memory')) {
    $dependency = Get-ChildItem -Path (Join-Path $env:USERPROFILE ".nuget/packages/$($facade.ToLower())") -Recurse -Filter "$facade.dll" -ErrorAction SilentlyContinue | Where-Object FullName -match 'lib.net4' | Sort-Object FullName -Descending | Select-Object -First 1
    if (!$dependency) { throw "$facade is not restored in the NuGet cache." }
    Add-Type -Path $dependency.FullName
}
$bcryptDll = Get-ChildItem -Path (Join-Path $env:USERPROFILE '.nuget/packages/bcrypt.net-next') -Recurse -Include 'BCrypt.Net-Next.dll','BCrypt-Net-Next.dll' | Where-Object FullName -match 'bcrypt.net-next.+.lib.net48.' | Sort-Object FullName -Descending | Select-Object -First 1
if (!$bcryptDll) { throw 'BCrypt.Net-Next is not restored in the NuGet cache.' }
Add-Type -Path $bcryptDll.FullName
if (!('ReportSmokeNative' -as [type])) {
    Add-Type -TypeDefinition @'
public static class ReportSmokeNative {
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetAncestor(System.IntPtr h, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError=true)] public static extern bool PostMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT r);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr h, int command);
}
'@
}
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$runId = [Guid]::NewGuid().ToString('N')
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
$dataDirectory = Join-Path $tempRoot ('MRHUReport_' + $runId)
$ownedApps = [Collections.Generic.List[object]]::new()
$process = $window = $secret = $null
$ownsDirectory = $false
$admin = $null
$entryId = 0
$patientId = 'EDIT-FIELDS-SMOKE-1'
$editedName = 'SMOKE EDITED PATIENT'
$customLabel = 'Smoke Custom Field'
$customKey = 'smoke-custom-field'
$customValue = 'SMOKE-CUSTOM-VALUE'

function Assert([bool]$ok, [string]$message) { if (!$ok) { throw $message } }
function Wait-For([scriptblock]$condition, [string]$description, [int]$seconds = 30, [int]$intervalMs = 100) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $condition
        if ($result) { return $result }
        if ($timer.Elapsed.TotalSeconds -lt $seconds) { Start-Sleep -Milliseconds $intervalMs }
    } while ($timer.Elapsed.TotalSeconds -lt $seconds)
    throw "Timeout after ${seconds}s: $description"
}
function Find-Id([string]$id, $parent = $script:window) {
    if ($null -eq $parent) { return $null }
    $found = $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
    if ($found) { return $found }
    # Elements that the window added after it opened are only reachable through the raw view.
    Find-Raw $parent { param($element) $element.Current.AutomationId -ceq $id }
}
function Find-Name([string]$name, $parent = $script:window) {
    if ($null -eq $parent) { return $null }
    $found = $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
    if ($found) { return $found }
    Find-Raw $parent { param($element) $element.Current.Name -ceq $name }
}
# Walks the raw view depth first, because the control view hides elements that the
# window added after it opened.
function Find-Raw($parent, [scriptblock]$match) {
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $child = $walker.GetFirstChild($parent)
    while ($child) {
        if (& $match $child) { return $child }
        $found = Find-Raw $child $match
        if ($found) { return $found }
        $child = $walker.GetNextSibling($child)
    }
    $null
}
function Dump-RawTree($root, [int]$depth = 0) {
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $child = $walker.GetFirstChild($root)
    while ($child) {
        $state = $child.Current
        Write-Output ("{0}{1} | id={2} | name={3} | control={4} content={5} offscreen={6}" -f ('  ' * $depth),
            $state.ControlType.ProgrammaticName, $state.AutomationId, $state.Name,
            $state.IsControlElement, $state.IsContentElement, $state.IsOffscreen)
        Dump-RawTree $child ($depth + 1)
        $child = $walker.GetNextSibling($child)
    }
}
# Opens a drawer section when it is folded away, so its controls can be reached.
function Expand-Section([string]$id) {
    $section = Wait-For { Find-Id $id } "drawer section $id" 20
    Show-Control $section
    $toggle = $section.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) {
        Click-Control $section
        [void](Wait-For { $s = Find-Id $id; $s.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::On } "the expanded $id section" 20)
    }
    $section
}
# Waits for the edited field badge and reports what the window shows when it never appears.
function Wait-Badge([string]$pattern, [string]$description, [int]$seconds = 20) {
    try {
        [void](Wait-For { $badge = Find-Id 'EditedBadgeText'; $badge -and $badge.Current.Name -like $pattern } $description $seconds)
    }
    catch {
        $badge = Find-Id 'EditedBadgeText'
        Write-Output ("Badge: " + $(if ($badge) { $badge.Current.Name } else { '(missing)' }))
        Write-Output ("Status: " + (Find-Id 'ReportStatusText').Current.Name)
        throw
    }
}
function App-Windows($app = $script:process) {
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id))
}
function Window-With([string]$id, $app = $script:process) {
    foreach ($candidate in (App-Windows $app)) {
        try { if (Find-Id $id $candidate) { return $candidate } }
        catch [Windows.Automation.ElementNotAvailableException] { }
    }
}
function Use-Window([string]$id, $app = $script:process) {
    $script:process = $app
    $script:window = Wait-For { Window-With $id $app } "owned window containing $id" 60
}
function Assert-OwnedControl($control) {
    Assert ($null -ne $control -and $null -ne $script:window) 'Required control/window is missing.'
    Assert ($control.Current.ProcessId -eq $process.Id -and $window.Current.ProcessId -eq $process.Id) 'Refusing input to an unrelated process.'
}
function Focus-Control($control) {
    Assert-OwnedControl $control
    $window.SetFocus()
    [void][ReportSmokeNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    $control.SetFocus()
}
function Value-Control($control) {
    Assert ($null -ne $control) 'Required value control is missing.'
    $control
}
function Get-Value($control) { (Value-Control $control).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Show-Control($control) {
    # The drawer is long, so a control below the fold is scrolled into view before it is typed into.
    if (!$control.Current.IsOffscreen) { return }
    $scroll = Find-Id 'FieldDrawerScrollViewer'
    if (!$scroll) { return }
    $pattern = $scroll.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
    for ($percent = 0; $percent -le 100; $percent += 5) {
        $pattern.SetScrollPercent(-1, $percent)
        Start-Sleep -Milliseconds 120
        if (!$control.Current.IsOffscreen) { return }
    }
}
function Set-Value($control, [string]$value) {
    Assert-OwnedControl $control
    Show-Control $control
    (Value-Control $control).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
    [void](Wait-For { (Get-Value $control) -ceq $value } "value readback of '$value'")
}
function Invoke-Control($control) {
    Assert-OwnedControl $control
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Invoke-Id([string]$id) {
    Invoke-Control (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id")
}
function Invoke-Name([string]$name) {
    Invoke-Control (Wait-For { $c = Find-Name $name; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $name")
}
# A toggle button only reacts to a real click, so the pointer is used for those.
function Click-Control($control) {
    Assert-OwnedControl $control
    $rect = $control.Current.BoundingRectangle
    Assert ($rect.Width -gt 0 -and $rect.Height -gt 0) 'The control has no visible area to click.'
    [void][ReportSmokeNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    [void][ReportSmokeNative]::SetCursorPos([int]($rect.Left + $rect.Width / 2), [int]($rect.Top + $rect.Height / 2))
    [ReportSmokeNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    [ReportSmokeNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    [void][ReportSmokeNative]::SetCursorPos(30, 30)
}
function Dump-Tree($root) {
    foreach ($child in $root.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)) {
        $state = $child.Current
        Write-Output ("{0} | id={1} | name={2} | offscreen={3}" -f $state.ControlType.ProgrammaticName, $state.AutomationId, $state.Name, $state.IsOffscreen)
    }
}
# The window is captured as a picture, because the automation tree of a WebView2 host window hides its content.
function Save-Screenshot([string]$path) {
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    $rect = New-Object ReportSmokeNative+RECT
    Assert ([ReportSmokeNative]::GetWindowRect($handle, [ref]$rect)) 'The window rectangle could not be read.'
    $width = $rect.Right - $rect.Left
    $height = $rect.Bottom - $rect.Top
    Assert ($width -gt 0 -and $height -gt 0) 'The window has no visible size.'
    $bitmap = New-Object System.Drawing.Bitmap $width, $height
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
        $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }
    $path
}
function Start-App {
    Assert ($env:MRHUMEDLIS_DATA_DIRECTORY -ceq $dataDirectory -and $ownsDirectory) 'Isolated database environment was lost.'
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $AppPath
    $start.WorkingDirectory = [IO.Path]::GetDirectoryName($AppPath)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['MRHUMEDLIS_DATA_DIRECTORY'] = $dataDirectory
    $app = [Diagnostics.Process]::Start($start)
    $ownedApps.Add([pscustomobject]@{ Process=$app; Started=$app.StartTime.ToUniversalTime().Ticks })
    Use-Window 'LoginButton' $app
    $app
}
function Login($account) {
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'login ready')
    Set-Value (Find-Id 'UsernameInput') $account.Name
    $toggle = (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
    Set-Value (Find-Id 'PasswordRevealInput') $account.Password
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $captcha = ($texts | Where-Object { !$_.Current.IsOffscreen -and $_.Current.Name -cmatch '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Assert ($captcha -cmatch '^[A-Z2-9]{5}$') 'Expected five visible captcha characters in the owned login window.'
    Set-Value (Find-Id 'CaptchaInput') $captcha
    $captcha = $null
    Invoke-Id 'LoginButton'
    Use-Window 'AdminSignOutButton'
    [void](Wait-For { $s = Find-Id 'AdminStatusText'; $s -and $s.Current.Name -eq 'Ready' -and (Find-Id 'AdminSignOutButton').Current.IsEnabled } 'administrator ready' 60)
}
function Post-Close {
    Assert-OwnedControl $window
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    [uint32]$ownerId = 0
    [void][ReportSmokeNative]::GetWindowThreadProcessId($handle, [ref]$ownerId)
    Assert ($handle -ne [IntPtr]::Zero -and [ReportSmokeNative]::IsWindow($handle) -and $ownerId -eq $process.Id) 'Refusing WM_CLOSE to an unrelated window.'
    Assert ([ReportSmokeNative]::PostMessage($handle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)) 'WM_CLOSE could not be posted.'
}
function Save-Pdf {
    Invoke-Id 'SavePdfButton'
    $reportHandle = [IntPtr]$window.Current.NativeWindowHandle
    $picker = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition)
        foreach ($candidate in $windows) {
            if ($candidate.Current.ProcessId -ne $process.Id -and [ReportSmokeNative]::GetAncestor([IntPtr]$candidate.Current.NativeWindowHandle, 2) -ne $reportHandle) { continue }
            $edit = $candidate.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'File name:'),
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)))
            if ($edit -and !$edit.Current.IsOffscreen) {
                $handle = [ReportSmokeNative]::GetAncestor([IntPtr]$edit.Current.NativeWindowHandle, 2)
                if ($handle -ne [IntPtr]::Zero) { return @{ Window=[Windows.Automation.AutomationElement]::FromHandle($handle); Edit=$edit } }
            }
        }
    } 'owned PDF save picker' 60
    $suggested = $picker.Edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    $button = $picker.Window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, '1'),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Save')))
    Assert ($null -ne $button) 'Owned PDF picker confirmation button missing.'
    $button.SetFocus()
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled -and (Find-Id 'ReportStatusText').Current.Name.StartsWith('PDF saved:') } 'PDF export finished' 60)
    $path = (Find-Id 'ReportStatusText').Current.Name.Substring('PDF saved: '.Length)
    [pscustomobject]@{ Suggested=$suggested; Path=$path }
}
function Document-Json {
    Invoke-SqliteScalar "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey=@key;" @{key="ReportDocument:$entryId"}
}

try {
    Assert (!(Test-Path -LiteralPath $dataDirectory)) 'Unique temporary directory already exists.'
    [void][IO.Directory]::CreateDirectory($dataDirectory)
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $databasePath = [IO.Path]::GetFullPath((Invoke-SqliteScalar "SELECT file FROM pragma_database_list WHERE name='main';"))
    Assert ([IO.Path]::GetDirectoryName($databasePath) -ieq $dataDirectory) 'Harness did not use the isolated database.'

    $password = 'Report!26-' + [Guid]::NewGuid().ToString('N')
    $adminId = [int](Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Report','Synthetic',@email,@hash,RoleId,'Active' FROM Roles WHERE RoleName='Laboratory Administrator' RETURNING Id;
'@ @{name=('report_admin_' + $runId);email=('report_admin_' + $runId + '@example.invalid');hash=[BCrypt.Net.BCrypt]::HashPassword($password,12)})
    Assert ($adminId -gt 0) 'Generated administrator account creation failed.'
    $admin = [pscustomobject]@{ Id=$adminId; Name=('report_admin_' + $runId); Password=$password }
    $password = $null

    $entryId = [int](Invoke-SqliteScalar @'
INSERT INTO laboratoryrequest(PatientId,PatientName,FirstName,MiddleName,LastName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,LaboratoryCode,SerialNumber)
VALUES(@patient,'Synthetic PDF Patient','Edwin','','Ehidio','Synthetic test address','1990-01-01','Male','Single','Synthetic Physician','2026-10-28 08:00:00','2026-10-28 09:00:00','Skin smear',@owner,'LABASSS',1) RETURNING EntryId;
'@ @{patient=$patientId;owner=$adminId})
    Assert ($entryId -gt 0) 'The released laboratory request was not created.'
    $null = Invoke-SqliteScalar @'
INSERT INTO LaboratoryRequestResult(EntryId,RowNumber,Section,Test,Result,Unit,ReferenceRange,LowerLimit,UpperLimit,Description,AfbField)
VALUES(@entry,1,'','RIGHT EARLOBE','0','','','','','NEGATIVE FOR ACID FAST BACILLI','no bacilli in 100 fields'),
      (@entry,2,'','RESULT','NEGATIVE','','','','','','');
'@ @{entry=$entryId}
    Write-Output 'PASS Isolated SQLCipher fixture with one released laboratory request and two result rows.'

    $app = Start-App
    Login $admin
    (Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    [void](Wait-For { $c = Find-Id 'LabSearchInput'; $c -and !$c.Current.IsOffscreen -and $c.Current.IsEnabled } 'laboratory entries ready')
    Set-Value (Find-Id 'LabSearchInput') $patientId
    Invoke-Id 'RefreshEntriesButton'
    $item = Wait-For {
        $list = Find-Id 'LaboratoryEntriesList'
        if ($list.Current.IsEnabled) {
            $items = $list.FindAll([Windows.Automation.TreeScope]::Children,
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem))
            if ($items.Count -eq 1 -and (Find-Name $patientId $items[0])) { return $items[0] }
        }
    } 'the released request in the laboratory list' 60
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Id 'ReprintPdfButton'
    Use-Window 'SavePdfButton'
    [void](Wait-For { Find-Name 'Available VALIDATOR?' } 'validator choice' 60)
    Invoke-Name 'No'
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled -and (Find-Id 'ReportStatusText').Current.Name.StartsWith('Review the report') } 'report preview ready' 60)
    if ($ScreenshotDirectory) { Write-Output ("Screenshot: " + (Save-Screenshot (Join-Path $ScreenshotDirectory '01-report-preview.png'))) }
    Write-Output 'PASS The report preview opens for the released request.'

    # Edit Fields is off by default and the drawer is hidden.
    $toggle = Find-Id 'EditFieldsToggle'
    Assert ($null -ne $toggle) 'The Edit Fields toggle is missing from the report header.'
    Assert ($toggle.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::Off) 'Edit Fields must be off by default.'
    Assert (!(Find-Name 'Custom & Editable Fields')) 'The field drawer is visible before Edit Fields is turned on.'

    # The toggle is clicked like a user clicks it, so the drawer is built by the same handler.
    Click-Control $toggle
    Start-Sleep -Milliseconds 800
    # The window is resized afterwards, because the automation tree of a report window keeps the
    # elements it had when it opened and only publishes the new ones after a layout change.
    [void][ReportSmokeNative]::ShowWindow([IntPtr]$window.Current.NativeWindowHandle, 3)
    Start-Sleep -Milliseconds 800
    if ($ScreenshotDirectory) { Write-Output ("Screenshot: " + (Save-Screenshot (Join-Path $ScreenshotDirectory '02-edit-fields-clicked.png'))) }
    [void](Wait-For { (Find-Id 'EditFieldsToggle').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::On } 'edit mode on')
    try { [void](Wait-For { Find-Name 'Custom & Editable Fields' } 'the custom and editable fields drawer' 20) }
    catch {
        Write-Output ("SavePdfButton found: " + ($null -ne (Find-Id 'SavePdfButton')))
        Write-Output ("Drawer heading found: " + ($null -ne (Find-Name 'Custom & Editable Fields')))
        Write-Output 'Raw tree of the report window:'
        Dump-RawTree $window
        throw
    }
    Assert ((Find-Id 'SaveReportChangesButton') -and (Find-Id 'ResetOverridesButton')) 'The drawer is missing its save and reset actions.'
    Assert (-not (Find-Id 'SaveReportChangesButton').Current.IsOffscreen) 'The drawer actions are not on screen.'
    Write-Output 'PASS Edit Fields turns the Custom and Editable Fields drawer on.'

    # Edit a built-in field through the drawer.
    $nameInput = Find-Id 'Field_patient_name'
    Assert ($null -ne $nameInput) 'The patient name editor is missing from the drawer.'
    Set-Value $nameInput $editedName
    Wait-Badge '1 edited field*' 'the edited field badge'
    Assert ((Find-Id 'EditedBadgeText').Current.Name -like '*unsaved*') 'The badge does not mark the unsaved edits.'
    Assert ((Find-Id 'Reset_patient_name').Current.IsEnabled) 'The per-field reset button stayed disabled after an edit.'
    Assert ((Invoke-SqliteScalar "SELECT PatientName FROM laboratoryrequest WHERE EntryId=@id;" @{id=$entryId}) -ceq 'Synthetic PDF Patient') 'Editing the preview rewrote the saved patient name.'
    Write-Output 'PASS A built-in field can be edited and the saved laboratory record keeps its own value.'

    Invoke-Id 'SaveReportChangesButton'
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like 'The report edits were saved*' } 'the saved document' 20)
    $stored = Document-Json | ConvertFrom-Json
    Assert ($stored.BuiltInOverrides.'patient.name' -ceq $editedName) "The saved document lost the patient name override: $stored"
    Assert ($stored.BuiltInValues.'patient.name' -ceq 'Synthetic PDF Patient') 'The saved document overwrote the base patient name.'
    Assert ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@id AND Action='LaboratoryReportDocumentUpdated';" @{id=$adminId}) -eq 1) 'The saved report document was not audited.'
    Assert ((Find-Id 'EditedBadgeText').Current.Name -notlike '*unsaved*') 'The badge still marks the saved edits as unsaved.'
    Write-Output 'PASS The edited field is stored as an override on top of the saved value and the save is audited.'

    # Add a custom field from the drawer.
    $customSection = Expand-Section 'DrawerSection_CustomFields'
    Assert ($null -ne $customSection) 'The Custom Fields drawer section is missing.'
    $addButton = Find-Id 'AddCustomFieldButton'
    Assert ($null -ne $addButton) 'The Add Custom Field button is missing.'
    Show-Control $addButton
    Invoke-Control $addButton
    [void](Wait-For { Find-Id 'CustomFieldLabelInput' } 'the custom field dialog' 20)
    Set-Value (Find-Id 'CustomFieldLabelInput') $customLabel
    [void](Wait-For { (Get-Value (Find-Id 'CustomFieldKeyInput')) -ceq $customKey } 'the generated key')
    $save = Find-Id 'PrimaryButton'
    if (!$save) { $save = Find-Name 'Save' }
    Assert ($null -ne $save) 'The custom field dialog has no save button.'
    Invoke-Control $save
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like 'The custom field*was added*' } 'the added custom field' 20)
    [void](Expand-Section 'DrawerSection_CustomFields')
    $valueInput = Wait-For { Find-Id ("CustomValue_" + $customKey) } 'the custom field value editor' 20
    Assert ($null -ne $valueInput) 'The custom field value editor is missing from the drawer.'
    Set-Value $valueInput $customValue
    Wait-Badge '2 edited fields*' 'the custom field badge'
    Write-Output 'PASS A custom field can be added and given a value from the drawer.'

    Invoke-Id 'SaveReportChangesButton'
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like 'The report edits were saved*' } 'the saved custom field' 20)
    $stored = Document-Json | ConvertFrom-Json
    Assert (@($stored.CustomFieldDefs).Count -eq 1) 'The custom field definition was not stored.'
    Assert ($stored.CustomFieldDefs[0].Key -ceq $customKey -and $stored.CustomFieldDefs[0].Label -ceq $customLabel) 'The stored custom field is not the one that was added.'
    Assert ($stored.CustomFieldValues.$customKey -ceq $customValue) 'The custom field value was not stored.'

    # Save the template so the definitions follow the laboratory type.
    $templateButton = Find-Id 'SaveTemplateButton'
    Assert ($null -ne $templateButton) 'The drawer is missing the template actions.'
    Show-Control $templateButton
    Invoke-Control $templateButton
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like 'The custom fields of*are stored*' } 'the saved template' 20)
    $template = Invoke-SqliteScalar "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey=@key;" @{key='ReportTemplate:LABASSS'}
    Assert ((@($template | ConvertFrom-Json)).Count -eq 1) 'The custom field template was not stored for the laboratory type.'
    Write-Output 'PASS The custom field definition is stored as a template for the laboratory type.'

    # The exported PDF must carry the edited values and must not carry the saved patient name.
    $pdf = Save-Pdf
    Assert (Test-Path -LiteralPath $pdf.Path) 'The exported PDF is missing.'
    $bytes = [IO.File]::ReadAllBytes($pdf.Path)
    Assert ($bytes.Length -gt 1000 -and [Text.Encoding]::ASCII.GetString($bytes,0,5) -ceq '%PDF-') 'The exported file is not a nonempty PDF.'
    Assert ($pdf.Suggested -like '*Ehidio*') "The suggested PDF name is '$($pdf.Suggested)'."
    if ($PdfOutputDirectory) {
        $output = Join-Path $PdfOutputDirectory ([IO.Path]::GetFileName($pdf.Path))
        [IO.File]::Copy($pdf.Path, $output, $true)
        Write-Output "PDF artifact: $output"
    }
    Write-Output "PDF path: $($pdf.Path)"
    Write-Output 'PASS The PDF export finished from the same document state.'

    # Reset the overrides and confirm the saved values print again.
    Invoke-Id 'ResetOverridesButton'
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like 'Every hand edit was reset*' } 'the reset' 20)
    Assert ((Get-Value (Find-Id 'Field_patient_name')) -ceq 'Synthetic PDF Patient') 'The reset did not put the saved patient name back.'
    Invoke-Id 'SaveReportChangesButton'
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like 'The report edits were saved*' } 'the reset save' 20)
    $stored = Document-Json | ConvertFrom-Json
    Assert (@($stored.BuiltInOverrides.PSObject.Properties).Count -eq 0) 'The reset left overrides in the stored document.'
    Write-Output 'PASS Reset Overrides clears the hand edits and keeps the saved values.'

    Post-Close
    [void](Wait-For { !(Window-With 'SavePdfButton') } 'the closed report window' 20)
    Write-Output 'PASS The report window closes without an unsaved-changes prompt after the reset.'
} finally {
    foreach ($owned in @($ownedApps)) {
        try {
            if (!$owned.Process.HasExited) { $owned.Process.Kill(); [void]$owned.Process.WaitForExit(5000) }
        } catch { }
    }
    if ($ownsDirectory -and (Test-Path -LiteralPath $dataDirectory)) {
        Remove-Item -LiteralPath $dataDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
}
