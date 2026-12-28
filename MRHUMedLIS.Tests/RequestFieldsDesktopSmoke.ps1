param(
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe'),
    [string]$HarnessPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.SessionTests/bin/Debug/net10.0-windows/MRHUMedLIS.SessionTests.dll'),
    [string]$ScreenshotDirectory
)
# Drives the Patient Laboratory Request page on an isolated database. Laboratory staff read the page with the
# wordings it was built with and have no way to change them. The vendor super.admin account opens the manager on
# its own tab, where only the letterhead lines of the page are offered -- the tab name, section headings, field
# labels and notes print the wording the application ships with -- renames four of them, saves them, and the very
# next staff session reads the renamed letterhead. One row is reset on its own, a chosen seal replaces the shipped
# one through the image picker and returns after a reset, and Reset Letterhead puts those lines back while a rename
# stored for any other part of the page keeps printing. The same card holds the start of this workstation's Patient
# IDs, which the vendor may change to their own clinic's, and a new start re-heads the identifiers the workstation
# already saved while every other one stands. Apart from two seeded fixture rows, which are taken out again before the
# run ends, no laboratory record, account row or schema object is touched by any of it.
$ErrorActionPreference = 'Stop'
$AppPath = [IO.Path]::GetFullPath($AppPath)
$HarnessPath = [IO.Path]::GetFullPath($HarnessPath)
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
if (!('RequestSmokeNative' -as [type])) {
    Add-Type -TypeDefinition @'
public static class RequestSmokeNative {
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetAncestor(System.IntPtr h, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError=true)] public static extern bool PostMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT r);
}
'@
}
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$runId = [Guid]::NewGuid().ToString('N')
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
$dataDirectory = Join-Path $tempRoot ('MRHURequestFields_' + $runId)
$ownedApps = [Collections.Generic.List[object]]::new()
$process = $window = $secret = $null
$ownsDirectory = $false
$staff = $null
$logoDirectory = Join-Path $dataDirectory 'Letterhead'
$storedLogo = Join-Path $logoDirectory 'letterhead-municipality.img'
$prefix = 'patient_request_field.'

# Only the letterhead lines of the page are offered on the manager, so every rename this run makes comes from that group.
$municipalityKey = 'letterhead.municipality'; $officeKey = 'letterhead.office'
$addressKey = 'letterhead.address'; $clinicKey = 'letterhead.clinic'
$designedMunicipality = 'Municipality of Malungon'
$designedOffice = 'Municipal Health Office'
$designedAddress = 'Imelda St., Poblacion, Malungon, Sarangani Province'
$designedClinic = 'MALUNGON RHU CLINICAL LABORATORY'
$designedEmail = 'malungon.mho@gmail.com'
$renamedMunicipality = 'Municipality of Smokeville'
$renamedOffice = 'Regional Health Office'
$renamedAddress = 'Smoke Street 1, Poblacion, Smokeville'
$renamedClinic = 'SMOKE RHU CLINICAL LABORATORY'
# The groups the manager no longer offers. Their wordings still print on the page, but nobody can rename them here.
$hiddenRows = @('RequestField_page_title', 'RequestField_band_patientInformation', 'RequestField_field_firstName',
    'RequestField_column_test', 'RequestField_note_footer')
$hiddenGroups = @('Name of the page', 'Section headings', 'Patient information fields', 'Request and test rows', 'Guidance notes')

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
# The card is built after the window opened, and a WinUI 3 window publishes those elements in the raw view only.
function Find-Id([string]$id, $parent = $script:window) {
    if ($null -eq $parent) { return $null }
    $found = $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
    if ($found) { return $found }
    Find-Raw $parent { param($element) $element.Current.AutomationId -ceq $id }
}
function Find-Name([string]$name, $parent = $script:window) {
    if ($null -eq $parent) { return $null }
    $found = $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
    if ($found) { return $found }
    Find-Raw $parent { param($element) $element.Current.Name -ceq $name }
}
# Windows PowerShell decodes this file as ANSI, so a literal dash cannot be matched by exact name.
function Find-NameLike([string]$pattern, $parent = $script:window) {
    if ($null -eq $parent) { return $null }
    Find-Raw $parent { param($element) $element.Current.Name -like $pattern }
}
function Dump-Names($parent = $script:window) {
    Find-Raw $parent { param($element)
        if ($element.Current.Name -and $element.Current.Name -clike '*built with*') {
            Write-Output ("caption name={0}" -f $element.Current.Name)
        }
        $false
    }
}
function Dump-RawTree($root, [int]$depth = 0) {
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $child = $walker.GetFirstChild($root)
    while ($child) {
        $state = $child.Current
        Write-Output ("{0}{1} | id={2} | name={3} | offscreen={4}" -f ('  ' * $depth),
            $state.ControlType.ProgrammaticName, $state.AutomationId, $state.Name, $state.IsOffscreen)
        Dump-RawTree $child ($depth + 1)
        $child = $walker.GetNextSibling($child)
    }
}
function App-Windows($app = $script:process) {
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id))
}
function Window-With([string]$id, $app = $script:process) {
    # A window the workstation dismissed keeps publishing its control tree for a moment after it is gone, and the hand
    # taken to that corpse reads an empty rectangle that no capture can be cut from, so only a window the desktop is
    # really showing answers here. The handoff waits, so a page that arrives a second later is the one that is followed.
    foreach ($candidate in (App-Windows $app)) {
        try {
            if (!([RequestSmokeNative]::IsWindowVisible([IntPtr]$candidate.Current.NativeWindowHandle))) { continue }
            if (Find-Id $id $candidate) { return $candidate }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
    }
}
function Use-Window([string]$id, $app = $script:process) {
    $script:process = $app
    $script:window = Wait-For { Window-With $id $app } "owned window containing $id" 60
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
function Assert-OwnedControl($control) {
    Assert ($null -ne $control -and $null -ne $script:window) 'Required control/window is missing.'
    Assert ($control.Current.ProcessId -eq $process.Id -and $window.Current.ProcessId -eq $process.Id) 'Refusing input to an unrelated process.'
}
function Focus-Control($control) {
    Assert-OwnedControl $control
    $window.SetFocus()
    [void][RequestSmokeNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    $control.SetFocus()
}
function Get-Value($control) { $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Show-Control($control) {
    if (!$control.Current.IsOffscreen) { return }
    try { $control.GetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern).ScrollIntoView() } catch { }
    Start-Sleep -Milliseconds 120
    if (!$control.Current.IsOffscreen) { return }
    # One scroll request cannot be trusted, so the outermost scrollable viewer of the element is walked and asked
    # again in steps until the element itself reports that it is on screen.
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $scroll = $null
    $node = $walker.GetParent($control)
    while ($node) {
        $pattern = $null
        try { if ($node.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern)) { $scroll = $pattern } } catch { }
        $node = $walker.GetParent($node)
    }
    if (!$scroll) { return }
    for ($percent = 0; $percent -le 100; $percent += 5) {
        try { $scroll.SetScrollPercent(0, $percent) } catch { }
        Start-Sleep -Milliseconds 120
        if (!$control.Current.IsOffscreen) { return }
    }
}
function Set-Value($control, [string]$value) {
    Assert-OwnedControl $control
    Show-Control $control
    $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
    [void](Wait-For { (Get-Value $control) -ceq $value } "value readback of '$value'")
}
function Invoke-Control($control) {
    Assert-OwnedControl $control
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Invoke-Id([string]$id) {
    Invoke-Control (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id")
}
function Toggle-State($control) { $control.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState }
function Click-Control($control) {
    Assert-OwnedControl $control
    $rect = $control.Current.BoundingRectangle
    Assert ($rect.Width -gt 0 -and $rect.Height -gt 0) 'The control has no visible area to click.'
    $frame = New-Object RequestSmokeNative+RECT
    Assert ([RequestSmokeNative]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$frame)) 'The window rectangle could not be read.'
    $x = [int]($rect.Left + $rect.Width / 2)
    $y = [int]($rect.Top + $rect.Height / 2)
    Assert ($x -ge $frame.Left -and $x -le $frame.Right -and $y -ge $frame.Top -and $y -le $frame.Bottom) 'The middle of the control falls outside the owned window.'
    [void][RequestSmokeNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    [void][RequestSmokeNative]::SetCursorPos($x, $y)
    [RequestSmokeNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    [RequestSmokeNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    [void][RequestSmokeNative]::SetCursorPos(30, 30)
}
function Invoke-OwnedSql([string]$Sql, $parameters = @{}) {
    Assert ($ownsDirectory -and $env:MRHUMEDLIS_DATA_DIRECTORY -ceq $dataDirectory -and
        (Test-Path -LiteralPath $dataDirectory -PathType Container)) 'Refusing SQL outside this run''s disposable database.'
    Invoke-SqliteScalar $Sql $parameters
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
function Ready {
    [void](Wait-For { $c = Find-Id 'AdminStatusText'; $c -and $c.Current.Name -eq 'Ready' -and (Find-Id 'AdminSignOutButton').Current.IsEnabled } 'administrator ready' 60)
}
function Login($account, [string]$landing = 'AdminSignOutButton') {
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'login ready')
    Set-Value (Wait-For { Find-Id 'UsernameInput' } 'username box') $account.Name
    $show = (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($show.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $show.Toggle() }
    Set-Value (Wait-For { Find-Id 'PasswordRevealInput' } 'password box') $account.Password
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $captcha = ($texts | Where-Object { !$_.Current.IsOffscreen -and $_.Current.Name -cmatch '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Assert ($captcha -cmatch '^[A-Z2-9]{5}$') 'Expected five visible captcha characters in the owned login window.'
    Set-Value (Wait-For { Find-Id 'CaptchaInput' } 'captcha box') $captcha
    Invoke-Id 'LoginButton'
    try { Use-Window $landing } catch {
        Write-Output "The sign in never reached the window holding $landing. What the owned windows show:"
        foreach ($candidate in @(App-Windows)) {
            Write-Output '--- window ---'
            try { Dump-Controls $candidate } catch { Write-Output '(window gone)' }
        }
        throw
    }
    if ($landing -ne 'AdminSignOutButton') {
        # Laboratory staff land on the request page, which names the account that is encoding.
        [void](Wait-For { $c = Find-Id $landing; $c -and $c.Current.IsEnabled } 'laboratory entry ready' 60)
        # The entry page opens on its Laboratory Dashboard now, so bring the request form forward for the wording checks.
        [void](Wait-For {
            if (Find-Name 'Resume saved entry?') { return $true }
            $tab = Find-Id 'RequestEntryTab'
            $tab -and $tab.Current.IsEnabled
        } 'entry page interactive' 30)
        if (!(Find-Name 'Resume saved entry?')) {
            Show-RequestForm 'LetterheadClinicText'
        }
        # The encoding line prints the account's display name, not its login.
        $shown = if ($account.Display) { $account.Display } else { $account.Name }
        Assert ((Find-Id 'EnteredByText').Current.Name.Contains($shown)) "Unexpected laboratory entry account: $shown"
        return
    }
    Ready
    Assert ((Find-Id 'AdminIdentityText').Current.Name.Contains($account.Name)) 'Unexpected logged-in account.'
}
function Sign-Out([string]$id) { Invoke-Id $id; Use-Window 'LoginButton' }
function Enter-SuperAdminPage {
    # The manager belongs to super.admin alone, so the card is only reachable through that session.
    $tab = Wait-For { $t = Find-Id 'SuperAdminTab'; if ($t -and !$t.Current.IsOffscreen) { $t } } 'the super.admin tab' 30
    Focus-Control $tab
    # A WinUI toggle button runs its section handler only for a real pointer click, and that handler is what
    # loads the card, so the tab is clicked the way an operator clicks it.
    Click-Control $tab
    Ready
    if ((Toggle-State (Find-Id 'SuperAdminTab')) -ne [Windows.Automation.ToggleState]::On) {
        (Find-Id 'SuperAdminTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Ready
    }
    Assert ((Toggle-State (Find-Id 'SuperAdminTab')) -eq [Windows.Automation.ToggleState]::On) 'The super.admin tab did not open.'
    Wait-Card
}
function Wait-Card {
    try { [void](Wait-For { Find-Id (Field-Id $municipalityKey) } 'the request field manager' 30) }
    catch { Write-Output 'Controls of the super.admin window:'; Dump-Controls $window; throw }
}
function Dump-Controls($root) {
    foreach ($child in $root.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)) {
        $state = $child.Current
        Write-Output ("{0} | id={1} | name={2} | offscreen={3}" -f $state.ControlType.ProgrammaticName, $state.AutomationId, $state.Name, $state.IsOffscreen)
    }
}
function Field-Id([string]$key) { 'RequestField_' + ($key -replace '\.','_') }
function Get-FieldWording([string]$key) { Get-Value (Wait-For { Find-Id (Field-Id $key) } "wording box of $key" 20) }
function Set-FieldWording([string]$key, [string]$value) {
    $box = Wait-For { $c = Find-Id (Field-Id $key); if ($c -and $c.Current.IsEnabled) { $c } } "enabled wording box of $key" 20
    Set-Value $box $value
}
function Manager-Status { (Find-Id 'RequestFieldsResultText').Current.Name }
function Wait-ManagerStatus([string]$pattern, [string]$description, [int]$seconds = 30) {
    try { [void](Wait-For { $c = Find-Id 'RequestFieldsResultText'; $c -and $c.Current.Name -like $pattern } $description $seconds) }
    catch { Write-Output ("The manager reported: " + (Manager-Status)); throw }
    Manager-Status
}
function Entry-Text([string]$id) { (Wait-For { $c = Find-Id $id; if ($c) { $c } } "request page element $id" 20).Current.Name }
function Stored-Count { [int](Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = @prefix;" @{prefix=$prefix}) }
function Save-Shot([string]$name) {
    if (!$ScreenshotDirectory) { return }
    Assert ($window.Current.ProcessId -eq $process.Id) 'Refusing to capture an unrelated window.'
    Write-Output ("Screenshot: " + (Join-Path $ScreenshotDirectory $name))
    $rect = New-Object RequestSmokeNative+RECT
    Assert ([RequestSmokeNative]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$rect)) 'The window rectangle could not be read.'
    $bitmap = New-Object System.Drawing.Bitmap ($rect.Right - $rect.Left), ($rect.Bottom - $rect.Top)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
        $bitmap.Save((Join-Path $ScreenshotDirectory $name), [System.Drawing.Imaging.ImageFormat]::Png)
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}
# What the pages paint for the seal. An Image publishes no wording to automation, and the automation rectangle of one
# element does not agree with the coordinates a screen capture takes, so the whole window is read the way Save-Shot
# reads it and the artwork is proved by how much of it carries the colour this run chose for the seal.
function Count-Window-Chosen {
    Assert ($window.Current.ProcessId -eq $process.Id) 'Refusing to capture an unrelated window.'
    [void][RequestSmokeNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    Start-Sleep -Milliseconds 150
    $rect = New-Object RequestSmokeNative+RECT
    Assert ([RequestSmokeNative]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$rect)) 'The window rectangle could not be read.'
    $bitmap = New-Object System.Drawing.Bitmap ($rect.Right - $rect.Left), ($rect.Bottom - $rect.Top)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $found = 0
    try {
        $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
        $area = New-Object System.Drawing.Rectangle 0, 0, $bitmap.Width, $bitmap.Height
        $data = $bitmap.LockBits($area, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
        try {
            $stride = [Math]::Abs($data.Stride)
            $bytes = New-Object byte[] ($stride * $bitmap.Height)
            [Runtime.InteropServices.Marshal]::Copy($data.Scan0, $bytes, 0, $bytes.Length)
            for ($row = 0; $row -lt $bitmap.Height; $row += 3) {
                $line = $row * $stride
                for ($column = 0; $column -lt $bitmap.Width; $column += 3) {
                    $offset = $line + $column * 3
                    if ([Math]::Abs($bytes[$offset + 2] - 30) -le 14 -and [Math]::Abs($bytes[$offset + 1] - 120) -le 14 `
                            -and [Math]::Abs($bytes[$offset] - 200) -le 14) { $found++ }
                }
            }
        } finally { [void]$bitmap.UnlockBits($data) }
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
    $found
}
# Chosen-seal pixels a page shows while it paints the shipped artwork: none, because the shipped seal is a drawing and
# carries no flat field of this colour. A page that shows the chosen seal paints hundreds of them.
function Wait-Window-Seal([bool]$chosen, [string]$description, [int]$seconds = 20) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $seen = -1
    while ($true) {
        $seen = Count-Window-Chosen
        if ($chosen -and $seen -ge 40) { return $seen }
        if (!$chosen -and $seen -lt 10) { return $seen }
        if ($timer.Elapsed.TotalSeconds -ge $seconds) { Write-Output ("Chosen-seal pixels: $seen. Timed out after ${seconds}s: $description"); return $seen }
        Start-Sleep -Milliseconds 500
    }
}
# The image picker is a Windows dialog, so it is found among the windows this run owns and answered there.
function Choose-File([string]$path) {
    $mainHandle = [IntPtr]$window.Current.NativeWindowHandle
    $wanted = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'File name:'),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
    $picker = Wait-For {
        foreach ($candidate in [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition)) {
            if ($candidate.Current.ProcessId -ne $process.Id -and
                [RequestSmokeNative]::GetAncestor([IntPtr]$candidate.Current.NativeWindowHandle, 2) -ne $mainHandle) { continue }
            $edit = $candidate.FindFirst([Windows.Automation.TreeScope]::Descendants, $wanted)
            if ($edit -and $edit.Current.IsEnabled -and !$edit.Current.IsOffscreen) {
                $handle = [RequestSmokeNative]::GetAncestor([IntPtr]$edit.Current.NativeWindowHandle, 2)
                if ($handle -ne [IntPtr]::Zero) { return @{ Window=[Windows.Automation.AutomationElement]::FromHandle($handle); Edit=$edit } }
            }
        }
    } 'the owned image picker' 60
    $picker.Edit.SetFocus()
    # The shell rolls back a value that automation merely set, so the path is typed while the dialog owns the
    # foreground, which is the only way it commits the file it will return.
    $dialogHandle = [IntPtr]$picker.Window.Current.NativeWindowHandle
    $escaped = $path -replace '([+^%~()\[\]{}])', '{$1}'
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        Assert ([RequestSmokeNative]::SetForegroundWindow($dialogHandle)) 'The owned image picker could not take the foreground.'
        $picker.Edit.SetFocus()
        Start-Sleep -Milliseconds 300
        [Windows.Forms.SendKeys]::SendWait('^a{BS}')
        [Windows.Forms.SendKeys]::SendWait($escaped)
        Start-Sleep -Milliseconds 400
        [Windows.Forms.SendKeys]::SendWait('{ENTER}')
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($timer.Elapsed.TotalSeconds -lt 15 -and [RequestSmokeNative]::IsWindow($dialogHandle)) { Start-Sleep -Milliseconds 200 }
        if (![RequestSmokeNative]::IsWindow($dialogHandle)) { break }
        Write-Output "Attempt ${attempt} left the image picker open on: $path"
    }
    Assert (![RequestSmokeNative]::IsWindow($dialogHandle)) 'The owned image picker never accepted the typed path.'
    $script:window = Wait-For { Window-With 'SaveRequestFieldsButton' } 'the manager window again' 30
}

try {
    Assert (!(Test-Path -LiteralPath $dataDirectory)) 'Unique temporary directory already exists.'
    [void][IO.Directory]::CreateDirectory($dataDirectory)
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $databasePath = [IO.Path]::GetFullPath((Invoke-OwnedSql "SELECT file FROM pragma_database_list WHERE name='main';"))
    Assert ([IO.Path]::GetDirectoryName($databasePath) -ieq $dataDirectory) 'Harness did not use the isolated database.'

    $staffName = 'request_mls_' + $runId
    $staffPassword = 'Mls!26-' + [Guid]::NewGuid().ToString('N')
    $staffId = [int](Invoke-OwnedSql @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Request','Synthetic',@email,@hash,RoleId,'Active'
FROM Roles WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' RETURNING Id;
'@ @{name=$staffName;email=($staffName + '@example.invalid');hash=[BCrypt.Net.BCrypt]::HashPassword($staffPassword,12)})
    Assert ($staffId -gt 0) 'Generated laboratory staff account creation failed.'
    $staff = [pscustomobject]@{ Id=$staffId; Name=$staffName; Password=$staffPassword; Display='Request Synthetic' }
    Write-Output 'PASS Isolated SQLCipher fixture with one laboratory staff account and no renamed wording.'

    $app = Start-App
    # The schema and the account list are snapshotted once the application has migrated the database itself.
    $schemaBefore = Invoke-OwnedSql "SELECT group_concat(name, '|') FROM (SELECT name FROM sqlite_master ORDER BY name);"
    $usersBefore = [int](Invoke-OwnedSql "SELECT COUNT(*) FROM Users;")

    # The page first reads exactly as it was built, and the manager is nowhere in reach of laboratory staff.
    Login $staff 'SignOutButton'
    Assert ((Entry-Text 'LetterheadMunicipalityText') -ceq $designedMunicipality) 'The letterhead does not carry its designed municipality line.'
    Assert ((Entry-Text 'LetterheadClinicText') -ceq $designedClinic) 'The letterhead does not carry its designed clinic line.'
    Assert ((Entry-Text 'LetterheadAddressText') -ceq $designedAddress) 'The letterhead does not carry its designed address line.'
    Assert ((Entry-Text 'LetterheadOfficeText') -ceq $designedOffice) 'The letterhead does not carry its designed office line.'
    Assert (!(Find-Id 'RequestField_letterhead_municipality') -and !(Find-Id 'SuperAdminTab')) 'Laboratory staff can reach the field manager.'
    Assert ((Entry-Text 'DraftNoticeText') -like 'Draft request and findings only*') 'The page notice is not the designed one.'
    Write-Output 'PASS Laboratory staff read the request page with the wordings it was built with.'
    Sign-Out 'SignOutButton'

    # The app creates the vendor-only super.admin account on start; this run gives that row a disposable password.
    $superAdminPassword = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    Assert ((Invoke-OwnedSql @'
UPDATE Users SET PasswordHash=@hash
WHERE Username COLLATE BINARY='super.admin' AND RoleId=(SELECT RoleId FROM Roles WHERE RoleName='Superuser') AND AccountStatus='Active';
SELECT changes();
'@ @{hash=[BCrypt.Net.BCrypt]::HashPassword($superAdminPassword,12)}) -eq 1) 'The app must create the active super.admin account on start.'
    $superUserId = [int](Invoke-OwnedSql "SELECT Id FROM Users WHERE Username COLLATE BINARY='super.admin';")
    Login ([pscustomobject]@{ Id=$superUserId; Name='super.admin'; Password=$superAdminPassword })
    Enter-SuperAdminPage
    Assert ((Get-FieldWording $municipalityKey) -ceq $designedMunicipality) 'The manager does not start from the wording the page was built with.'
    Assert ((Get-FieldWording $officeKey) -ceq $designedOffice) 'A letterhead office line is missing from the manager.'
    Assert ((Get-FieldWording $addressKey) -ceq $designedAddress) 'A letterhead address line is missing from the manager.'
    Assert ((Get-FieldWording $clinicKey) -ceq $designedClinic) 'A letterhead clinic line is missing from the manager.'
    # The withdrawn groups are gone from the card rather than merely scrolled past, so a stored rename cannot hide on a
    # row nobody can reach any more.
    Assert ((Find-Name 'Letterhead of the page') -ne $null) 'The letterhead group does not head the manager.'
    foreach ($group in $hiddenGroups) { Assert ((Find-Name $group) -eq $null) "The withdrawn group $group still heads the manager." }
    foreach ($row in $hiddenRows) { Assert ((Find-Id $row) -eq $null) "The withdrawn wording $row is still offered on the manager." }
    Assert (!(Find-Id 'SaveRequestFieldsButton').Current.IsEnabled) 'Saving without a change must not be offered.'
    Assert (!(Find-Id ('RequestFieldReset_' + ($officeKey -replace '\.','_'))).Current.IsEnabled) 'A line that was never renamed cannot be reset.'
    Assert ((Find-Id 'RequestLogoState_municipality').Current.Name -ceq 'Shows MALUNGON.png, the image shipped with the application.') `
        'The seal row does not name the shipped image.'
    Assert (!(Find-Id 'RequestLogoReset_municipality').Current.IsEnabled) 'The shipped seal cannot be reset before it is replaced.'
    Save-Shot '01-manager-designed-wordings.png'
    Write-Output 'PASS The manager offers the letterhead lines of the page with their designed wording and nothing else.'

    # Four letterhead lines are renamed at once, and the manager says what it saved.
    Set-FieldWording $municipalityKey $renamedMunicipality
    Set-FieldWording $officeKey $renamedOffice
    Set-FieldWording $addressKey $renamedAddress
    Set-FieldWording $clinicKey $renamedClinic
    [void](Wait-For { (Find-Id 'SaveRequestFieldsButton').Current.IsEnabled } 'the save action to wake' 20)
    Assert ((Find-Id ('RequestFieldReset_' + ($municipalityKey -replace '\.','_'))).Current.IsEnabled) 'A staged rename cannot be reset.'
    Invoke-Id 'SaveRequestFieldsButton'
    $saved = Wait-ManagerStatus '4 wordings were saved*' 'the manager to report four saved wordings'
    Assert ($saved -like '*opens after this shows them*') "The save notice does not say when the page changes: $saved"
    Assert ((Stored-Count) -eq 4) 'Each renamed line stores its own settings row.'
    $audit = [string](Invoke-OwnedSql "SELECT Details FROM ActivityLog WHERE Action = 'PatientRequestFieldsUpdated' ORDER BY Id DESC LIMIT 1;")
    Assert ($audit -clike ('*' + $renamedMunicipality + '*')) "The audit line does not name the new municipality line: $audit"
    Assert ($audit -clike '*Municipality line*') "The audit line does not name the row: $audit"
    Write-Output 'PASS The vendor account saves four wordings of the page in one audited change.'

    # The renamed page is what the next laboratory staff session shows.
    Sign-Out 'AdminSignOutButton'
    Login $staff 'SignOutButton'
    Assert ((Entry-Text 'LetterheadMunicipalityText') -ceq $renamedMunicipality) 'The municipality line kept its designed text instead of the rename.'
    Assert ((Entry-Text 'LetterheadClinicText') -ceq $renamedClinic) 'The letterhead clinic line was not renamed on the page.'
    Assert ((Entry-Text 'LetterheadAddressText') -ceq $renamedAddress) 'The letterhead address line was not renamed on the page.'
    Assert ((Entry-Text 'LetterheadOfficeText') -ceq $renamedOffice) 'The letterhead office line was not renamed on the page.'
    Assert ((Entry-Text 'LetterheadEmailText') -ceq $designedEmail) 'An untouched letterhead line lost its designed wording.'
    # The groups the manager no longer offers still print the wording the application was built with.
    Assert ((Entry-Text 'RequestEntryTab') -ceq 'Patient Laboratory Request') 'The request tab name is not the wording the application ships with.'
    Assert ((Entry-Text 'PatientInformationBandText') -ceq 'PATIENT INFORMATION') 'The patient section heading is not the wording the application ships with.'
    Save-Shot '02-staff-renamed-page.png'
    Write-Output 'PASS A renamed request page prints the new wordings for the staff who encodes it.'
    Sign-Out 'SignOutButton'

    # The manager echoes what was saved, and one row goes back on its own.
    Login ([pscustomobject]@{ Id=$superUserId; Name='super.admin'; Password=$superAdminPassword })
    Enter-SuperAdminPage
    Assert ((Get-FieldWording $municipalityKey) -ceq $renamedMunicipality) 'The manager forgets a stored rename.'
    $caption = Find-NameLike ('Municipality line*the page was built with*' + $designedMunicipality + '*')
    if (!$caption) { Dump-Names }
    Assert ($caption -ne $null) 'A renamed line stops telling the manager what the page was built with.'
    Invoke-Id ('RequestFieldReset_' + ($officeKey -replace '\.','_'))
    $reset = Wait-ManagerStatus 'Office line prints the wording the page was built with again*' 'one line to return to its designed wording'
    Assert ($reset -clike ('*' + 'Office line' + '*')) "The reset notice does not name the line: $reset"
    Assert ((Stored-Count) -eq 3) 'Resetting one line left more than one row behind.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = @key;" @{key=($prefix + $officeKey)}) -eq 0) `
        'The reset line kept its settings row.'
    Write-Output 'PASS One reset returns one line and leaves the other renames stored.'

    # A chosen image replaces the shipped seal on this workstation, then goes back through the same row.
    $sourcePng = Join-Path $dataDirectory 'chosen-seal.png'
    $bitmap = New-Object System.Drawing.Bitmap 40, 40
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.Clear([System.Drawing.Color]::FromArgb(255, 30, 120, 200)) } finally { $graphics.Dispose() }
    $bitmap.Save($sourcePng, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
    Invoke-Id 'RequestLogoPick_municipality'
    Choose-File $sourcePng
    $picked = Wait-ManagerStatus 'Municipality seal now shows on every page and in every report*' 'the chosen seal to be reported'
    Assert (Test-Path -LiteralPath $storedLogo) "The chosen image was not stored: $picked"
    Assert ((Find-Id 'RequestLogoState_municipality').Current.Name -ceq 'Shows the chosen image on this workstation.') `
        'The seal row does not report the chosen image.'
    Assert ((Find-Id 'RequestLogoReset_municipality').Current.IsEnabled) 'The chosen seal cannot be reset.'
    Assert ((Find-Id 'RequestLogoState_office').Current.Name -ceq 'Shows MRHU_Logo.png, the image shipped with the application.') `
        'A chosen seal reached the other letterhead slot.'
    # The seal reaches the pages nobody reopened: the dashboard holding the vendor card redraws while it stays open, the
    # login page reads the slot again as the vendor signs out to it, and the request form of the next operator paints it
    # in its own header. The icon file beside the seal is what a title bar, the taskbar and an Alt+Tab card read.
    $captionFile = Join-Path (Split-Path -Parent $storedLogo) 'caption.ico'
    [void](Wait-For { Test-Path $captionFile } 'the caption icon to follow the seal' 10)
    Assert ((Wait-Window-Seal $true 'the dashboard header to paint the chosen seal') -ge 40) `
        'The administrator header still paints the shipped seal after a new one was chosen.'
    Save-Shot '03-chosen-seal-admin.png'
    Sign-Out 'AdminSignOutButton'
    Assert ((Wait-Window-Seal $true 'the login page to paint the chosen seal') -ge 40) `
        'The login page still paints the shipped seal after a new one was chosen.'
    Save-Shot '04-chosen-seal-login.png'
    Login $staff 'SignOutButton'
    Assert ((Wait-Window-Seal $true 'the request page to paint the chosen seal') -ge 40) `
        'The request page still paints the shipped seal after a new one was chosen.'
    Save-Shot '05-chosen-seal-request.png'
    Sign-Out 'SignOutButton'
    Login ([pscustomobject]@{ Id=$superUserId; Name='super.admin'; Password=$superAdminPassword })
    Enter-SuperAdminPage
    Invoke-Id 'RequestLogoReset_municipality'
    [void](Wait-ManagerStatus 'Municipality seal shows MALUNGON.png again on every page and in every report*' 'the seal reset to be reported')
    Assert (!(Test-Path -LiteralPath $storedLogo)) 'Resetting the seal left the stored copy behind.'
    Assert (!(Test-Path -LiteralPath $captionFile)) 'Resetting the seal left the caption icon behind.'
    Assert ((Wait-Window-Seal $false 'the dashboard header to fall back to the shipped seal') -lt 10) `
        'The administrator header kept the chosen seal after it was reset.'
    Save-Shot '06-reset-seal-admin.png'
    Write-Output 'PASS A chosen image replaces the shipped seal on every page of this workstation and returns after a reset.'

    # The page still reads its wordings after the seal made a round trip, which is what the request page must survive.
    Sign-Out 'AdminSignOutButton'
    Login $staff 'SignOutButton'
    Assert ((Entry-Text 'LetterheadMunicipalityText') -ceq $renamedMunicipality) 'The seal round trip broke the renamed letterhead.'
    Assert ((Entry-Text 'LetterheadAddressText') -ceq $renamedAddress) 'A reset of one line took another rename with it.'
    Assert ((Entry-Text 'LetterheadOfficeText') -ceq $designedOffice) 'A reset line did not print its designed wording again.'
    Write-Output 'PASS The request page still reads its wordings after a seal is chosen and reset.'
    Sign-Out 'SignOutButton'

    # The head in front of a Patient ID names the clinic that issued it, so the vendor chooses it on this same card and
    # the choice moves the identifiers the workstation already saved. Two request rows are put into the fixture by hand
    # here, because nothing else this card does may write a laboratory record, and one of them carries another clinic's
    # head to show what the change leaves alone. Both are taken out again before the run ends.
    $seededId = 'MRHU-LABCLCH-SEED01'
    $foreignId = 'OTHR-LABCLCH-SEED02'
    $seededEntry = [int](Invoke-OwnedSql @'
INSERT INTO laboratoryrequest (PatientId, PatientName, FirstName, MiddleName, LastName, Suffix, PatientAddress, DateOfBirth,
    Sex, CivilStatus, PhysicianId, DateTimeReceived, Specimen, CreatedByUserId, LaboratoryCode, SerialNumber)
VALUES (@patientId, 'Seed Patient', 'Seed', '', 'Patient', '', 'Isolated test address', '2000-01-01', 'Female', 'Single',
    'Fixture physician', '2026-01-01 09:15:00', 'Blood', @creator, 'LABCLCH', 1) RETURNING EntryId;
'@ @{patientId=$seededId;creator=$staffId})
    [void](Invoke-OwnedSql @'
INSERT INTO laboratoryrequest (PatientId, PatientName, FirstName, MiddleName, LastName, Suffix, PatientAddress, DateOfBirth,
    Sex, CivilStatus, PhysicianId, DateTimeReceived, Specimen, CreatedByUserId, LaboratoryCode, SerialNumber)
VALUES (@patientId, 'Foreign Patient', 'Foreign', '', 'Patient', '', 'Isolated test address', '2000-01-01', 'Female', 'Single',
    'Fixture physician', '2026-01-01 09:15:00', 'Blood', @creator, 'LABCLCH', 2);
'@ @{patientId=$foreignId;creator=$staffId})
    Assert ($seededEntry -gt 0) 'Could not seed a saved Patient ID for the head change.'
    Login ([pscustomobject]@{ Id=$superUserId; Name='super.admin'; Password=$superAdminPassword })
    Enter-SuperAdminPage
    $prefixBox = Wait-For { Find-Id 'PatientPrefixInput' } 'the Patient ID start box' 20
    Assert ((Get-Value $prefixBox) -ceq 'MRHU') "The card does not start from the head the application ships with: $(Get-Value $prefixBox)"
    Assert (!(Find-Id 'SavePatientPrefixButton').Current.IsEnabled) 'Saving a head that was never typed over must not be offered.'
    Assert (!(Find-Id 'ResetPatientPrefixButton').Current.IsEnabled) 'The shipped head cannot be reset before another is chosen.'
    Set-Value $prefixBox 'M'
    Assert ((Find-Id 'PatientPrefixState').Current.Name -clike '*holds 2 to 8 characters*') `
        'A one-letter head is not refused for the length it is missing.'
    Assert (!(Find-Id 'SavePatientPrefixButton').Current.IsEnabled) 'An unusable head is offered for saving.'
    Set-Value $prefixBox 'ms hc'
    Assert ((Find-Id 'PatientPrefixState').Current.Name -clike '*carries letters only*') `
        'A head with a space in it is not refused for the letters it must read as.'
    Set-Value $prefixBox 'mshc'
    [void](Wait-For { (Find-Id 'SavePatientPrefixButton').Current.IsEnabled } 'the head save to wake' 20)
    Assert ((Find-Id 'PatientPrefixState').Current.Name -clike '*MSHC-LABURIA-*') `
        "The card does not show the identifier the typed head would issue: $((Find-Id 'PatientPrefixState').Current.Name)"
    Save-Shot '07-patient-id-start-card.png'
    Invoke-Id 'SavePatientPrefixButton'
    $headed = Wait-ManagerStatus 'MSHC now heads every Patient ID of this workstation*' 'the chosen head to be saved'
    Assert ($headed -clike '*1 saved identifier(s) were re-headed*') "The save does not count the identifier it moved: $headed"
    Assert ((Invoke-OwnedSql "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = 'patient_id.prefix';") -ceq 'MSHC') `
        'The chosen head is not the value stored.'
    Assert ((Stored-Count) -eq 3) 'Choosing a Patient ID head disturbed the renamed letterhead lines.'
    $audit = [string](Invoke-OwnedSql "SELECT Details FROM ActivityLog WHERE Action = 'PatientIdPrefixUpdated' ORDER BY Id DESC LIMIT 1;")
    Assert ($audit -clike '*MSHC*' -and $audit -clike '*1 saved identifier(s) re-headed*') "The audit line does not report the move: $audit"
    Assert ((Invoke-OwnedSql "SELECT PatientId FROM laboratoryrequest WHERE EntryId = @id;" @{id=$seededEntry}) -ceq 'MSHC-LABCLCH-SEED01') `
        'A saved Patient ID did not take the chosen head.'
    Assert ((Invoke-OwnedSql "SELECT PatientId FROM laboratoryrequest WHERE PatientName = 'Foreign Patient';") -ceq $foreignId) `
        'The head change moved an identifier this workstation never issued.'
    Assert ((Get-Value (Find-Id 'PatientPrefixInput')) -ceq 'MSHC') 'The card did not repaint the head it saved.'
    Assert (!(Find-Id 'SavePatientPrefixButton').Current.IsEnabled) 'The head that now stands is offered for saving again.'
    # The list the administrator reads is the same database, so a re-headed identifier shows there with its new start.
    $entriesTab = Wait-For { $t = Find-Id 'LaboratoryEntriesTab'; if ($t -and !$t.Current.IsOffscreen) { $t } } 'the laboratory entries tab' 30
    Focus-Control $entriesTab
    Click-Control $entriesTab
    [void](Wait-For { (Find-Id 'LabSearchInput') -and (Find-Id 'LaboratoryEntriesList') } 'the laboratory entries list' 30)
    Set-Value (Find-Id 'LabSearchInput') 'MSHC-LABCLCH-SEED01'
    Invoke-Id 'RefreshEntriesButton'
    [void](Wait-For { Find-Name 'MSHC-LABCLCH-SEED01' (Find-Id 'LaboratoryEntriesList') } 'the re-headed identifier in the entries list' 30)
    Assert ((Find-Name $foreignId (Find-Id 'LaboratoryEntriesList')) -eq $null) 'A search for one identifier listed another clinic''s request.'
    Save-Shot '08-re-headed-patient-id.png'
    Click-Control (Wait-For { Find-Id 'SuperAdminTab' } 'the vendor tab again' 20)
    Ready
    Wait-Card
    Invoke-Id 'ResetPatientPrefixButton'
    $returned = Wait-ManagerStatus 'MRHU heads every Patient ID again*' 'the shipped head to come back'
    Assert ($returned -clike '*1 saved identifier(s) were moved back*') "The reset does not count what it moved back: $returned"
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = 'patient_id.prefix';") -eq 0) `
        'The reset left the stored head behind.'
    Assert ((Invoke-OwnedSql "SELECT PatientId FROM laboratoryrequest WHERE EntryId = @id;" @{id=$seededEntry}) -ceq $seededId) `
        'The reset did not return the identifier it had re-headed.'
    Assert ((Get-Value (Find-Id 'PatientPrefixInput')) -ceq 'MRHU') 'The card still shows the head that was reset.'
    Sign-Out 'AdminSignOutButton'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM laboratoryrequest;") -eq 2) 'The seeded identifiers did not survive the reset.'
    [void](Invoke-OwnedSql "DELETE FROM laboratoryrequest WHERE PatientId IN (@seeded, @foreign);" @{seeded=$seededId;foreign=$foreignId})
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM laboratoryrequest;") -eq 0) 'The head change left a laboratory record behind.'
    Write-Output 'PASS The vendor chooses the start of the Patient IDs and it re-heads the identifiers this workstation saved.'

    # Reset Letterhead returns only the lines this card shows. A rename stored for a group the card no longer offers keeps
    # its row and keeps printing, because nothing on the card displays it and a reset nobody can see the result of would
    # take away wording the vendor never chose to change there.
    $survivorKey = 'field.firstName'
    $survivorText = 'Given Name'
    Assert ((Invoke-OwnedSql @'
INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @value);
SELECT changes();
'@ @{key=($prefix + $survivorKey); value=$survivorText}) -eq 1) 'Could not store a rename outside the letterhead lines.'
    Login ([pscustomobject]@{ Id=$superUserId; Name='super.admin'; Password=$superAdminPassword })
    Enter-SuperAdminPage
    Assert ((Find-Id 'ResetRequestFieldsButton').Current.Name -ceq 'Reset Letterhead') 'The bulk reset is not named for the lines it clears.'
    Invoke-Id 'ResetRequestFieldsButton'
    $all = Wait-ManagerStatus '3 wordings print the wording the page was built with again*' 'the letterhead lines to return'
    Assert ($all -clike '*3 wordings*') "The letterhead reset did not count only the renamed lines: $all"
    Assert ((Stored-Count) -eq 1) 'The letterhead reset deleted a rename of another group.'
    Assert ((Invoke-OwnedSql "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;" @{key=($prefix + $survivorKey)}) -ceq $survivorText) `
        'The letterhead reset rewrote a wording outside the lines it shows.'
    Assert ((Get-FieldWording $municipalityKey) -ceq $designedMunicipality -and (Get-FieldWording $officeKey) -ceq $designedOffice) `
        'The manager still shows a rename that was reset.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'PatientRequestFieldsReset';") -eq 1) `
        'The letterhead reset is not audited once.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM laboratoryrequest;") -eq 0) 'The request page manager wrote a laboratory record.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM Users;") -eq $usersBefore) 'The request page manager added or removed an account.'
    Assert ((Invoke-OwnedSql "SELECT group_concat(name, '|') FROM (SELECT name FROM sqlite_master ORDER BY name);") -ceq $schemaBefore) `
        'Renaming a field of the page changed the schema.'
    Write-Output 'PASS Reset Letterhead returns only the lines the card shows and touches no record, account or schema object.'

    # The rename the card no longer offers is still what the staff page prints, so the reset really stopped at the letterhead.
    Sign-Out 'AdminSignOutButton'
    Login $staff 'SignOutButton'
    Assert ((Entry-Text 'PatientFirstNameInput') -ceq $survivorText) 'A rename outside the letterhead lines stopped printing after the reset.'
    Assert ((Entry-Text 'LetterheadMunicipalityText') -ceq $designedMunicipality) 'The letterhead reset did not reach the page itself.'
    Save-Shot '09-letterhead-reset-leaves-other-renames.png'
    Sign-Out 'SignOutButton'

    # An ordinary superuser cannot reach the manager at all, so the wordings stay the vendor's to set.
    $superuserName = 'mrhu.superuser'
    $superuserPassword = 'Su!26-' + [Guid]::NewGuid().ToString('N')
    Assert ((Invoke-OwnedSql @'
UPDATE Users SET PasswordHash=@hash WHERE Username COLLATE BINARY='mrhu.superuser' AND AccountStatus='Active';
SELECT changes();
'@ @{hash=[BCrypt.Net.BCrypt]::HashPassword($superuserPassword,12)}) -eq 1) 'The seeded superuser account must be active.'
    # The letterhead reset check above already returned to the login page, so this session signs in from there.
    Login ([pscustomobject]@{ Id=0; Name=$superuserName; Password=$superuserPassword })
    Assert ((Find-Id 'SuperAdminTab') -eq $null) 'The manager tab is offered to an account that is not super.admin.'
    Assert ((Find-Id 'RequestField_letterhead_municipality') -eq $null) 'The field manager is reachable without super.admin.'
    Write-Output 'PASS A superuser that is not the vendor account never reaches the request page manager.'
    Write-Output 'REQUEST FIELDS DESKTOP SMOKE PASSED'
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
