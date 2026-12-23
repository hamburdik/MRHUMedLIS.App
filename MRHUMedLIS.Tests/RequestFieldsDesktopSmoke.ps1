param(
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe'),
    [string]$HarnessPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.SessionTests/bin/Debug/net10.0-windows/MRHUMedLIS.SessionTests.dll'),
    [string]$ScreenshotDirectory
)
# Drives the Patient Laboratory Request page on an isolated database. Laboratory staff read the page with the
# wordings it was built with and have no way to change them. The vendor super.admin account opens the manager on
# its own tab, renames the tab name, a patient field heading, a section band and the letterhead clinic line,
# saves them, and the very next staff session reads the renamed page. One row is reset on its own, a chosen seal
# replaces the shipped one through the image picker and returns after a reset, and Reset All puts every wording
# back. No laboratory record, account row or schema object is touched by any of it.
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

$tabKey = 'page.title'; $firstKey = 'field.firstName'; $bandKey = 'band.patientInformation'; $clinicKey = 'letterhead.clinic'
$designedTab = 'Patient Laboratory Request'
$designedFirst = 'First Name'
$designedBand = 'PATIENT INFORMATION'
$designedClinic = 'MALUNGON RHU CLINICAL LABORATORY'
$renamedTab = 'Laboratory Request Form'
$renamedFirst = 'Given Name'
$renamedBand = 'PATIENT DETAILS'
$renamedClinic = 'SMOKE RHU CLINICAL LABORATORY'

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
    foreach ($candidate in (App-Windows $app)) {
        try { if (Find-Id $id $candidate) { return $candidate } }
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
    try { [void](Wait-For { Find-Id (Field-Id $tabKey) } 'the request field manager' 30) }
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
    Assert ((Entry-Text 'RequestEntryTab') -ceq $designedTab) 'The request tab does not carry its designed name.'
    Assert ((Entry-Text 'LetterheadClinicText') -ceq $designedClinic) 'The letterhead does not carry its designed clinic line.'
    Assert ((Entry-Text 'PatientInformationBandText') -ceq $designedBand) 'The patient section does not carry its designed heading.'
    Assert ((Find-Name $designedFirst) -and !(Find-Name $renamedFirst)) 'A patient field heading is not the designed one.'
    Assert (!(Find-Id 'RequestField_page_title') -and !(Find-Id 'SuperAdminTab')) 'Laboratory staff can reach the field manager.'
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
    Assert ((Get-FieldWording $tabKey) -ceq $designedTab) 'The manager does not start from the wording the page was built with.'
    Assert ((Get-FieldWording $firstKey) -ceq $designedFirst) 'A patient field heading is missing from the manager.'
    Assert ((Get-FieldWording $bandKey) -ceq $designedBand) 'A section heading is missing from the manager.'
    Assert ((Get-FieldWording $clinicKey) -ceq $designedClinic) 'A letterhead line is missing from the manager.'
    Assert (!(Find-Id 'SaveRequestFieldsButton').Current.IsEnabled) 'Saving without a change must not be offered.'
    Assert (!(Find-Id ('RequestFieldReset_' + ($firstKey -replace '\.','_'))).Current.IsEnabled) 'A field that was never renamed cannot be reset.'
    Assert ((Find-Id 'RequestLogoState_municipality').Current.Name -ceq 'Shows MALUNGON.png, the image shipped with the application.') `
        'The seal row does not name the shipped image.'
    Assert (!(Find-Id 'RequestLogoReset_municipality').Current.IsEnabled) 'The shipped seal cannot be reset before it is replaced.'
    Save-Shot '01-manager-designed-wordings.png'
    Write-Output 'PASS The manager of the request page shows every field with its designed wording.'

    # Four wordings of the page are renamed at once, and the manager says what it saved.
    Set-FieldWording $tabKey $renamedTab
    Set-FieldWording $firstKey $renamedFirst
    Set-FieldWording $bandKey $renamedBand
    Set-FieldWording $clinicKey $renamedClinic
    [void](Wait-For { (Find-Id 'SaveRequestFieldsButton').Current.IsEnabled } 'the save action to wake' 20)
    Assert ((Find-Id ('RequestFieldReset_' + ($tabKey -replace '\.','_'))).Current.IsEnabled) 'A staged rename cannot be reset.'
    Invoke-Id 'SaveRequestFieldsButton'
    $saved = Wait-ManagerStatus '4 wordings were saved*' 'the manager to report four saved wordings'
    Assert ($saved -like '*opens after this shows them*') "The save notice does not say when the page changes: $saved"
    Assert ((Stored-Count) -eq 4) 'Each renamed field stores its own settings row.'
    $audit = [string](Invoke-OwnedSql "SELECT Details FROM ActivityLog WHERE Action = 'PatientRequestFieldsUpdated' ORDER BY Id DESC LIMIT 1;")
    Assert ($audit -clike ('*' + $renamedTab + '*')) "The audit line does not name the new tab wording: $audit"
    Assert ($audit -clike '*Request tab name*') "The audit line does not name the field: $audit"
    Write-Output 'PASS The vendor account saves four wordings of the page in one audited change.'

    # The renamed page is what the next laboratory staff session shows.
    Sign-Out 'AdminSignOutButton'
    Login $staff 'SignOutButton'
    Assert ((Entry-Text 'RequestEntryTab') -ceq $renamedTab) 'The request tab kept its designed name instead of the rename.'
    Assert ((Entry-Text 'LetterheadClinicText') -ceq $renamedClinic) 'The letterhead clinic line was not renamed on the page.'
    Assert ((Entry-Text 'PatientInformationBandText') -ceq $renamedBand) 'The patient section heading was not renamed on the page.'
    Assert ((Find-Name $renamedFirst) -and !(Find-Name $designedFirst)) 'The patient field heading was not renamed on the page.'
    Assert ((Find-Name 'Last Name') -ne $null) 'An untouched patient field lost its designed wording.'
    Save-Shot '02-staff-renamed-page.png'
    Write-Output 'PASS A renamed request page prints the new wordings for the staff who encodes it.'
    Sign-Out 'SignOutButton'

    # The manager echoes what was saved, and one row goes back on its own.
    Login ([pscustomobject]@{ Id=$superUserId; Name='super.admin'; Password=$superAdminPassword })
    Enter-SuperAdminPage
    Assert ((Get-FieldWording $tabKey) -ceq $renamedTab) 'The manager forgets a stored rename.'
    $caption = Find-NameLike ('Request tab name*the page was built with*' + $designedTab + '*')
    if (!$caption) { Dump-Names }
    Assert ($caption -ne $null) 'A renamed field stops telling the manager what the page was built with.'
    Invoke-Id ('RequestFieldReset_' + ($firstKey -replace '\.','_'))
    $reset = Wait-ManagerStatus 'First name prints the wording the page was built with again*' 'one field to return to its designed wording'
    Assert ($reset -clike ('*' + 'First name' + '*')) "The reset notice does not name the field: $reset"
    Assert ((Stored-Count) -eq 3) 'Resetting one field left more than one row behind.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = @key;" @{key=($prefix + $firstKey)}) -eq 0) `
        'The reset field kept its settings row.'
    Write-Output 'PASS One reset returns one field and leaves the other renames stored.'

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
    Assert ((Entry-Text 'RequestEntryTab') -ceq $renamedTab) 'The seal round trip broke the renamed request page.'
    Assert ((Entry-Text 'PatientInformationBandText') -ceq $renamedBand) 'A reset of one field took another rename with it.'
    Assert ((Find-Name $designedFirst) -and !(Find-Name $renamedFirst)) 'A reset field did not print its designed wording again.'
    Write-Output 'PASS The request page still reads its wordings after a seal is chosen and reset.'
    Sign-Out 'SignOutButton'

    # Reset All puts every wording back, says so, and leaves the other workstation settings standing.
    Login ([pscustomobject]@{ Id=$superUserId; Name='super.admin'; Password=$superAdminPassword })
    Enter-SuperAdminPage
    Invoke-Id 'ResetRequestFieldsButton'
    $all = Wait-ManagerStatus '3 wordings print the wording the page was built with again*' 'every wording to return'
    Assert ($all -clike '*3 wordings*') "Reset All did not count the renamed wordings: $all"
    Assert ((Stored-Count) -eq 0) 'Reset All left a wording row behind.'
    Assert ((Get-FieldWording $tabKey) -ceq $designedTab -and (Get-FieldWording $firstKey) -ceq $designedFirst) `
        'The manager still shows a rename that was reset.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog WHERE Action = 'PatientRequestFieldsReset';") -eq 1) `
        'Reset All is not audited once.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM laboratoryrequest;") -eq 0) 'The request page manager wrote a laboratory record.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM Users;") -eq $usersBefore) 'The request page manager added or removed an account.'
    Assert ((Invoke-OwnedSql "SELECT group_concat(name, '|') FROM (SELECT name FROM sqlite_master ORDER BY name);") -ceq $schemaBefore) `
        'Renaming a field of the page changed the schema.'
    Write-Output 'PASS Reset All returns every field and touches no record, account or schema object.'

    # An ordinary superuser cannot reach the manager at all, so the wordings stay the vendor's to set.
    $superuserName = 'mrhu.superuser'
    $superuserPassword = 'Su!26-' + [Guid]::NewGuid().ToString('N')
    Assert ((Invoke-OwnedSql @'
UPDATE Users SET PasswordHash=@hash WHERE Username COLLATE BINARY='mrhu.superuser' AND AccountStatus='Active';
SELECT changes();
'@ @{hash=[BCrypt.Net.BCrypt]::HashPassword($superuserPassword,12)}) -eq 1) 'The seeded superuser account must be active.'
    Sign-Out 'AdminSignOutButton'
    Login ([pscustomobject]@{ Id=0; Name=$superuserName; Password=$superuserPassword })
    Assert ((Find-Id 'SuperAdminTab') -eq $null) 'The manager tab is offered to an account that is not super.admin.'
    Assert ((Find-Id 'RequestField_page_title') -eq $null) 'The field manager is reachable without super.admin.'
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
