param(
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe'),
    [string]$HarnessPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.SessionTests/bin/Debug/net10.0-windows/MRHUMedLIS.SessionTests.dll'),
    [string]$ScreenshotDirectory
)
# Drives the login page and the windows of this workstation on an isolated database. Laboratory staff read every
# fixed wording as it was built and cannot reach a manager. The vendor super.admin account opens the wording card on
# its own tab, above the Patient Laboratory Request card, and renames the login brand line, the application name of
# every title bar, the header of the entry page and the one window bar that header prints beside. The bars of the
# other windows name the work in hand, so the card offers them no heading and no row and each window titles itself.
# The same card gives the brand line and that
# header a font, a size, a weight and a colour of the printed sheet, which the login page and the entry page then
# print, while a window title is offered no typography at all, and the labels, buttons and tabs of the face are not
# offered a row either. The brand the icon carries beside the clock is a row of its own heading, and saving or
# resetting it hands the icon to the shell again, so the label moves while the workstation keeps running. Every
# heading of the card carries its own Save Wording and Reset All, which commit and undo
# only the wordings printed under that heading, and the card holds no pair of its own beneath the last heading, so
# putting every name back is the pair above each one. Those resets leave both chosen typography rows standing, and
# each typography is cleared on its own from its own dialog. The next window that opens prints
# the renames, the request page rename made in the same card survives, one title is reset on its own. No laboratory
# record, account row or schema object is touched by any of it.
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
if (!('AppWordingSmokeNative' -as [type])) {
    Add-Type -TypeDefinition @'
public static class AppWordingSmokeNative {
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder text, int count);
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
$dataDirectory = Join-Path $tempRoot ('MRHUAppWording_' + $runId)
$ownedApps = [Collections.Generic.List[object]]::new()
$process = $window = $secret = $null
$ownsDirectory = $false
$staff = $null
$appPrefix = 'application_wording.'
$stylePrefix = 'application_style.'
$requestPrefix = 'patient_request_field.'
# The separator every title bar prints between the application name and its module. Windows PowerShell decodes this
# file as ANSI, so the dash is built from its code point instead of written as a literal.
$dash = [string][char]0x2014

$appNameKey = 'app.name'; $brandKey = 'login.brandFirst'; $roleKey = 'header.entryRole'
$entryTitleKey = 'title.entry'
$trayNameKey = 'tray.name'
$designedApp = 'Malungon RHU Clinical Laboratory'
$designedBrand = 'Malungon'
$designedRole = 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)'
$designedEntriesTab = 'Laboratory Entries'
$designedEntryTitle = 'Laboratory Entry'
$designedTray = 'MRHUMedLIS'
$renamedApp = 'SMOKE RHU LABORATORY'
$renamedBrand = 'SMOKE TOWN'
$renamedRole = 'SMOKE LABORATORY SCIENTIST'
$renamedEntryTitle = 'Encoding Desk'
$renamedTray = 'SMOKE TRAY OFFICE'
$designedClinic = 'MALUNGON RHU CLINICAL LABORATORY'
# The request card offers the letterhead lines of the page only, so that is what this run renames there.
$renamedRequestLine = 'Municipality of Smokeville'
# The typography of the brand line: the sheet's own family, size and colour, chosen the way a report chooses them.
$styledFont = 'Georgia'; $styledSize = '9.5'; $styledColour = 'Black'
$styledRow = 'font=Georgia;size=9.5;bold=1;colour=#111111'
$brandRow = 'First line of the clinic name'
$roleRow = 'Laboratory entry header'
$trayRow = 'Application name in the notification area'
$trayHeading = 'Notification area beside the clock'
# Wordings an earlier build offered for the standing controls of the face and for the bars of the other windows, which
# the manager no longer names.
$retiredWordings = @('login.username', 'login.signIn', 'tab.laboratoryEntries', 'button.signOut', 'header.administrator',
    'title.login', 'title.dashboard', 'title.report')
$retiredRows = @('Username label', 'Login button', 'Laboratory entries tab', 'Sign out button', 'Administrator header',
    'Login window', 'Administrator window', 'Report preview window')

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
$script:rawWalker = [Windows.Automation.TreeWalker]::RawViewWalker
function Find-Raw($parent, [scriptblock]$match) {
    $child = $script:rawWalker.GetFirstChild($parent)
    while ($child) {
        if (& $match $child) { return $child }
        $found = Find-Raw $child $match
        if ($found) { return $found }
        $child = $script:rawWalker.GetNextSibling($child)
    }
    $null
}
# Both cards are built after the window opened, and a WinUI 3 window publishes those elements in the raw view only.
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
# The wording card sits above the request card in the page, which is the order the raw view walks them in.
function Walk-Order($node) {
    while ($node) {
        if ($node.Current.AutomationId -ceq 'AppWording_app_name' -and $script:orderApp -lt 0) { $script:orderApp = $script:orderIndex }
        if ($node.Current.AutomationId -ceq 'RequestField_letterhead_municipality' -and $script:orderRequest -lt 0) { $script:orderRequest = $script:orderIndex }
        $script:orderIndex = $script:orderIndex + 1
        if ($script:orderApp -ge 0 -and $script:orderRequest -ge 0) { return }
        Walk-Order ($script:rawWalker.GetFirstChild($node))
        if ($script:orderApp -ge 0 -and $script:orderRequest -ge 0) { return }
        $node = $script:rawWalker.GetNextSibling($node)
    }
}
function Card-Order {
    $script:orderIndex = 0; $script:orderApp = -1; $script:orderRequest = -1
    Walk-Order $window
    [pscustomobject]@{ App=$script:orderApp; Request=$script:orderRequest }
}
# Where the rows of one card stand in the page, so a wording can be shown to print under another rather than merely
# to exist somewhere in the window.
function Walk-Indices($node) {
    while ($node) {
        $id = $node.Current.AutomationId
        if ($id -and $script:indexIds.ContainsKey($id) -and $script:indexIds[$id] -lt 0) { $script:indexIds[$id] = $script:indexOrder }
        $script:indexOrder = $script:indexOrder + 1
        Walk-Indices ($script:rawWalker.GetFirstChild($node))
        $node = $script:rawWalker.GetNextSibling($node)
    }
}
function Row-Order([string[]]$ids) {
    $script:indexOrder = 0
    $script:indexIds = @{}
    foreach ($id in $ids) { $script:indexIds[$id] = -1 }
    Walk-Indices $window
    $script:indexIds
}
function App-Windows($app = $script:process) {
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id))
}
function Window-With([string]$id, $app = $script:process) {
    # A window the workstation dismissed keeps publishing its control tree for a moment after it is gone, and the hand
    # taken to that corpse reads an empty title and a dead rectangle, so only a window the desktop is really showing
    # answers here. The handoff waits, so the page that arrives a second later is the one that is followed.
    foreach ($candidate in (App-Windows $app)) {
        try {
            if (!([AppWordingSmokeNative]::IsWindowVisible([IntPtr]$candidate.Current.NativeWindowHandle))) { continue }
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
function Title-Text {
    $builder = [Text.StringBuilder]::new(512)
    [void][AppWordingSmokeNative]::GetWindowText([IntPtr]$window.Current.NativeWindowHandle, $builder, $builder.Capacity)
    $builder.ToString()
}
# A window takes its title when its page finishes loading, which can be a beat after the window is first found, so a
# title that is owed to this session is waited for. A title that must not change keeps the single read above, because
# waiting for a change is exactly how an unwanted retitle would be hidden.
function Assert-Title([string]$expected, [string]$message) {
    $title = ''
    for ($step = 0; $step -lt 80; $step++) {
        $title = Title-Text
        if ($title -ceq $expected) { return }
        Start-Sleep -Milliseconds 250
    }
    throw ($message + ' Read: [' + $title + '] Expected: [' + $expected + ']')
}
function Assert-OwnedControl($control) {
    Assert ($null -ne $control -and $null -ne $script:window) 'Required control/window is missing.'
    Assert ($control.Current.ProcessId -eq $process.Id -and $window.Current.ProcessId -eq $process.Id) 'Refusing input to an unrelated process.'
}
function Focus-Control($control) {
    Assert-OwnedControl $control
    $window.SetFocus()
    [void][AppWordingSmokeNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    $control.SetFocus()
}
function Get-Value($control) { $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Show-Control($control, [switch]$InDialog) {
    if (!$control.Current.IsOffscreen) { return }
    # A dialog of its own has no long page to walk; the element is asked to bring itself into view.
    if ($InDialog) {
        try { $control.GetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern).ScrollIntoView() } catch { }
        Start-Sleep -Milliseconds 120
        return
    }
    try { $control.GetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern).ScrollIntoView() } catch { }
    Start-Sleep -Milliseconds 120
    if (!$control.Current.IsOffscreen) { return }
    # One scroll request cannot be trusted, so the outermost scrollable viewer of the element is walked and asked
    # again in steps until the element itself reports that it is on screen.
    $scroll = $null
    $node = $script:rawWalker.GetParent($control)
    while ($node) {
        $pattern = $null
        try { if ($node.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern)) { $scroll = $pattern } } catch { }
        $node = $script:rawWalker.GetParent($node)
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
    $frame = New-Object AppWordingSmokeNative+RECT
    Assert ([AppWordingSmokeNative]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$frame)) 'The window rectangle could not be read.'
    $x = [int]($rect.Left + $rect.Width / 2)
    $y = [int]($rect.Top + $rect.Height / 2)
    Assert ($x -ge $frame.Left -and $x -le $frame.Right -and $y -ge $frame.Top -and $y -le $frame.Bottom) 'The middle of the control falls outside the owned window.'
    [void][AppWordingSmokeNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    [void][AppWordingSmokeNative]::SetCursorPos($x, $y)
    [AppWordingSmokeNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    [AppWordingSmokeNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    [void][AppWordingSmokeNative]::SetCursorPos(30, 30)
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
        $shown = if ($account.Display) { $account.Display } else { $account.Name }
        Assert ((Find-Id 'EnteredByText').Current.Name.Contains($shown)) "Unexpected laboratory entry account: $shown"
        return
    }
    Ready
    Assert ((Find-Id 'AdminIdentityText').Current.Name.Contains($account.Name)) 'Unexpected logged-in account.'
}
function Sign-Out([string]$id) { Invoke-Id $id; Use-Window 'LoginButton' }
function Enter-SuperAdminPage {
    # The wordings belong to super.admin alone, so the card is only reachable through that session.
    $tab = Wait-For { $t = Find-Id 'SuperAdminTab'; if ($t -and !$t.Current.IsOffscreen) { $t } } 'the super.admin tab' 30
    Focus-Control $tab
    # A WinUI toggle button runs its section handler only for a real pointer click, and that handler is what
    # loads the cards, so the tab is clicked the way an operator clicks it.
    Click-Control $tab
    Ready
    if ((Toggle-State (Find-Id 'SuperAdminTab')) -ne [Windows.Automation.ToggleState]::On) {
        (Find-Id 'SuperAdminTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Ready
    }
    Assert ((Toggle-State (Find-Id 'SuperAdminTab')) -eq [Windows.Automation.ToggleState]::On) 'The super.admin tab did not open.'
    [void](Wait-For { Find-Id 'AppWording_app_name' } 'the application wording card' 30)
    [void](Wait-For { Find-Id 'RequestField_letterhead_municipality' } 'the request field card' 30)
}
function Dump-Controls($root) {
    foreach ($child in $root.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)) {
        $state = $child.Current
        Write-Output ("{0} | id={1} | name={2} | offscreen={3}" -f $state.ControlType.ProgrammaticName, $state.AutomationId, $state.Name, $state.IsOffscreen)
    }
}
# The notification area is a shell surface, so the icon is read from the tray hosts of the desktop instead of from
# this window. Windows 11 parks a freshly added icon in the overflow flyout, which holds nothing until it is opened.
function Tray-Buttons {
    $buttons = @()
    foreach ($child in [Windows.Automation.AutomationElement]::RootElement.FindAll(
        [Windows.Automation.TreeScope]::Children, [Windows.Automation.PropertyCondition]::TrueCondition)) {
        if ($child.Current.ClassName -notmatch 'Tray|Notify|Overflow') { continue }
        $buttons += $child.FindAll([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button))
    }
    $buttons
}
function Open-Overflow {
    foreach ($button in (Tray-Buttons)) {
        if ($button.Current.Name -notmatch 'Show Hidden Icons') { continue }
        try {
            $expand = $button.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
            if ($expand.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Collapsed) { return }
            $expand.Expand()
        } catch { $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
        Start-Sleep -Milliseconds 900
        return
    }
}
# A process that was killed leaves its icon standing in the flyout, so a label is counted rather than assumed unique.
# The rename of this run names a brand no other build carries, which is what makes it a marker worth counting.
function Tray-Count([string]$label) {
    $hits = 0
    foreach ($button in (Tray-Buttons)) { if ($button.Current.Name -ceq $label) { $hits++ } }
    $hits
}
# A label is waited for by counting the icons that carry it, because the flyout has to be open before it lists
# anything and a closed one proves nothing either way. Opening it on every turn is what makes the count mean
# something; an icon a killed process left behind can share the brand, so the count is a floor, not an equality.
function Wait-TrayLabel([string]$label, [int]$atLeast, [int]$seconds = 25) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $seconds) {
        $count = Tray-Count $label
        if ($count -ge $atLeast) { return $count }
        [void](Open-Overflow)
        Start-Sleep -Milliseconds 700
    }
    Tray-Count $label
}
function Tray-Names { ((Tray-Buttons | ForEach-Object { $_.Current.Name -replace '\s+', ' ' }) -join ' | ') }
function App-Wording-Id([string]$key) { 'AppWording_' + ($key -replace '\.','_') }
function Get-AppWording([string]$key) { Get-Value (Wait-For { Find-Id (App-Wording-Id $key) } "wording box of $key" 20) }
function Set-AppWording([string]$key, [string]$value) {
    $box = Wait-For { $c = Find-Id (App-Wording-Id $key); if ($c -and $c.Current.IsEnabled) { $c } } "enabled wording box of $key" 20
    Set-Value $box $value
}
function Get-RequestWording([string]$key) {
    Get-Value (Wait-For { Find-Id ('RequestField_' + ($key -replace '\.','_')) } "request wording box of $key" 20)
}
function App-Status { (Find-Id 'AppWordingsResultText').Current.Name }
function Wait-AppStatus([string]$pattern, [string]$description, [int]$seconds = 30) {
    try { [void](Wait-For { $c = Find-Id 'AppWordingsResultText'; $c -and $c.Current.Name -like $pattern } $description $seconds) }
    catch { Write-Output ("The wording card reported: " + (App-Status)); throw }
    App-Status
}
function Request-Status { (Find-Id 'RequestFieldsResultText').Current.Name }
function Wait-RequestStatus([string]$pattern, [string]$description, [int]$seconds = 30) {
    try { [void](Wait-For { $c = Find-Id 'RequestFieldsResultText'; $c -and $c.Current.Name -like $pattern } $description $seconds) }
    catch { Write-Output ("The request card reported: " + (Request-Status)); throw }
    Request-Status
}
function Element-Text([string]$id) { (Wait-For { $c = Find-Id $id; if ($c) { $c } } "window element $id" 20).Current.Name }
function Style-Stored-Count { [int](Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 18) = @prefix;" @{prefix=$stylePrefix}) }
# A combo of a dialog drops its choices in a popup that is not part of the window it belongs to, so the choices are
# looked for among every window of this process, and the reading of a combo is what it currently holds selected.
function Find-Choice([string]$text) {
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $text)
    foreach ($candidate in @(App-Windows)) {
        try {
            $found = $candidate.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
            if ($found) { return $found }
        } catch [Windows.Automation.ElementNotAvailableException] { }
    }
    $null
}
function Combo-Choice([string]$id) {
    $combo = Wait-For { $c = Find-Id $id; if ($c) { $c } } "combo $id" 20
    try {
        $chosen = $combo.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
        if ($chosen.Count -gt 0) { return $chosen[0].Current.Name }
    } catch { }
    ''
}
function Select-Combo([string]$id, [string]$text) {
    $combo = Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled combo $id" 20
    Show-Control $combo -InDialog
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($expand.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Expanded) { $expand.Expand() }
    $item = Wait-For { Find-Choice $text } "the $text choice of $id" 20
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { (Combo-Choice $id) -ceq $text } "combo $id to read $text" 20)
    if ($expand.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Collapsed) { $expand.Collapse() }
}
# The weight and slope checks of the typography dialog hold three readings, and one toggle only steps to the next of
# them, so the box is stepped until it reads what was chosen rather than assumed to start on any one state.
function Set-Check([string]$id, [string]$wanted) {
    $state = [Enum]::Parse([Windows.Automation.ToggleState], $wanted)
    for ($step = 0; $step -lt 4; $step++) {
        $check = Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id" 20
        if ((Toggle-State $check) -eq $state) { return }
        Show-Control $check -InDialog
        try { $check.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() }
        catch { Click-Control $check }
        Start-Sleep -Milliseconds 150
    }
    throw "The $id check never read $wanted after four steps."
}
function Open-Style-Dialog([string]$key) {
    $id = 'AppWordingStyle_' + ($key -replace '\.','_')
    $button = Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "the typography action of $key" 20
    Show-Control $button
    Invoke-Control $button
    [void](Wait-For { $c = Find-Id 'WordingStyleFontCombo'; if ($c -and $c.Current.IsEnabled) { $c } } "the typography dialog of $key" 20)
}
function Close-Style-Dialog([string]$label) {
    $button = Wait-For { $c = Find-Name $label; if ($c -and $c.Current.IsEnabled) { $c } } "the $label action of the dialog" 20
    Invoke-Control $button
    [void](Wait-For { !(Find-Id 'WordingStyleFontCombo') } 'the typography dialog to close' 20)
}
# The automation peers of WinUI report the box a text element paints in but none of its typography: a probe of the
# style dialog and of a heading the application sets to SemiBold both read an empty family, weight and size. So the
# height a page renders at is the only typography this window can be read for, and the typeface is proven elsewhere.
function Text-Box([string]$id) {
    $element = Wait-For { $c = Find-Id $id; if ($c) { $c } } "window element $id" 20
    [pscustomobject]@{
        Height = $element.Current.BoundingRectangle.Height
        Width = $element.Current.BoundingRectangle.Width
    }
}function App-Stored-Count { [int](Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 20) = @prefix;" @{prefix=$appPrefix}) }
function Request-Stored-Count { [int](Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE substr(SettingKey, 1, 22) = @prefix;" @{prefix=$requestPrefix}) }
function Audit-Count([string]$action) { [int](Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog WHERE Action = @action;" @{action=$action}) }
function Title-Of([string]$app, [string]$module) { $app + ' ' + $dash + ' ' + $module }
function Save-Shot([string]$name) {
    if (!$ScreenshotDirectory) { return }
    Assert ($window.Current.ProcessId -eq $process.Id) 'Refusing to capture an unrelated window.'
    Write-Output ("Screenshot: " + (Join-Path $ScreenshotDirectory $name))
    $rect = New-Object AppWordingSmokeNative+RECT
    Assert ([AppWordingSmokeNative]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$rect)) 'The window rectangle could not be read.'
    $bitmap = New-Object System.Drawing.Bitmap ($rect.Right - $rect.Left), ($rect.Bottom - $rect.Top)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
        $bitmap.Save((Join-Path $ScreenshotDirectory $name), [System.Drawing.Imaging.ImageFormat]::Png)
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}

try {
    Assert (!(Test-Path -LiteralPath $dataDirectory)) 'Unique temporary directory already exists.'
    [void][IO.Directory]::CreateDirectory($dataDirectory)
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMEDLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $databasePath = [IO.Path]::GetFullPath((Invoke-OwnedSql "SELECT file FROM pragma_database_list WHERE name='main';"))
    Assert ([IO.Path]::GetDirectoryName($databasePath) -ieq $dataDirectory) 'Harness did not use the isolated database.'

    $staffName = 'wording_mls_' + $runId
    $staffPassword = 'Mls!26-' + [Guid]::NewGuid().ToString('N')
    $staffId = [int](Invoke-OwnedSql @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Wording','Synthetic',@email,@hash,RoleId,'Active'
FROM Roles WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' RETURNING Id;
'@ @{name=$staffName;email=($staffName + '@example.invalid');hash=[BCrypt.Net.BCrypt]::HashPassword($staffPassword,12)})
    Assert ($staffId -gt 0) 'Generated laboratory staff account creation failed.'
    $staff = [pscustomobject]@{ Id=$staffId; Name=$staffName; Password=$staffPassword; Display='Wording Synthetic' }
    Assert ((App-Stored-Count) -eq 0 -and (Request-Stored-Count) -eq 0) 'The fixture must start without a renamed wording.'
    Write-Output 'PASS Isolated SQLCipher fixture with one laboratory staff account and no renamed wording.'

    $app = Start-App
    $schemaBefore = Invoke-OwnedSql "SELECT group_concat(name, '|') FROM (SELECT name FROM sqlite_master ORDER BY name);"
    $usersBefore = [int](Invoke-OwnedSql "SELECT COUNT(*) FROM Users;")

    # The login page reads exactly as it was built, and no wording manager is within reach of laboratory staff.
    Assert ((Title-Text) -ceq (Title-Of $designedApp 'Login')) 'The login window does not title itself with the built-in names.'
    Assert ((Element-Text 'LoginBrandFirstText') -ceq $designedBrand) 'The login brand line is not the designed one.'
    $brandDesigned = Text-Box 'LoginBrandFirstText'
    Assert ($brandDesigned.Height -gt 0) 'The brand line of the login page has no visible size to compare against.'
    Assert ((Element-Text 'LoginBrandSecondText') -ceq 'RHU Clinical Laboratory') 'The second login brand line is not the designed one.'
    Assert ((Element-Text 'UsernameLabelText') -ceq 'Username') 'The username label is not the designed one.'
    Assert ((Element-Text 'CaptchaLabelText') -ceq 'Captcha') 'The captcha label is not the designed one.'
    Assert ((Find-Id 'LoginButton').Current.Name -ceq 'LOGIN') 'The login button is not the designed one.'
    Assert (!(Find-Id 'AppWording_app_name') -and !(Find-Id 'AppWordingGroupSave_brand')) 'Laboratory staff can reach the wording card.'
    Write-Output 'PASS The login page opens with the wordings the application was built with.'

    Login $staff 'SignOutButton'
    Assert ((Title-Text) -ceq (Title-Of $designedApp $designedEntryTitle)) 'The entry window does not title itself with the built-in names.'
    Assert ((Element-Text 'EntryRoleHeaderText') -ceq $designedRole) 'The entry header is not the designed wording.'
    Assert ((Element-Text 'LaboratoryEntriesTab') -ceq $designedEntriesTab) 'The entries tab is not the built-in text.'
    Assert ((Element-Text 'SignOutButton') -ceq 'Sign Out') 'The sign out button is not the built-in text.'
    Assert ((Element-Text 'RequestEntryTab') -ceq 'Patient Laboratory Request') 'The request tab does not carry its designed name.'
    Assert ((Element-Text 'LetterheadClinicText') -ceq $designedClinic) 'The letterhead does not carry its designed clinic line.'
    Assert (!(Find-Id 'AppWording_app_name') -and !(Find-Id 'SuperAdminTab')) 'Laboratory staff can reach the vendor wordings.'
    Write-Output 'PASS Laboratory staff read the header and the app bar with the wordings they were built with.'
    Sign-Out 'SignOutButton'
    Assert-Title (Title-Of $designedApp 'Login') 'The reopened login window lost its built-in title.'

    # The app creates the vendor-only super.admin account on start; this run gives that row a disposable password.
    $superAdminPassword = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    Assert ((Invoke-OwnedSql @'
UPDATE Users SET PasswordHash=@hash
WHERE Username COLLATE BINARY='super.admin' AND RoleId=(SELECT RoleId FROM Roles WHERE RoleName='Superuser') AND AccountStatus='Active';
SELECT changes();
'@ @{hash=[BCrypt.Net.BCrypt]::HashPassword($superAdminPassword,12)}) -eq 1) 'The app must create the active super.admin account on start.'
    $superUserId = [int](Invoke-OwnedSql "SELECT Id FROM Users WHERE Username COLLATE BINARY='super.admin';")
    $superAdmin = [pscustomobject]@{ Id=$superUserId; Name='super.admin'; Password=$superAdminPassword }
    Login $superAdmin
    Assert ((Title-Text) -ceq (Title-Of $designedApp 'Dashboard')) 'The dashboard does not title itself with the built-in names.'
    Assert ((Element-Text 'AdminHeaderText') -ceq 'Laboratory Administrator') 'The administrator header is not the built-in text.'
    Assert ((Element-Text 'AdminIdentityText').Contains($designedApp)) 'The dashboard identity line does not print the built-in application name.'
    Enter-SuperAdminPage

    # The new card is placed before the request field card, and every wording starts from the built-in text.
    $order = Card-Order
    if ($order.App -lt 0 -or $order.Request -lt 0) { Dump-Controls $window }
    Assert ($order.App -ge 0 -and $order.Request -ge 0) 'One of the two wording cards is missing from the page.'
    Assert ($order.App -lt $order.Request) 'The wording card is not placed before the Patient Laboratory Request card.'
    $heading = Find-Name 'Manage Login Page and Window Wording'
    Assert ($heading -ne $null) 'The wording card has no heading of its own.'
    Show-Control $heading
    Assert ($heading.Current.BoundingRectangle.Height -gt 0) 'The heading of the wording card never comes into view.'
    Assert ((Find-Name 'Login page') -and (Find-Name 'Top header and title bar of the laboratory entry page') -and (Find-Name $trayHeading)) `
        'The wording card is missing one of its three groups.'
    Assert (!(Find-Name 'Window titles')) 'The card still offers the bars of windows that title themselves.'
    # Nothing sits under the last heading for the whole card, because it would read as that heading's own pair.
    Assert (!(Find-Id 'SaveAppWordingsButton') -and !(Find-Id 'ResetAppWordingsButton')) `
        'The card still offers a save and a reset of the whole face.'
    # Both halves of the title bar of the entry window stand under the header of that page, and the name the
    # notification area carries prints last, under a heading of its own.
    $rows = Row-Order @('AppWording_login_brandFirst', 'AppWording_header_entryRole', 'AppWording_title_entry',
        'AppWording_app_name', 'AppWording_tray_name', 'AppWording_title_login')
    Assert ($rows['AppWording_header_entryRole'] -gt $rows['AppWording_login_brandFirst'] -and
        $rows['AppWording_title_entry'] -gt $rows['AppWording_header_entryRole'] -and
        $rows['AppWording_app_name'] -gt $rows['AppWording_title_entry'] -and
        $rows['AppWording_tray_name'] -gt $rows['AppWording_app_name'] -and
        $rows['AppWording_title_login'] -lt 0) `
        "The title bar wordings of the entry window do not print under its header: $($rows['AppWording_header_entryRole']) $($rows['AppWording_title_entry']) $($rows['AppWording_app_name']) $($rows['AppWording_tray_name']) $($rows['AppWording_title_login'])"
    # The standing controls of the face are not wordings the vendor may rename, so the card offers them no row at all.
    foreach ($retired in $retiredWordings) {
        Assert (!(Find-Id ('AppWording_' + ($retired -replace '\.', '_')))) "The manager renames a wording the face no longer offers: $retired"
        Assert (!(Find-Id ('AppWordingStyle_' + ($retired -replace '\.', '_')))) "The manager restyles a wording the face no longer offers: $retired"
    }
    foreach ($row in $retiredRows) {
        Assert (!(Find-NameLike ($row + '*'))) "The manager still names a wording the face no longer offers: $row"
    }
    Assert ((Get-AppWording $appNameKey) -ceq $designedApp) 'The manager does not start from the name the application was built with.'
    Assert ((Get-AppWording $brandKey) -ceq $designedBrand) 'A login wording is missing from the manager.'
    Assert ((Get-AppWording $roleKey) -ceq $designedRole) 'A header wording is missing from the manager.'
    Assert ((Get-AppWording $entryTitleKey) -ceq $designedEntryTitle) 'A window title wording is missing from the manager.'
    Assert ((Get-AppWording $trayNameKey) -ceq $designedTray) 'The notification area does not start from the brand it ships with.'
    Assert (!(Find-Id 'AppWordingGroupSave_brand').Current.IsEnabled -and !(Find-Id 'AppWordingGroupSave_header').Current.IsEnabled -and
        !(Find-Id 'AppWordingGroupSave_tray').Current.IsEnabled) `
        'Saving without a change must not be offered by any heading.'
    Assert (!(Find-Id 'AppWordingReset_app_name').Current.IsEnabled) 'A wording that was never renamed cannot be reset.'
    Save-Shot '01-wording-card-designed.png'
    Write-Output 'PASS The super.admin tab shows one wording card above the request card, all of it built-in text.'

    # A rename of the request page is saved from the card below, which the wording card never answers for.
    Set-Value (Wait-For { $c = Find-Id 'RequestField_letterhead_municipality'; if ($c -and $c.Current.IsEnabled) { $c } } 'request letterhead wording box' 20) $renamedRequestLine
    Invoke-Id 'SaveRequestFieldsButton'
    $requestNotice = Wait-RequestStatus 'One wording was saved*' 'the request card to report its own save'
    Assert ($requestNotice -clike '*Patient Laboratory Request page*') "The request notice was answered by the wording card: $requestNotice"
    Assert ((App-Stored-Count) -eq 0) 'Saving the request card renamed an application wording.'
    Write-Output 'PASS The request card saves and reports on its own while the wording card stays silent.'

    # Four wordings of the workstation are renamed, and each heading saves only what is printed under it. A save
    # repaints the card, so the wordings of the second heading are typed after the first heading is put away.
    Set-AppWording $brandKey $renamedBrand
    [void](Wait-For { (Find-Id 'AppWordingGroupSave_brand').Current.IsEnabled } 'the save action to wake' 20)
    Assert (!(Find-Id 'AppWordingGroupSave_header').Current.IsEnabled) 'A heading offers its save with nothing staged under it.'
    Assert ((Request-Stored-Count) -eq 1) 'Staging an application rename changed a request page row.'
    Invoke-Id 'AppWordingGroupSave_brand'
    $savedLogin = Wait-AppStatus 'Login page: One wording was saved*' 'the login page to report its own save'
    Assert ($savedLogin -clike 'Login page:*') "The save notice does not name the heading it saved: $savedLogin"
    Assert ((App-Stored-Count) -eq 1) 'Saving one heading stored a wording of another heading.'
    Set-AppWording $appNameKey $renamedApp
    Set-AppWording $roleKey $renamedRole
    Set-AppWording $entryTitleKey $renamedEntryTitle
    [void](Wait-For { (Find-Id 'AppWordingGroupSave_header').Current.IsEnabled } 'the header save to wake' 20)
    Assert ((Find-Id 'AppWordingReset_app_name').Current.IsEnabled) 'A staged rename cannot be reset.'
    Invoke-Id 'AppWordingGroupSave_header'
    $saved = Wait-AppStatus 'Top header and title bar of the laboratory entry page: 3 wordings were saved*' 'the card to report three saved wordings'
    Assert ($saved -clike '*A window that opens after this shows them*') "The save notice does not say when the windows change: $saved"
    Assert ((Request-Status) -ceq $requestNotice) 'Saving the wordings rewrote the notice of the request card.'
    Assert ((App-Stored-Count) -eq 4 -and (Request-Stored-Count) -eq 1) 'Each renamed wording stores its own settings row.'
    Assert ((Audit-Count 'ApplicationWordingsUpdated') -eq 2) 'A save under each heading is audited once apiece.'
    $audit = [string](Invoke-OwnedSql "SELECT Details FROM ActivityLog WHERE Action = 'ApplicationWordingsUpdated' ORDER BY Id DESC LIMIT 1;")
    Assert ($audit -clike ('*' + $renamedApp + '*')) "The audit line does not name the new application name: $audit"
    Assert ($audit -clike '*Application name*') "The audit line does not name the wording: $audit"
    Assert ((Get-AppWording $appNameKey) -ceq $renamedApp) 'The manager forgets a stored rename.'
    $caption = Find-NameLike ('Application name*the application was built with*' + $designedApp + '*')
    if (!$caption) { Dump-Names }
    Assert ($caption -ne $null) 'A renamed wording stops telling the card what it was built with.'
    Save-Shot '02-wording-card-renamed.png'
    Write-Output 'PASS Each heading saves its own wordings, and the vendor account renames four of them in two changes.'

    # The same card gives one wording the typography of the printed sheet. A wording that prints only in a native
    # window title bar is offered no typography action, because no text of the application carries it.
    Assert ((Find-Id ('AppWordingStyle_' + ($brandKey -replace '\.','_'))) -ne $null) 'A restylable wording has no typography action.'
    Assert ((Find-Id 'AppWordingStyle_title_entry') -eq $null) 'A window title is offered a typography it cannot print.'
    Assert ((Find-Id 'AppWordingStyle_tray_name') -eq $null) 'The name beside the clock is offered a typography Windows never prints.'
    Assert ((Find-Id 'AppWordingStyleNote_tray') -ne $null) 'The icon heading never says that Windows draws its own text.'
    Assert ((Find-NameLike 'A wording that prints where Windows draws the text*') -ne $null) 'The card never says which wordings keep their own typeface.'
    Assert ((Style-Stored-Count) -eq 0) 'A typography was chosen before anyone asked for one.'
    Open-Style-Dialog $brandKey
    Assert ((Combo-Choice 'WordingStyleFontCombo') -clike '*printed*' ) 'A wording with no chosen typography does not start as printed.'
    Assert ((Toggle-State (Find-Id 'WordingStyleBoldCheck')) -eq [Windows.Automation.ToggleState]::Indeterminate) 'Bold does not start on the design of the application.'
    Select-Combo 'WordingStyleFontCombo' $styledFont
    Select-Combo 'WordingStyleSizeCombo' $styledSize
    Set-Check 'WordingStyleBoldCheck' 'On'
    Select-Combo 'WordingStyleColourCombo' $styledColour
    # A typeface is invisible to automation, so the dialog is proven by the choices it still holds before Apply: the
    # family, the size and the weight each read back what was picked, and the stored row below is what reached the app.
    Assert ((Combo-Choice 'WordingStyleFontCombo') -ceq $styledFont) 'The dialog forgets the family that was chosen in it.'
    Assert ((Combo-Choice 'WordingStyleSizeCombo') -ceq $styledSize) 'The dialog forgets the size that was chosen in it.'
    Assert ((Toggle-State (Find-Id 'WordingStyleBoldCheck')) -eq [Windows.Automation.ToggleState]::On) 'The dialog forgets the chosen bold.'
    Save-Shot '06-style-dialog-chosen.png'
    Close-Style-Dialog 'Apply'
    $styled = Wait-AppStatus ($brandRow + ' prints in its chosen typography*') 'the card to report the chosen typography'
    Assert ($styled -clike '*A window that opens after this shows it*') "The typography notice does not say when the window changes: $styled"
    Assert ((Style-Stored-Count) -eq 1) 'A chosen typography is not stored in its own row.'
    Assert ((Invoke-OwnedSql "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;" @{key=($stylePrefix + $brandKey)}) -ceq $styledRow) `
        'The stored typography is not what was chosen in the dialog.'
    Assert ((Audit-Count 'ApplicationWordingStyled') -eq 1) 'A chosen typography is not audited once.'
    $styledAudit = [string](Invoke-OwnedSql "SELECT Details FROM ActivityLog WHERE Action = 'ApplicationWordingStyled' ORDER BY Id DESC LIMIT 1;")
    Assert ($styledAudit -clike ($brandRow + '*') -and $styledAudit -clike '*Georgia*' -and $styledAudit -clike '*9.5pt*') `
        "The audit line does not say what was chosen: $styledAudit"
    Assert ($styledAudit -clike '*was the typography the application was built with*') "The audit line does not say what stood before: $styledAudit"
    Assert ((App-Stored-Count) -eq 4) 'Choosing a typography renamed a wording.'
    Assert ((Request-Stored-Count) -eq 1) 'Choosing a typography reached the request page.'
    # The header of the entry page is styled the same way, so the typography is not a thing of the login page alone.
    Open-Style-Dialog $roleKey
    Select-Combo 'WordingStyleFontCombo' 'Verdana'
    Set-Check 'WordingStyleItalicCheck' 'On'
    Close-Style-Dialog 'Apply'
    [void](Wait-AppStatus ($roleRow + ' prints in its chosen typography*') 'the card to report the second typography')
    Assert ((Style-Stored-Count) -eq 2) 'A second chosen typography did not get its own row.'
    Assert ((Invoke-OwnedSql "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;" @{key=($stylePrefix + $roleKey)}) -ceq 'font=Verdana;italic=1') `
        'The second typography was not stored the way it was chosen.'
    Assert ((Audit-Count 'ApplicationWordingStyled') -eq 2) 'Each chosen typography is audited on its own.'
    Write-Output 'PASS The vendor account gives one wording the font, size, weight and colour of the printed sheet.'

    # A window that was already open keeps its title, because the rename reaches the windows that open after it.
    Assert ((Title-Text) -ceq (Title-Of $designedApp 'Dashboard')) 'An open dashboard retitled itself mid session.'

    # The login page that the sign out brings back prints the renamed brand line and the renamed application name.
    Sign-Out 'AdminSignOutButton'
    Assert-Title (Title-Of $renamedApp 'Login') 'The reopened login window did not take the renamed application name.'
    Assert ((Element-Text 'LoginBrandFirstText') -ceq $renamedBrand) 'The login brand line kept its designed wording.'
    $brandStyled = Text-Box 'LoginBrandFirstText'
    Assert ($brandStyled.Height -lt $brandDesigned.Height) 'The renamed brand line did not shrink to the chosen size.'
    Assert ((Element-Text 'LoginBrandSecondText') -ceq 'RHU Clinical Laboratory') 'A rename of one brand line moved the other.'
    Assert ((Element-Text 'PasswordLabelText') -ceq 'Password') 'An untouched login wording lost its designed text.'
    Save-Shot '03-login-renamed.png'
    Write-Output 'PASS A login page that opens after the save prints the renamed brand line and title.'

    Login $staff 'SignOutButton'
    Assert-Title (Title-Of $renamedApp $renamedEntryTitle) 'The entry window title did not take the renamed module.'
    Assert ((Element-Text 'EntryRoleHeaderText') -ceq $renamedRole) 'The entry header was not renamed for the staff who encodes.'
    Assert ((Element-Text 'LaboratoryEntriesTab') -ceq $designedEntriesTab) 'A standing control of the app bar was renamed.'
    # A typeface is invisible to automation, so the reach of a chosen typography is read from the rows that hold it:
    # exactly the two wordings that were styled own one, so no control of this window carries the style of another.
    $styledKeys = @($brandKey, $roleKey | Sort-Object) -join '|'
    $styleQuery = "SELECT group_concat(key, '|') FROM (SELECT substr(SettingKey, 19) AS key FROM ApplicationSettings WHERE substr(SettingKey, 1, 18) = @prefix ORDER BY key);"
    Assert ((Invoke-OwnedSql $styleQuery @{prefix=$stylePrefix}) -ceq $styledKeys) 'A chosen typography reaches a wording nobody styled.'
    Assert ((Element-Text 'PatientInformationBandText') -ceq 'PATIENT INFORMATION') 'An untouched section band lost its designed wording.'
    Assert ((Element-Text 'SignOutButton') -ceq 'Sign Out') 'A renamed header changed a button nobody renamed.'
    Assert ((Element-Text 'LetterheadMunicipalityText') -ceq $renamedRequestLine) 'A renamed window took the request page rename with it.'
    Assert ((Element-Text 'LetterheadClinicText') -ceq $designedClinic) 'The request page letterhead changed without a rename.'
    Save-Shot '04-entry-renamed.png'
    Write-Output 'PASS The renamed header and window title reach the staff session that follows.'
    Sign-Out 'SignOutButton'

    Login $superAdmin
    Assert-Title (Title-Of $renamedApp 'Dashboard') 'The reopened dashboard did not take the renamed application name.'
    Assert ((Element-Text 'AdminIdentityText').Contains($renamedApp)) 'The dashboard identity line did not follow the renamed application name.'
    Assert ((Element-Text 'AdminHeaderText') -ceq 'Laboratory Administrator') 'A rename of the application name moved the administrator header.'
    Enter-SuperAdminPage

    # One title goes back on its own, and only its own row leaves the settings table.
    Invoke-Id 'AppWordingReset_title_entry'
    $reset = Wait-AppStatus 'Title bar of the laboratory entry window prints the wording the application was built with again*' 'one title to return'
    Assert ($reset -clike '*Title bar of the laboratory entry window*') "The reset notice does not name the wording: $reset"
    Assert ((App-Stored-Count) -eq 3) 'Resetting one wording left more than one row behind.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = @key;" @{key=($appPrefix + $entryTitleKey)}) -eq 0) `
        'The reset wording kept its settings row.'
    Assert ((Get-AppWording $entryTitleKey) -ceq $designedEntryTitle) 'The manager still shows the reset title.'
    Assert ((Get-AppWording $appNameKey) -ceq $renamedApp) 'One reset took another rename with it.'
    Assert ((Audit-Count 'ApplicationWordingReset') -eq 1) 'A single reset is not audited once.'
    Write-Output 'PASS One reset returns one window title and leaves the other renames stored.'

    # Nothing on the card puts the whole face back at once, so returning every wording is the pair under each heading,
    # and neither of them can reach the request page rows.
    Invoke-Id 'AppWordingGroupReset_header'
    $all = Wait-AppStatus 'Top header and title bar of the laboratory entry page: 2 wordings print the wording the application was built with again*' 'the heading to return its wordings'
    Assert ($all -clike '*2 wordings*') "The heading reset did not count the renamed wordings under it: $all"
    Assert ((App-Stored-Count) -eq 1) 'A heading reset left a wording row of its own heading behind.'
    Invoke-Id 'AppWordingGroupReset_brand'
    $backLogin = Wait-AppStatus 'Login page: 1 wording prints the wording the application was built with again*' 'the login page to return'
    Assert ($backLogin -clike 'Login page:*') "The heading reset speaks of something else: $backLogin"
    Assert ((App-Stored-Count) -eq 0) 'Resetting every heading left an application wording row behind.'
    Assert ((Request-Stored-Count) -eq 1) 'Resetting the application wordings emptied the request page.'
    Assert ((Get-RequestWording 'letterhead.municipality') -ceq $renamedRequestLine) 'The request card forgot its rename.'
    Assert ((Get-AppWording $appNameKey) -ceq $designedApp -and (Get-AppWording $brandKey) -ceq $designedBrand) `
        'The manager still shows a rename that was reset.'
    Assert ((Audit-Count 'ApplicationWordingsReset') -eq 2) 'A reset under each heading is audited once apiece.'
    Write-Output 'PASS Each heading returns its own wordings and leaves the request page rename standing.'

    # A reset of the names puts the words back and leaves the chosen typography standing, because the two are kept in
    # their own rows. The dialog reads back what stands, and its own button is what takes the typography away again.
    Assert ((App-Stored-Count) -eq 0 -and (Style-Stored-Count) -eq 2) 'Resetting the names took a chosen typography with it.'
    Open-Style-Dialog $brandKey
    Assert ((Combo-Choice 'WordingStyleFontCombo') -ceq $styledFont) 'The dialog forgets the family that stands.'
    Assert ((Combo-Choice 'WordingStyleSizeCombo') -ceq $styledSize) 'The dialog forgets the size that stands.'
    Assert ((Combo-Choice 'WordingStyleColourCombo') -ceq $styledColour) 'The dialog forgets the colour that stands.'
    Assert ((Toggle-State (Find-Id 'WordingStyleBoldCheck')) -eq [Windows.Automation.ToggleState]::On) 'The dialog forgets the weight that stands.'
    Assert ((Toggle-State (Find-Id 'WordingStyleItalicCheck')) -eq [Windows.Automation.ToggleState]::Indeterminate) `
        'A property nobody chose does not read as the design of the application.'
    Assert ((Element-Text 'WordingStyleSampleText') -clike ($designedBrand + '*') `
        -and (Element-Text 'WordingStyleSampleText') -cnotlike ('*' + $renamedBrand + '*')) `
        'The dialog still samples a wording that was put back.'
    Close-Style-Dialog 'Clear style'
    $cleared = Wait-AppStatus ($brandRow + ' prints with the typography the application was built with*') 'the card to report the cleared typography'
    Assert ($cleared -clike ($brandRow + '*') -and $cleared -cnotlike ('*' + $renamedBrand + '*')) "The notice speaks of something else: $cleared"
    Assert ((Style-Stored-Count) -eq 1) 'Clearing one typography took the row of another with it.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = @key;" @{key=($stylePrefix + $roleKey)}) -eq 1) `
        'The typography that was left standing is not the one the card kept.'
    Assert ((Audit-Count 'ApplicationWordingStyleCleared') -eq 1) 'A cleared typography is not audited once.'
    Assert ((Audit-Count 'ApplicationWordingsReset') -eq 2 -and (Audit-Count 'ApplicationWordingStyled') -eq 2) `
        'Clearing a typography audited something else with it.'
    Assert ((App-Stored-Count) -eq 0 -and (Request-Stored-Count) -eq 1) 'Clearing a typography touched a wording row.'
    # Taking the last typography away empties its own namespace without disturbing the renamed request page.
    Open-Style-Dialog $roleKey
    Close-Style-Dialog 'Clear style'
    [void](Wait-AppStatus ($roleRow + ' prints with the typography the application was built with*') 'the card to report the second clearing')
    Assert ((Style-Stored-Count) -eq 0) 'Clearing every typography left a row behind.'
    Assert ((Audit-Count 'ApplicationWordingStyleCleared') -eq 2) 'Each cleared typography is audited on its own.'
    Save-Shot '07-style-cleared.png'
    Write-Output 'PASS The typography stands on its own row and is taken away without touching a name.'

    Sign-Out 'AdminSignOutButton'
    Assert-Title (Title-Of $designedApp 'Login') 'The login page did not return to its built-in title.'
    Assert ((Element-Text 'LoginBrandFirstText') -ceq $designedBrand) 'The login page kept a renamed brand line after the heading resets.'
    $brandCleared = Text-Box 'LoginBrandFirstText'
    Assert ($brandCleared.Height -eq $brandDesigned.Height) 'A cleared typography left the chosen size behind.'
    Login $staff 'SignOutButton'
    Assert-Title (Title-Of $designedApp $designedEntryTitle) 'The entry window kept a renamed title after the heading resets.'
    Assert ((Element-Text 'EntryRoleHeaderText') -ceq $designedRole) 'The entry header kept a rename after the heading resets.'
    # Clearing every typography leaves no style row behind, which is the only way a cleared typeface can be seen here.
    Assert ((Style-Stored-Count) -eq 0) 'A cleared typography still has a settings row.'
    Assert ((Element-Text 'LaboratoryEntriesTab') -ceq $designedEntriesTab) 'A standing control of the app bar prints a renamed text.'
    Assert ((Element-Text 'LetterheadMunicipalityText') -ceq $renamedRequestLine) 'Resetting the wordings undid the request page rename.'
    Assert ((Element-Text 'LetterheadClinicText') -ceq $designedClinic) 'The request page letterhead changed during the resets.'
    Save-Shot '05-reset-designed.png'
    Write-Output 'PASS The windows print their built-in wordings again while the request page keeps its rename.'
    Sign-Out 'SignOutButton'

    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM laboratoryrequest;") -eq 0) 'The wording manager wrote a laboratory record.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM Users;") -eq $usersBefore) 'The wording manager added or removed an account.'
    Assert ((Invoke-OwnedSql "SELECT group_concat(name, '|') FROM (SELECT name FROM sqlite_master ORDER BY name);") -ceq $schemaBefore) `
        'Renaming a window wording changed the schema.'
    Write-Output 'PASS Renaming the login page and the windows touches no record, account or schema object.'

    # Every heading of the card carries its own save and reset, so the login page can be renamed and undone without
    # committing or clearing a wording of the sections beside it.
    Login ([pscustomobject]@{ Id=$superUserId; Name='super.admin'; Password=$superAdminPassword })
    Enter-SuperAdminPage
    $sectionAuditBefore = Audit-Count 'ApplicationWordingsUpdated'
    $sectionResetBefore = Audit-Count 'ApplicationWordingsReset'
    Assert (!(Find-Id 'AppWordingGroupSave_brand').Current.IsEnabled -and !(Find-Id 'AppWordingGroupSave_header').Current.IsEnabled) `
        'A section offers its save before one of its wordings was typed.'
    Set-AppWording $brandKey $renamedBrand
    Set-AppWording $roleKey $renamedRole
    [void](Wait-For { (Find-Id 'AppWordingGroupSave_brand').Current.IsEnabled } 'the login page save to wake' 20)
    Assert ((Find-Id 'AppWordingGroupSave_header').Current.IsEnabled) 'The section of a staged wording does not offer its save.'
    Assert (!(Find-Id 'AppWordingGroupSave_title') -and !(Find-Id 'AppWordingGroupReset_title')) `
        'The card still offers a section for the window bars that title themselves.'
    Invoke-Id 'AppWordingGroupSave_brand'
    $savedBrand = Wait-AppStatus 'Login page: One wording was saved*' 'the login page to report its own save'
    Assert ($savedBrand -clike 'Login page:*') "The section notice does not say which section it saved: $savedBrand"
    Assert ((App-Stored-Count) -eq 1) 'Saving one section stored a wording of another section.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey = @key;" @{key=($appPrefix + $roleKey)}) -eq 0) `
        'Saving the login page published the staged wording of the entry header.'
    Assert ((Audit-Count 'ApplicationWordingsUpdated') -eq ($sectionAuditBefore + 1)) 'A section save is not audited once.'
    # The reset of a section that carries no rename says so and leaves the rename of another section standing.
    Invoke-Id 'AppWordingGroupReset_header'
    $empty = Wait-AppStatus 'Top header and title bar of the laboratory entry page: nothing was reset*' 'the empty section reset to report'
    Assert ($empty -clike '*nothing was reset*') "The section reset does not say it found nothing: $empty"
    Assert ((App-Stored-Count) -eq 1) 'An empty section reset took the stored rename of another section with it.'
    Assert ((Get-AppWording $brandKey) -ceq $renamedBrand) 'A reset of another section undid the stored login page rename.'
    Invoke-Id 'AppWordingGroupReset_brand'
    $backBrand = Wait-AppStatus 'Login page: 1 wording prints the wording the application was built with again*' 'the login page to return'
    Assert ($backBrand -clike 'Login page:*') "The section reset speaks of something else: $backBrand"
    Assert ((App-Stored-Count) -eq 0) 'The section reset left a wording row of its own section behind.'
    Assert ((Get-AppWording $brandKey) -ceq $designedBrand) 'The manager still shows a login page rename that was reset.'
    Assert ((Audit-Count 'ApplicationWordingsReset') -eq ($sectionResetBefore + 1)) 'A section reset is not audited once.'
    Assert ((Request-Stored-Count) -eq 1 -and (Get-RequestWording 'letterhead.municipality') -ceq $renamedRequestLine) `
        'A section reset of the wording card reached the renamed request page.'
    Save-Shot '08-section-actions.png'
    Write-Output 'PASS Each heading of the card saves and resets only the wordings printed under it.'

    # The name beside the clock is the one wording that prints on a surface which never closes, so it has to move
    # while the workstation runs: the icon is handed to the shell again under the saved name, and handed back again
    # when the heading is reset. The window that hosts the card keeps its own title through both.
    Assert ((Wait-TrayLabel $designedTray 1) -ge 1) `
        ('The notification area never carries the brand the icon was built with: ' + (Tray-Names))
    $trayAuditBefore = Audit-Count 'ApplicationWordingsUpdated'
    $trayResetBefore = Audit-Count 'ApplicationWordingsReset'
    Set-AppWording $trayNameKey $renamedTray
    [void](Wait-For { (Find-Id 'AppWordingGroupSave_tray').Current.IsEnabled } 'the icon heading save to wake' 20)
    Assert (!(Find-Id 'AppWordingGroupSave_brand').Current.IsEnabled -and !(Find-Id 'AppWordingGroupSave_header').Current.IsEnabled) `
        'Staging the icon name woke a save under another heading.'
    Invoke-Id 'AppWordingGroupSave_tray'
    $savedTray = Wait-AppStatus ($trayHeading + ': One wording was saved*') 'the icon heading to report its own save'
    Assert ($savedTray -clike ($trayHeading + ':*')) "The icon save speaks of another heading: $savedTray"
    Assert ((App-Stored-Count) -eq 1) 'Saving the icon name stored a wording of another heading.'
    Assert ((Get-AppWording $appNameKey) -ceq $designedApp) 'Renaming the icon renamed the name the title bars print.'
    Assert ((Title-Text) -ceq (Title-Of $designedApp 'Dashboard')) 'Renaming the icon retitled the window it belongs to.'
    Assert ((Wait-TrayLabel $renamedTray 1) -ge 1) ('The running icon kept the label it was built with: ' + (Tray-Names))
    Assert ((Tray-Count $renamedTray) -eq 1) 'Relabelling the icon left a second icon carrying the new name.'
    $trayAudit = [string](Invoke-OwnedSql "SELECT Details FROM ActivityLog WHERE Action = 'ApplicationWordingsUpdated' ORDER BY Id DESC LIMIT 1;")
    Assert ($trayAudit -clike ('*' + $renamedTray + '*') -and $trayAudit -clike ('*' + $trayRow + '*')) `
        "The icon rename is not audited under its own name: $trayAudit"
    Assert ((Audit-Count 'ApplicationWordingsUpdated') -eq ($trayAuditBefore + 1)) 'The icon save is not audited once.'
    Save-Shot '09-tray-renamed.png'
    Write-Output 'PASS The vendor rename reaches the icon beside the clock while the workstation keeps running.'

    # Putting the heading back hands the brand to the shell again, so an undo is as visible as the rename was, and
    # neither of them can reach the request page rows or the typography of the face.
    Invoke-Id 'AppWordingGroupReset_tray'
    $resetTray = Wait-AppStatus ($trayHeading + ': 1 wording prints the wording the application was built with again*') 'the icon heading to return'
    Assert ($resetTray -clike ($trayHeading + ':*')) "The icon reset speaks of another heading: $resetTray"
    Assert ((App-Stored-Count) -eq 0) 'The icon reset left its own settings row behind.'
    Assert ((Wait-TrayLabel $designedTray 1) -ge 1) ('The reset did not hand the built-in brand back to the icon: ' + (Tray-Names))
    Assert ((Tray-Count $renamedTray) -eq 0) 'The reset left the renamed label on the icon beside the clock.'
    Assert ((Audit-Count 'ApplicationWordingsReset') -eq ($trayResetBefore + 1)) 'The icon reset is not audited once.'
    Assert ((Style-Stored-Count) -eq 0 -and (Request-Stored-Count) -eq 1) 'The icon heading reached the rows of another card.'
    Save-Shot '10-tray-reset.png'
    Write-Output 'PASS The reset of the icon heading hands the built-in brand back without a restart.'
    Sign-Out 'AdminSignOutButton'

    # An ordinary superuser cannot reach the card at all, so the wordings stay the vendor's to set.
    $superuserPassword = 'Su!26-' + [Guid]::NewGuid().ToString('N')
    Assert ((Invoke-OwnedSql @'
UPDATE Users SET PasswordHash=@hash WHERE Username COLLATE BINARY='mrhu.superuser' AND AccountStatus='Active';
SELECT changes();
'@ @{hash=[BCrypt.Net.BCrypt]::HashPassword($superuserPassword,12)}) -eq 1) 'The seeded superuser account must be active.'
    Login ([pscustomobject]@{ Id=0; Name='mrhu.superuser'; Password=$superuserPassword })
    Assert ((Find-Id 'SuperAdminTab') -eq $null) 'The wording card is offered to an account that is not super.admin.'
    Assert ((Find-Id 'AppWording_app_name') -eq $null) 'The application wordings are reachable without super.admin.'
    Assert ((Find-Id 'AppWordingGroupSave_brand') -eq $null) 'A superuser can save the workstation wordings.'
    Write-Output 'PASS A superuser that is not the vendor account never reaches the login page wording manager.'
    Write-Output 'APP WORDING DESKTOP SMOKE PASSED'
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
