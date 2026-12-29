param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$AppPath,
    [switch]$OnlyLicensing,
    [switch]$OnlyFolders
)
$ErrorActionPreference = 'Stop'
if (!$AppPath) { $AppPath = Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe' }
$AppPath = [IO.Path]::GetFullPath($AppPath)
if (!(Test-Path -LiteralPath $AppPath -PathType Leaf)) { throw 'Build the requested app before running this smoke test.' }
if (!(Test-Path -LiteralPath $OutputDirectory -PathType Container)) { throw 'Output directory must exist.' }
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
# BCrypt 4.2.0 ships its net48 assembly as BCrypt-Net-Next.dll, and that build is .NET Standard, so
# PowerShell 5.1 needs the facade DLLs from the cache before it will hash a fixture password.
$bcryptDll = Get-ChildItem -Path (Join-Path $env:USERPROFILE '.nuget/packages/bcrypt.net-next') -Recurse -Include 'BCrypt.Net-Next.dll','BCrypt-Net-Next.dll' | Where-Object FullName -match 'bcrypt.net-next.+.lib.net48.' | Sort-Object FullName -Descending | Select-Object -First 1
if (!$bcryptDll) { throw 'BCrypt.Net-Next is not restored in the NuGet cache.' }
foreach ($facade in @('System.Runtime.CompilerServices.Unsafe','System.Memory')) {
    $dependency = Get-ChildItem -Path (Join-Path $env:USERPROFILE ".nuget/packages/$($facade.ToLower())") -Recurse -Filter "$facade.dll" -ErrorAction SilentlyContinue | Where-Object FullName -match 'lib.net4' | Sort-Object FullName -Descending | Select-Object -First 1
    if (!$dependency) { throw "$facade is not restored in the NuGet cache." }
    Add-Type -Path $dependency.FullName
}
Add-Type -Path $bcryptDll.FullName
if (!('SettingsDesktop' -as [type])) {
    Add-Type -TypeDefinition @'
public static class SettingsDesktop {
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetWindow(System.IntPtr handle, uint command);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetAncestor(System.IntPtr handle, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr handle);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void SwitchToThisWindow(System.IntPtr handle, bool alttab);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr handle, uint message, System.IntPtr wParam, System.IntPtr lParam);
}
'@
}
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$runDirectory = Join-Path $OutputDirectory ([Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $runDirectory) { throw 'Disposable run directory unexpectedly already exists.' }
[void][IO.Directory]::CreateDirectory($runDirectory)
$dataDirectory = Join-Path $runDirectory 'database'
$pdfDirectory = Join-Path $runDirectory 'PDF destination'
[void][IO.Directory]::CreateDirectory($pdfDirectory)
$process = $secret = $window = $null
$ownsDirectory = $false
function Assert([bool]$ok, [string]$message) { if (!$ok) { throw $message } }
function Invoke-OwnedSql([string]$Sql, $Parameters = @{}) {
    Assert ($ownsDirectory -and $env:MRHUMEDLIS_DATA_DIRECTORY -ceq $dataDirectory -and
        (Test-Path -LiteralPath $dataDirectory -PathType Container)) 'Refusing SQL outside this run''s disposable database.'
    Invoke-SqliteScalar $Sql $Parameters
}
function Wait-For([scriptblock]$condition, [string]$description) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt 30)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Find-Id($id, $parent = $window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Find-Name($name, $parent = $window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function Text-Matches($fragment) {
    # A logged action renders as its own text block that also carries the user or entry it touched, so match a fragment
    # anywhere in the visible text instead of requiring one element to be named exactly the stored action.
    @(Controls ([Windows.Automation.ControlType]::Text) | Where-Object { $_.Current.Name -like ('*' + $fragment + '*') }).Count
}
function Controls($type, $parent = $window) {
    $parent.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $type))
}
function Use-Window($id) {
    $script:window = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))
        foreach ($candidate in $windows) { if (Find-Id $id $candidate) { return $candidate } }
    } "window containing $id"
}
function Try-Focus($element) {
    # WinUI refuses UIA SetFocus while another process holds the foreground lock, and that says nothing
    # about whether the window is usable; the native activation and the waits below decide that.
    try { $element.SetFocus() } catch { }
}
function Foreground($target = $window) {
    $handle = [IntPtr]$target.Current.NativeWindowHandle
    Assert ($target.Current.ProcessId -eq $process.Id -or
        [SettingsDesktop]::GetWindow($handle, 4) -eq [IntPtr]$window.Current.NativeWindowHandle) 'Refusing to focus an unrelated window.'
    # Windows keeps a background process from taking the foreground until it sees input, and a focus-stealing toast
    # or editor can hold that lock for the whole run, so after a few plain attempts nudge with an alt tap and the
    # shell's own switch, which is the path an Alt+Tab activation takes.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ([SettingsDesktop]::GetForegroundWindow() -ne $handle) {
        Assert ($timer.Elapsed.TotalSeconds -lt 30) 'Timeout: own window foreground'
        Try-Focus $target
        [void][SettingsDesktop]::SetForegroundWindow($handle)
        if ([SettingsDesktop]::GetForegroundWindow() -ne $handle -and $timer.Elapsed.TotalSeconds -gt 2) {
            [SettingsDesktop]::keybd_event(0x12, 0, 0, [UIntPtr]::Zero)
            [SettingsDesktop]::SwitchToThisWindow($handle, $true)
            [SettingsDesktop]::keybd_event(0x12, 0, 2, [UIntPtr]::Zero)
        }
        Start-Sleep -Milliseconds 150
    }
}
function Scroll-Pattern($control) {
    $scroll = $outer = $null
    while ($control) {
        if ($control.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern, [ref]$scroll) -and $scroll.Current.VerticallyScrollable) { $outer = $scroll }
        $control = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($control)
    }
    $outer
}
function Set-Scroll($scroll, $percent) {
    # WinUI intermittently ignores a percentage request that leaves the horizontal axis at "no change", so ask again
    # with the current horizontal position and finally with one large step before calling the viewer unresponsive.
    $before = $scroll.Current.VerticalScrollPercent
    try { $scroll.SetScrollPercent(-1, $percent) } catch { }
    [void][SettingsDesktop]::DwmFlush()
    if ([Math]::Abs($scroll.Current.VerticalScrollPercent - $before) -gt 0.1) { return }
    try { $scroll.SetScrollPercent($scroll.Current.HorizontalScrollPercent, $percent) } catch { }
    [void][SettingsDesktop]::DwmFlush()
    if ([Math]::Abs($scroll.Current.VerticalScrollPercent - $before) -gt 0.1) { return }
    try { $scroll.Scroll([Windows.Automation.ScrollAmount]::NoAmount, [Windows.Automation.ScrollAmount]::LargeIncrement) } catch { }
    [void][SettingsDesktop]::DwmFlush()
}
function Scroll-Into-View($control) {
    # Virtualized result rows report an empty bounding rectangle until their host realizes them, which no
    # amount of page scrolling achieves; ask the host first, then fall back to stepping the scroll viewer.
    $item = $null
    if ($control.TryGetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern, [ref]$item) -and $item) {
        try { $item.ScrollIntoView() } catch { }
        [void][SettingsDesktop]::DwmFlush()
        if (!$control.Current.IsOffscreen) { return }
    }
    $scroll = Scroll-Pattern $control
    if (!$scroll) { return }
    for ($percent = 0; $percent -le 100; $percent += 2) {
        $before = $scroll.Current.VerticalScrollPercent
        Set-Scroll $scroll $percent
        if ([Math]::Abs($before - $percent) -gt 0.5) {
            [void](Wait-For {
                !$control.Current.IsOffscreen -or [Math]::Abs($scroll.Current.VerticalScrollPercent - $before) -gt 0.1
            } ('scroll toward ' + $control.Current.AutomationId))
        }
        if (!$control.Current.IsOffscreen) { break }
    }
}
function Focus-Control($control, $target = $window) {
    Assert ($null -ne $control) 'Required control is missing.'
    Foreground $target
    if ($control.Current.IsOffscreen) {
        # Move focus out first; otherwise WinUI may scroll the old focused editor back into view.
        $outside = Find-Id 'AdminSignOutButton' $target
        if ($outside -and $outside.Current.IsEnabled) {
            Try-Focus $outside
            [void](Wait-For { $outside.Current.HasKeyboardFocus } 'focus outside settings scroll viewer')
        }
        Scroll-Into-View $control
    }
    [void](Wait-For { !$control.Current.IsOffscreen } ('control visible: ' + $control.Current.AutomationId))
    if ($control.Current.IsKeyboardFocusable) {
        Try-Focus $control
        [void](Wait-For {
            $focused = [Windows.Automation.AutomationElement]::FocusedElement
            while ($focused) {
                if ([Windows.Automation.Automation]::Compare($focused, $control)) { return $true }
                $focused = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($focused)
            }
        } 'control received focus')
    }
}
function Invoke-Control($control) {
    Focus-Control $control
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Invoke-Id($id) {
    Invoke-Control (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id")
}
function Invoke-Name($name) {
    Invoke-Control (Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsEnabledProperty, $true))))
    } "enabled button $name")
}
function Test-OwnedWindow($target) {
    try {
        $siblings = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))
        return @($siblings | Where-Object { $_.Current.NativeWindowHandle -eq $target.Current.NativeWindowHandle }).Count -gt 0
    } catch { return $false }
}
function Find-Dialog-Button($parent, $name) {
    try {
        return $parent.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsEnabledProperty, $true))))
    } catch { return $null }
}
function Close-Preview {
    # An unsaved preview answers two prompts before it may close: whether to save, then the notice that no new
    # PDF was written. A preview whose PDF already exists closes without either. A leftover prompt keeps the
    # parent window disabled, so wait for the window itself to disappear before returning to it.
    $preview = $window
    if (Test-OwnedWindow $preview) {
        # A preview that has just written its PDF can stop answering the window pattern, so ask the window itself
        # to close when the pattern is gone; either path leaves the same prompts to answer.
        $pattern = $null
        $closed = $false
        if ($preview.TryGetCurrentPattern([Windows.Automation.WindowPattern]::Pattern, [ref]$pattern) -and $pattern) {
            try { $pattern.Close(); $closed = $true } catch { $closed = $false }
        }
        if (!$closed) {
            $handle = [IntPtr]$preview.Current.NativeWindowHandle
            Assert ($preview.Current.ProcessId -eq $process.Id -and $handle -ne [IntPtr]::Zero) 'Refusing to close a window outside this run.'
            [void][SettingsDesktop]::PostMessage($handle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)
        }
        foreach ($answer in @('No', 'OK')) {
            $timer = [Diagnostics.Stopwatch]::StartNew()
            while ($timer.Elapsed.TotalSeconds -lt 10 -and (Test-OwnedWindow $preview)) {
                $button = Find-Dialog-Button $preview $answer
                if ($button) { Invoke-Control $button; break }
                Start-Sleep -Milliseconds 150
            }
        }
        [void](Wait-For { !(Test-OwnedWindow $preview) } 'preview window closed')
    }
    Use-Window 'SettingsTab'
    Ready
}
function Value-Pattern($control) {
    Assert ($null -ne $control) 'Required value control is missing.'
    if ($control.Current.ControlType -eq [Windows.Automation.ControlType]::ComboBox) {
        $control = $control.FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
        Assert ($null -ne $control) 'Editable combo has no inner Edit.'
    }
    $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
}
function Set-Value($control, [string]$value) {
    Focus-Control $control
    $pattern = Value-Pattern $control
    Assert (!$pattern.Current.IsReadOnly) 'Result field is unexpectedly read-only.'
    $pattern.SetValue($value)
    [void](Wait-For { (Value-Pattern $control).Current.Value -ceq $value } 'exact value readback')
}
function Set-Text($id, $value) { Set-Value (Find-Id $id) $value }
function Get-Text($id) { (Value-Pattern (Find-Id $id)).Current.Value }
function Ready {
    $stable = [Diagnostics.Stopwatch]::new()
    [void](Wait-For {
        $c = Find-Id 'AdminStatusText'
        if ($c -and $c.Current.Name -eq 'Ready' -and (Find-Id 'AdminSignOutButton').Current.IsEnabled) {
            if (!$stable.IsRunning) { $stable.Start() }
            return $stable.ElapsedMilliseconds -ge 200
        }
        $stable.Reset()
        return $false
    } 'administrator ready')
}
function Tab($id) {
    $tab = Find-Id $id
    Focus-Control $tab
    $toggle = $tab.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $toggle.Toggle()
    Ready
    Assert ($toggle.Current.ToggleState -eq [Windows.Automation.ToggleState]::On) "Tab did not open: $id"
}
function Select-Combo($id, $name) {
    $combo = Wait-For { Find-Id $id } "combo $id"
    Focus-Control $combo
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    # WinUI popup choices may be siblings, not descendants of the ComboBox.
    $item = Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)))
    } "selectable choice $name"
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { $expand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed } 'combo closed')
    [void](Wait-For { $selected = Find-Id $id; if ($selected) { $items = $selected.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection(); $items.Count -eq 1 -and $items[0].Current.Name -ceq $name } } "selected $name")
}
function Login($username, $loginPassword, $landing = 'AdminSignOutButton') {
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'login ready')
    Set-Text 'UsernameInput' $username
    $show = (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($show.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $show.Toggle() }
    Set-Text 'PasswordRevealInput' $loginPassword
    $captcha = ((Controls ([Windows.Automation.ControlType]::Text)) | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Assert (![string]::IsNullOrEmpty($captcha)) 'Login CAPTCHA was not found.'
    Set-Text 'CaptchaInput' $captcha
    Invoke-Id 'LoginButton'
    Use-Window $landing
    if ($landing -ne 'AdminSignOutButton') {
        # Laboratory staff land on the entry window, which reports itself through the encoding line.
        [void](Wait-For { $c = Find-Id $landing; $c -and $c.Current.IsEnabled } 'laboratory entry ready')
        Assert ((Find-Id 'EnteredByText').Current.Name.Contains($username)) "Unexpected laboratory entry account: $username"
        return
    }
    Ready
    Assert ((Find-Id 'AdminIdentityText').Current.Name.Contains($username)) 'Unexpected logged-in account.'
}
function Check-StaffAccount($username, $loginPassword) {
    # Laboratory staff reach only the entry window: no Settings tab, no administration route, no license override.
    Login $username $loginPassword 'SignOutButton'
    $entries = Find-Id 'LaboratoryEntriesTab'
    Focus-Control $entries
    $entries.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    [void](Wait-For { $c = Find-Id 'EntriesStatusText'; $c -and !$c.Current.IsOffscreen -and $c.Current.Name -eq 'Ready' } 'laboratory entries ready')
    foreach ($id in @('SettingsTab', 'SuperAdminTab', 'WorkstationLicenseTab', 'AdministrationButton', 'EditEntrySearchInput', 'ExportLaboratoryButton', 'DeleteUserButton', 'RemoveLicenseButton')) {
        Assert (!(Find-Id $id)) "Settings control $id reached the laboratory window for $username."
    }
    Capture ("settings-hidden-$username.png")
    Invoke-Id 'SignOutButton'
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'signed out')
    Write-Output "PASS $username signs into the laboratory window; no Settings, administration route or license override is reachable."
}
function Check-SharedSettings($username, $loginPassword) {
    # Settings is open to any active Administrator or Superuser account, but the workstation license page belongs to
    # super.admin alone, and so do the raw data exports and the setup copy, while permanent deletion stays with the
    # seeded accounts. This phase proves all three groups stay out of reach.
    Login $username $loginPassword
    $tab = Find-Id 'SettingsTab'
    Assert ($tab -and !$tab.Current.IsOffscreen) "Settings is hidden from $username."
    $before = [int](Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog;")
    Tab 'SettingsTab'; Ready
    $pdfFolder = Get-Text 'PdfFolderText'
    Assert ([IO.Path]::IsPathRooted($pdfFolder)) "$username cannot read the PDF save folder: $pdfFolder"
    # Presence, not visibility: the Settings page is one long scroll, so a lower section starts offscreen.
    foreach ($id in @('EditEntrySearchInput', 'ExportGeneratedReportButton')) {
        Assert ([bool](Find-Id $id)) "Settings control $id is missing for $username."
    }
    # The raw records and the setup files of the whole workstation leave it to one account, so the export section stays
    # collapsed here rather than merely disabled.
    foreach ($id in @('ExportLaboratoryButton', 'ExportUsersButton', 'CopySetupButton')) {
        Assert (!(Find-Id $id)) "Vendor export control $id reached the Settings page for $username."
    }
    # Permanent deletion is not shared with administrators, so its whole section stays out of the page for them.
    foreach ($id in @('DeleteUserButton', 'DeleteEntryButton', 'DeleteUserSearchInput', 'DeleteEntrySearchInput')) {
        Assert (!(Find-Id $id)) "Settings control $id reached the deletion section for $username."
    }
    # The license readouts, the key generator and both vendor tabs never reach another account.
    foreach ($id in @('SuperAdminTab', 'WorkstationLicenseTab', 'AboutVersionText', 'AboutProductIdText', 'AboutComputerNameText', 'AboutDeviceIdText',
        'AboutLicenseStatusText', 'AboutRemainingDaysText', 'AboutLicenseTermText', 'LicenseDeviceIdInput', 'LicenseProductIdInput',
        'LicenseDaysInput', 'LicenseHashTextPreview', 'GeneratedLicenseKeyText', 'GenerateLicenseKeyButton', 'CopyLicenseKeyButton',
        'CopyDeviceIdButton', 'OpenActivationButton', 'RemoveLicenseButton')) {
        Assert (!(Find-Id $id)) "License control $id reached the Settings page for $username."
    }
    Assert ($before -eq [int](Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog;")) "$username reading Settings wrote activity history."
    Capture ("settings-shared-$username.png")
    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'signed out')
    Write-Output "PASS $username opens Settings; the license page, key generator and deletion controls stay out of reach."
}
function Capture($name) {
    Assert ($window.Current.ProcessId -eq $process.Id) 'Refusing to capture an unrelated window.'
    Foreground
    Assert ($process.WaitForInputIdle(5000)) 'Own application did not become input-idle for screenshot.'
    Assert ([SettingsDesktop]::DwmFlush() -eq 0) 'Desktop frame synchronization failed.'
    $r = $window.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$r.Width, [int]$r.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bitmap.Size); $bitmap.Save((Join-Path $runDirectory $name)) }
    finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function Picker {
    $mainHandle = [IntPtr]$window.Current.NativeWindowHandle
    Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition)
        foreach ($candidate in $windows) {
            if ($candidate.Current.ProcessId -ne $process.Id -and [SettingsDesktop]::GetWindow([IntPtr]$candidate.Current.NativeWindowHandle, 4) -ne $mainHandle) { continue }
            foreach ($edit in (Controls ([Windows.Automation.ControlType]::Edit) $candidate)) {
                if ($edit.Current.IsEnabled -and !$edit.Current.IsOffscreen -and $edit.Current.Name -in @('File name:', 'Folder:')) {
                    $handle = [SettingsDesktop]::GetAncestor([IntPtr]$edit.Current.NativeWindowHandle, 2)
                    Assert ($handle -ne [IntPtr]::Zero) 'Picker filename has no native dialog window.'
                    return @{Window=[Windows.Automation.AutomationElement]::FromHandle($handle);Edit=$edit}
                }
            }
        }
    } 'owned file/folder picker'
}
function Send-Literal($text) {
    # SendKeys reads these characters as directives, so each one has to be wrapped to arrive as plain text.
    $escaped = [regex]::Replace($text, '([+^%~()\[\]{}])', '{$1}')
    [Windows.Forms.SendKeys]::SendWait($escaped)
}
function Get-FolderDialogs {
    # The dialog names several elements "Folder:": its static label, the combo box, and the edit inside that combo.
    # Only the edit carries a value, so resolve one per dialog root and record the rest for the failure report.
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
    $seen = @{}
    $found = @()
    foreach ($root in [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, $condition)) {
        $labels = @($root.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::NameProperty, 'Folder:')))
        if (!$labels.Count) { continue }
        $edits = @($root.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)) |
            Where-Object { $_.Current.Name -like 'Folder*' -and $_.Current.IsEnabled -and !$_.Current.IsOffscreen })
        $edit = $null
        $value = $null
        foreach ($candidate in $edits) {
            if ($candidate.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$value)) { $edit = $candidate; break }
        }
        $anchor = if ($edit) { $edit } else { $labels[0] }
        $handle = [SettingsDesktop]::GetAncestor([IntPtr]$anchor.Current.NativeWindowHandle, 2)
        if ($handle -eq [IntPtr]::Zero) { $handle = [IntPtr]$root.Current.NativeWindowHandle }
        if ($handle -eq [IntPtr]::Zero -or $seen.ContainsKey([int64]$handle)) { continue }
        $seen[[int64]$handle] = $true
        $found += , @{Window=[Windows.Automation.AutomationElement]::FromHandle($handle);Edit=$edit;Value=$value;
            Labels=@($labels | ForEach-Object { $_.Current.ControlType.ProgrammaticName });
            Edits=@($edits | ForEach-Object { "$($_.Current.ControlType.ProgrammaticName)[$($_.Current.Name)]" })}
    }
    $found
}
function Click-Control($control) {
    # The dialog's name combo refuses programmatic focus, so give it focus the way a user does: a real click inside
    # its own rectangle. Only controls of this run's own process are ever clicked.
    Assert ($control.Current.ProcessId -eq $process.Id) 'Refusing to click a control outside this run''s process.'
    $r = $control.Current.BoundingRectangle
    Assert ($r.Width -gt 0 -and $r.Height -gt 0) 'Refusing to click a control without a visible rectangle.'
    Assert ([SettingsDesktop]::SetCursorPos([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))) 'Moving the pointer failed.'
    [void][SettingsDesktop]::mouse_event(0x2, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [void][SettingsDesktop]::mouse_event(0x4, 0, 0, 0, [UIntPtr]::Zero)
}
function Show-FolderDialogState($dialogs) {
    foreach ($d in $dialogs) {
        $views = @($d.Window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)) |
            Where-Object { $_.Current.Name.StartsWith('Refresh "') } | ForEach-Object { $_.Current.Name })
        $entered = if (!$d.Edit) { 'no value-bearing edit' } else { try { [string]$d.Value.Current.Value } catch { 'unreadable' } }
        $focused = [Windows.Automation.AutomationElement]::FocusedElement
        $focus = if ($focused) { "$($focused.Current.ControlType.ProgrammaticName)/[$($focused.Current.Name)]" } else { 'none' }
        Write-Output ("FOLDER_DIALOG=[$($d.Window.Current.Name)] view=$($views -join ',') field=[$entered] labels=$(($d.Labels) -join ',') edits=$(($d.Edits) -join ',') focused=$focus")
    }
}
function Test-FieldEntered($value, $path) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 5) {
        if ($value.Current.Value -ceq $path) { return $true }
        Start-Sleep -Milliseconds 150
    }
    return $value.Current.Value -ceq $path
}
function Pick-Folder($path) {
    # The hosted folder dialog refuses programmatic focus on its name combo and ignores a value set through UIA
    # alone, so each attempt clicks the field and types the path as real keystrokes, and only then tries the file
    # dialog's set-then-nudge sequence. The dialog opens after the invoke returns, so absence proves nothing until
    # one has appeared, and a second instance can still be coming once the first is answered.
    $leaf = Split-Path -Path $path -Leaf
    [void](Wait-For { @(Get-FolderDialogs).Count } 'folder dialog opened')
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 20) {
        $dialogs = @(Get-FolderDialogs)
        if (!$dialogs) {
            Start-Sleep -Milliseconds 300
            if (!( @(Get-FolderDialogs).Count )) { return }
            continue
        }
        foreach ($d in $dialogs) {
            if (!$d.Edit) { continue }
            Foreground $d.Window
            Click-Control $d.Edit
            Assert ([SettingsDesktop]::GetForegroundWindow() -eq [IntPtr]$d.Window.Current.NativeWindowHandle) 'Refusing keyboard input outside the owned folder dialog.'
            $value = $d.Value
            [Windows.Forms.SendKeys]::SendWait('^a')
            Send-Literal $path
            if (!(Test-FieldEntered $value $path)) {
                # Keystrokes can land on the dialog's view instead of its name field, so fall back to the sequence
                # the file dialog accepts: a programmatic value followed by one real keystroke commits it.
                try { $value.SetValue($path) } catch { }
                [Windows.Forms.SendKeys]::SendWait('{END} {BACKSPACE}')
                if (!(Test-FieldEntered $value $path)) {
                    Show-FolderDialogState @($d)
                    continue
                }
            }
            $ok = Find-Id '1' $d.Window
            if ($ok) { $ok.SetFocus(); $ok.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
        }
        Start-Sleep -Milliseconds 400
    }
    Show-FolderDialogState @(Get-FolderDialogs)
    throw "Folder picker refused '$path' (showing '$leaf')."
}
function Cancel-FolderDialog {
    # A closing hosted dialog can still be listed beside the one that just opened, and cancelling the stale window
    # leaves the live one waiting for an answer that never comes, so dismiss every dialog this process owns.
    [void](Wait-For { @(Get-FolderDialogs).Count } 'folder dialog opened')
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 20) {
        $dialogs = @(Get-FolderDialogs)
        if (!$dialogs) { return }
        foreach ($d in $dialogs) {
            try {
                $cancel = Find-Id '2' $d.Window
                if ($cancel) { $cancel.SetFocus(); $cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
                else { Foreground $d.Window; [Windows.Forms.SendKeys]::SendWait('{ESC}') }
            } catch { }
        }
        Start-Sleep -Milliseconds 300
    }
    Show-FolderDialogState @(Get-FolderDialogs)
    throw 'Folder picker stayed open after cancellation.'
}
function Pick-Path($path, [switch]$Folder) {
    if ($Folder) { Pick-Folder $path; return }
    $picker = Picker
    Focus-Control $picker.Edit $picker.Window
    $value = $picker.Edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $value.SetValue($path)
    [void](Wait-For { $value.Current.Value -eq $path } 'picker target entered')
    Assert ($picker.Edit.Current.HasKeyboardFocus) 'Refusing keyboard input outside the owned picker filename.'
    # The shell only commits text it sees typed, so the programmatic value needs a real keystroke before the tab:
    # the literal space is typed and the following backspace removes it, leaving the entered path untouched.
    # PowerShell 5.1 SendKeys has no SPACE keyword, so the space must stay a bare character.
    [Windows.Forms.SendKeys]::SendWait('{END} {BACKSPACE}{TAB}')
    $stable = [Diagnostics.Stopwatch]::new()
    [void](Wait-For {
        if ($value.Current.Value -ceq $path) {
            if (!$stable.IsRunning) { $stable.Start() }
            return $stable.ElapsedMilliseconds -ge 250
        }
        $stable.Reset()
        return $false
    } 'picker target committed after focus change')
    $button = Find-Id '1' $picker.Window
    if (!$button) { throw 'Picker confirmation button not found.' }
    $button.SetFocus()
    Assert ($value.Current.Value -ceq $path) 'Picker filename changed before confirmation.'
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Cancel-Picker {
    $picker = Picker
    (Find-Id '2' $picker.Window).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Scroll-To($id) {
    # The settings page nests scrollable ancestors, and right after a tab switch its extent is still zero, so one
    # reveal attempt can find nothing to scroll. Repeat until the control reports itself on screen, and report the
    # geometry if the page refuses: the interactions that follow each scroll their own target anyway.
    Focus-Control (Find-Id 'AdminSignOutButton')
    $control = Find-Id $id
    Assert ($null -ne $control) "Required control $id is missing."
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 20 -and $control.Current.IsOffscreen) {
        Scroll-Into-View $control
        Start-Sleep -Milliseconds 200
    }
    $r = $control.Current.BoundingRectangle
    $w = $window.Current.BoundingRectangle
    Write-Output ("SCROLL_TO=$id offscreen=$($control.Current.IsOffscreen) control=$([int]$r.X),$([int]$r.Y),$([int]$r.Width)x$([int]$r.Height)" +
        " window=$([int]$w.X),$([int]$w.Y),$([int]$w.Width)x$([int]$w.Height)")
}
function Find-User($name) {
    Set-Text 'DeleteUserSearchInput' $name
    Invoke-Id 'FindDeleteUserButton'; Ready
    Select-Combo 'DeleteUserInput' $name
}
function Find-Entry($patientId) {
    Set-Text 'DeleteEntrySearchInput' $patientId
    Invoke-Id 'FindDeleteEntryButton'; Ready
    Select-Combo 'DeleteEntryInput' $patientId
}
function Confirm-Deletion($text) {
    [void](Wait-For { Find-Id 'DeletionConfirmInput' } 'typed deletion dialog')
    if ((Find-Name 'Delete Permanently').Current.IsEnabled) { throw 'Deletion is enabled before typed confirmation.' }
    Set-Text 'DeletionConfirmInput' 'wrong-confirmation'
    if ((Find-Name 'Delete Permanently').Current.IsEnabled) { throw 'Deletion accepts incorrect confirmation.' }
    Set-Text 'DeletionConfirmInput' $text
    Invoke-Name 'Delete Permanently'
    Ready
}
function Result-Rows {
    # Layout panels and ItemsControl may have no native UIA peers. Pair leaf controls
    # in template order, with each EditResultInput starting a new row (as in Fecalysis).
    $condition = [Windows.Automation.OrCondition]::new([Windows.Automation.Condition[]]@(
        @('EditResultInput','EditDescriptionInput','EditAfbFieldInput') | ForEach-Object {
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $_)
        }
    ))
    $row = $null
    foreach ($control in $window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
        if ($control.Current.AutomationId -eq 'EditResultInput') {
            if ($row) {
                Assert ($row.Description -and $row.AfbField) 'Incomplete result row before the next row.'
                [pscustomobject]$row
            }
            $row = [ordered]@{Result=$control;Description=$null;AfbField=$null}
        } else {
            Assert ($null -ne $row) 'Result detail appeared before a result; refusing ambiguous row pairing.'
            $key = if ($control.Current.AutomationId -eq 'EditDescriptionInput') { 'Description' } else { 'AfbField' }
            Assert ($null -eq $row[$key]) 'Duplicate result field before the next row.'
            $row[$key] = $control
        }
    }
    if ($row) {
        Assert ($row.Description -and $row.AfbField) 'Incomplete final result row.'
        [pscustomobject]$row
    }
}
function Assert-EditorValues($expected) {
    $rows = @(Result-Rows)
    Assert ($rows.Count -eq $expected.Count) 'Loaded result row count changed.'
    foreach ($label in @('Specimen 1','Specimen 2','AFB examination','/100 fields','No AFB seen')) {
        $text = Find-Name $label
        Assert ($text -and $text.Current.ControlType -eq [Windows.Automation.ControlType]::Text) "Saved TEST/metadata is missing or not read-only text: $label"
    }
    for ($i = 0; $i -lt $rows.Count; $i++) {
        foreach ($field in @('Result','Description','AfbField')) {
            $control = $rows[$i].$field
            Focus-Control $control
            $value = Value-Pattern $control
            Assert (!$value.Current.IsReadOnly -and $value.Current.Value -ceq $expected[$i].$field) "Exact loaded row $($i + 1) $field mismatch."
        }
    }
}
function Set-ResultRow([int]$index, $values) {
    $rows = @(Result-Rows)
    Assert ($index -ge 0 -and $index -lt $rows.Count) 'Requested correction row is missing.'
    foreach ($field in @('Result','Description','AfbField')) { Set-Value $rows[$index].$field $values.$field }
    # Commit any LostFocus binding even if Save is enabled only after dirty detection.
    Focus-Control (Find-Id 'CancelResultEditButton')
}
function Load-Correction {
    Set-Text 'EditEntrySearchInput' 'SETTINGS-CORRECTION'
    Invoke-Id 'FindEditEntryButton'; Ready
    Select-Combo 'EditEntryInput' 'SETTINGS-CORRECTION'
    Invoke-Id 'LoadEditEntryButton'; Ready
    [void](Wait-For { @(Result-Rows).Count -eq 2 -and (Find-Id 'CancelResultEditButton').Current.IsEnabled } 'two loaded correction rows')
    $details = (Find-Id 'EditEntryDetailsText').Current.Name
    Assert ($details -match "\b$correctionEntry\b" -and $details.Contains('Correction Fixture')) 'Wrong laboratory entry details loaded.'
}
function Correction-Confirmation($choice) {
    Assert ($choice -in @('Cancel','Save corrections')) 'Unknown result confirmation choice.'
    Invoke-Id 'SaveResultsButton'
    [void](Wait-For { Find-Name 'Save Corrected Results?' } 'result correction confirmation')
    # The dialog labels its primary action "Save Results"; accept the agreed "Save corrections" wording
    # too, never an unrelated confirmation.
    if ($choice -eq 'Save corrections' -and !(Find-Name 'Save corrections')) { $choice = 'Save Results' }
    Invoke-Name $choice
    [void](Wait-For { !(Find-Name 'Save Corrected Results?') -and (Find-Id 'AdminSignOutButton').Current.IsEnabled } 'result confirmation completed')
}
function Entry-State([int]$entryId, [switch]$MetadataOnly) {
    $requestMutable = $rowMutable = $signatoryMutable = $audit = ''
    if (!$MetadataOnly) {
        $requestMutable = ", 'DateTimeReleased',DateTimeReleased"
        $rowMutable = ", 'Result',Result,'Description',Description,'AfbField',AfbField"
        $signatoryMutable = ", 'Signature',CASE WHEN Signature IS NULL THEN NULL ELSE hex(Signature) END,'UpdatedByUserId',UpdatedByUserId,'UpdatedAt',UpdatedAt"
        $audit = @'
, 'Audit',json((SELECT json_group_array(json_object('Id',Id,'ActorUserId',ActorUserId,'ActorUsername',ActorUsername,
    'Action',Action,'TargetUserId',TargetUserId,'EntryId',EntryId,'Details',Details,'CreatedAt',CreatedAt))
    FROM (SELECT * FROM ActivityLog WHERE EntryId=@entry ORDER BY Id)))
'@
    }
    Invoke-OwnedSql @"
SELECT json_object(
 'Request',json((SELECT json_object('EntryId',EntryId,'PatientId',PatientId,'PatientName',PatientName,
    'FirstName',FirstName,'MiddleName',MiddleName,'LastName',LastName,'Suffix',Suffix,'PatientAddress',PatientAddress,
    'DateOfBirth',DateOfBirth,'Sex',Sex,'CivilStatus',CivilStatus,'PhysicianId',PhysicianId,
    'DateTimeReceived',DateTimeReceived,'Specimen',Specimen,'CreatedByUserId',CreatedByUserId,'CreatedAt',CreatedAt,
    'LaboratoryCode',LaboratoryCode,'SerialNumber',SerialNumber,'SubmissionId',SubmissionId,'PayloadHash',PayloadHash
    $requestMutable) FROM laboratoryrequest WHERE EntryId=@entry)),
 'Results',json((SELECT json_group_array(json_object('EntryId',EntryId,'RowNumber',RowNumber,'Section',Section,
    'Test',Test,'Unit',Unit,'ReferenceRange',ReferenceRange,'LowerLimit',LowerLimit,'UpperLimit',UpperLimit $rowMutable))
    FROM (SELECT * FROM LaboratoryRequestResult WHERE EntryId=@entry ORDER BY RowNumber))),
 'Signatories',json((SELECT json_group_array(json_object('EntryId',EntryId,'Role',Role,'Name',Name,'UserId',UserId $signatoryMutable))
    FROM (SELECT * FROM LaboratoryRequestSignatory WHERE EntryId=@entry ORDER BY Role))),
 'Serials',json((SELECT json_group_array(json_object('LaboratoryCode',LaboratoryCode,'CreatedByUserId',CreatedByUserId,'LastSerial',LastSerial))
    FROM (SELECT * FROM LaboratoryRequestSerial WHERE CreatedByUserId=(SELECT CreatedByUserId FROM laboratoryrequest WHERE EntryId=@entry) ORDER BY LaboratoryCode)))
 $audit);
"@ @{entry=$entryId}
}
function Assert-SavedValues($expected) {
    $state = ConvertFrom-Json (Entry-State $correctionEntry)
    Assert ($state.Results.Count -eq $expected.Count) 'Saved result row count changed.'
    for ($i = 0; $i -lt $expected.Count; $i++) {
        foreach ($field in @('Result','Description','AfbField')) {
            Assert ($state.Results[$i].$field -ceq $expected[$i].$field) "Exact saved row $($i + 1) $field mismatch."
        }
    }
}
function Enter-LicensePage {
    # The license tab belongs to super.admin alone, so the scenario signs out of whatever session is open first.
    Invoke-Id 'AdminSignOutButton'
    Login 'super.admin' $superAdminPassword
    [void](Wait-For { $t = Find-Id 'WorkstationLicenseTab'; $t -and !$t.Current.IsOffscreen } 'workstation license tab')
    Tab 'WorkstationLicenseTab'; Ready
    # Both vendor tabs stand on the same account gate, so opening one proves the other stayed offered too.
    Assert ([bool](Find-Id 'SuperAdminTab')) 'The wording tab is hidden from the account that sees the license tab.'
}
function Enter-VendorSettings {
    # The whole workstation leaves through the raw exports and the setup copy, so those rows only stand up in a
    # super.admin session; every other account, the other seeded superuser included, is handed a collapsed section.
    Enter-LicensePage
    Tab 'SettingsTab'
    foreach ($id in @('ExportLaboratoryButton', 'ExportUsersButton', 'CopySetupButton')) {
        Assert ([bool](Find-Id $id)) "Vendor export control $id is hidden from super.admin."
    }
}
function Invoke-LicensingScenario {
    # Workstation licensing end to end on its own vendor tab: the About panel, the Device ID + Product ID + validity
    # generator, the machine-bound activation and renewal through the license window, and the super.admin-only override.
    $deviceId = (Find-Id 'AboutDeviceIdText').Current.Name
    Assert ($deviceId -cmatch '^([0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}|MRHU-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4})$') "About shows no machine Device ID: $deviceId"
    # Both identifiers must be readable on the workstation itself, otherwise an administrator cannot reproduce the key.
    $registryProduct = $null
    try { $registryProduct = ((Get-ItemPropertyValue 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name ProductId) -as [string]).Trim().ToUpper() } catch { }
    $productId = if ($registryProduct) { $registryProduct } else { 'MRHU-MEDLIS-1' }
    $aboutProduct = (Find-Id 'AboutProductIdText').Current.Name
    Assert ($aboutProduct -ceq $productId) "About shows no Windows Product ID: $aboutProduct"
    Assert ((Find-Id 'AboutLicenseStatusText').Current.Name -ceq 'Trial Period') 'An unactivated workstation must read Trial Period.'
    Invoke-Id 'UseThisWorkstationButton'; Ready
    Assert ((Get-Text 'LicenseDeviceIdInput') -ceq $deviceId -and (Get-Text 'LicenseProductIdInput') -ceq $productId) 'Use this PC must fill both identifiers.'
    Assert ((Get-Text 'LicenseDaysInput') -ceq '370') 'A license does not default to the 370-day term.'
    Assert ((Get-Text 'LicenseHashTextPreview') -ceq "$deviceId|$productId|370") 'The text to hash is not the three values joined.'
    Invoke-Id 'GenerateLicenseKeyButton'; Ready
    $licenseKey = Get-Text 'GeneratedLicenseKeyText'
    Assert ($licenseKey -cmatch '^\$2[aby]\$14\$[./A-Za-z0-9]{53}$') "Generated key is not a cost-14 BCrypt hash: $licenseKey"
    Assert ((Find-Id 'CopyLicenseKeyButton').Current.IsEnabled) 'A generated key must be copyable.'
    Capture 'license-about.png'
    Invoke-Id 'OpenActivationButton'
    Use-Window 'ActivateLicenseButton'
    Assert ((Find-Id 'DeviceIdText').Current.Name -ceq $deviceId) 'The activation window reports another Device ID.'
    Assert ((Find-Id 'LicenseBadgeText').Current.Name -ceq 'Not Activated') 'The activation window does not start unactivated.'
    Assert (!(Find-Id 'LicenseHashTextText')) 'The operator window must not show the text to hash.'
    Assert (!(Find-Id 'CopyHashTextButton')) 'The operator window must not offer to copy the text to hash.'
    Assert (!(Find-Id 'CopyDeviceIdButton')) 'The operator window must not offer to copy the Device ID.'
    Assert ((Get-Text 'LicenseDaysInput') -ceq '370') 'The activation window does not default to the 370-day term.'
    # Nothing readable in this window may teach the operator how a key is built; the recipe stays on the vendor tab.
    $revealed = @(Controls ([Windows.Automation.ControlType]::Text) | Where-Object { $_.Current.Name -match 'BCrypt|cost 14|\$2[aby]\$|Rounds' } | ForEach-Object { $_.Current.Name })
    Assert ($revealed.Count -eq 0) "The operator window reveals the key recipe: $($revealed -join ' / ')"
    Capture 'license-window.png'
    Set-Text 'LicenseKeyInput' 'ZZZZ-ZZZZ-ZZZZ-ZZZZ'
    Invoke-Id 'ActivateLicenseButton'
    [void](Wait-For { (Find-Id 'LicenseStatusText').Current.Name.StartsWith('This is not the license key issued') } 'malformed key refused')
    if ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey='WorkstationLicense';") -ne 0) { throw 'A malformed key stored a license.' }
    $foreign = [BCrypt.Net.BCrypt]::HashPassword("0F0F0F0F-1111-2222-3333-444444444444|$productId|370", 14)
    Set-Text 'LicenseKeyInput' $foreign
    Invoke-Id 'ActivateLicenseButton'
    [void](Wait-For { (Find-Id 'LicenseStatusText').Current.Name.StartsWith('This license key was not issued') } 'foreign key refused')
    $refusal = (Find-Id 'LicenseStatusText').Current.Name
    if ($refusal.Contains("$deviceId|$productId|") -or $refusal -match 'BCrypt|cost 14') { throw "A refusal revealed the key recipe: $refusal" }
    if ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey='WorkstationLicense';") -ne 0) { throw 'A key issued for another machine stored a license.' }
    Set-Text 'LicenseKeyInput' $licenseKey
    Invoke-Id 'ActivateLicenseButton'
    [void](Wait-For { (Find-Id 'LicenseStatusValueText').Current.Name -ceq 'Active' } 'workstation activated')
    Assert ((Find-Id 'LicenseBadgeText').Current.Name -ceq 'Activated') 'Activation left the badge unchanged.'
    $remaining = (Find-Id 'RemainingDaysText').Current.Name
    Assert ($remaining -cmatch '^(370|369) days$') "A 370-day license reports $remaining."
    Capture 'license-activated.png'
    $sealed = [string](Invoke-OwnedSql "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey='WorkstationLicense';")
    Assert ($sealed.Contains($licenseKey) -and $sealed.Contains('"Days":370')) 'Activation must store the cost-14 key together with its term.'
    if ($sealed.Contains("$deviceId|$productId|")) { throw 'Activation stored the hashed text beside the key.' }
    if ((Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog WHERE Action='Workstation license activated' AND ActorUserId IS NULL;") -ne 1) { throw 'Activation is not audited before sign-in.' }
    # A renewal on the same machine needs its own key because the term is part of what gets hashed.
    Use-Window 'AdminSignOutButton'
    Set-Text 'LicenseDaysInput' '45'; Ready
    Assert ((Get-Text 'LicenseHashTextPreview') -ceq "$deviceId|$productId|45") 'Changing the validity leaves the text to hash untouched.'
    Invoke-Id 'GenerateLicenseKeyButton'; Ready
    $renewal = Get-Text 'GeneratedLicenseKeyText'
    Assert ($renewal -ne $licenseKey -and $renewal -cmatch '^\$2[aby]\$14\$') 'A renewal must be issued as a fresh cost-14 key.'
    Use-Window 'ActivateLicenseButton'
    Set-Text 'LicenseKeyInput' $renewal
    Invoke-Id 'ActivateLicenseButton'
    [void](Wait-For { (Find-Id 'LicenseStatusText').Current.Name.StartsWith('This license key was not issued') } 'a 45-day key refused at 370 days')
    $kept = [string](Invoke-OwnedSql "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey='WorkstationLicense';")
    if (-not ($kept.Contains($licenseKey) -and $kept.Contains('"Days":370'))) { throw 'A refused key replaced the stored license.' }
    Set-Text 'LicenseDaysInput' '0'
    Invoke-Id 'ActivateLicenseButton'
    [void](Wait-For { (Find-Id 'LicenseStatusText').Current.Name.StartsWith('Enter the validity your administrator issued') } 'a zero validity refused')
    Set-Text 'LicenseDaysInput' '45'
    Invoke-Id 'ActivateLicenseButton'
    [void](Wait-For { (Find-Id 'RemainingDaysText').Current.Name -ceq '45 days' } 'workstation renewed for 45 days')
    $renewed = [string](Invoke-OwnedSql "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey='WorkstationLicense';")
    if (-not ($renewed.Contains($renewal) -and $renewed.Contains('"Days":45'))) { throw 'The renewal did not store its own term.' }
    $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    Use-Window 'AdminSignOutButton'; Ready
    Tab 'UsersTab'; Tab 'WorkstationLicenseTab'
    Assert ((Find-Id 'AboutLicenseStatusText').Current.Name -ceq 'Active') 'The license tab did not reload the activated license.'
    Invoke-Id 'RemoveLicenseButton'
    [void](Wait-For { Find-Id 'DeletionConfirmInput' } 'license removal confirmation')
    if ((Find-Name 'Remove License').Current.IsEnabled) { throw 'Removal is enabled before typed confirmation.' }
    Set-Text 'DeletionConfirmInput' 'MRHU-0000-0000-0000'
    if ((Find-Name 'Remove License').Current.IsEnabled) { throw 'Removal accepts another Device ID.' }
    Invoke-Name 'Cancel'; Ready
    if ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey='WorkstationLicense';") -ne 1) { throw 'Cancelling removal deleted the license.' }
    Invoke-Id 'RemoveLicenseButton'
    [void](Wait-For { Find-Id 'DeletionConfirmInput' } 'license removal retry')
    Set-Text 'DeletionConfirmInput' $deviceId
    Invoke-Name 'Remove License'; Ready
    if ((Invoke-OwnedSql "SELECT COUNT(*) FROM ApplicationSettings WHERE SettingKey='WorkstationLicense';") -ne 0) { throw 'The super.admin override left the license sealed.' }
    if ((Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog WHERE Action='Workstation license removed' AND ActorUserId=@id;" @{id=$superAdminId}) -ne 1) { throw 'The super.admin override is not audited.' }
    Tab 'UsersTab'; Tab 'WorkstationLicenseTab'
    Assert ((Find-Id 'AboutLicenseStatusText').Current.Name -ceq 'Trial Period') 'The override did not return this workstation to the trial clock.'
    # The demonstration clock belongs to this workstation: seven months from the first launch recorded beside the database.
    $marker = Join-Path $dataDirectory 'license-trial.txt'
    Assert (Test-Path -LiteralPath $marker) 'The first launch date is not recorded on this workstation.'
    $stamped = ([string](Get-Content -LiteralPath $marker -Raw)).Trim()
    $trialEnds = ([datetime]::ParseExact($stamped, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)).Date.AddDays(213)
    $trialEndsText = 'Trial ends ' + $trialEnds.ToString('yyyy-MM-dd')
    Assert ((Find-Id 'AboutLicenseTermText').Current.Name -ceq $trialEndsText) 'The license tab does not show the seven-month trial ending.'
    $trialDays = ($trialEnds - [datetime]::Today).Days
    $shownTrial = (Find-Id 'AboutRemainingDaysText').Current.Name
    Assert ($shownTrial -ceq "$trialDays days") "The trial clock shows $shownTrial, not $trialDays days."
    Write-Output "PASS licensing: Device ID, generated key, machine-bound activation and super.admin override; demo clock runs $trialDays more days."
}

try {
    Assert (!(Test-Path -LiteralPath $dataDirectory)) 'Disposable database directory unexpectedly already exists.'
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    Set-SmokePdfDirectory $pdfDirectory
    $password = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    $hash = [BCrypt.Net.BCrypt]::HashPassword($password, 12)
    $users = @{}
    foreach ($name in @('settingsadmin', 'settingsroleonly', 'settingscreator', 'settingsverifier')) {
        $role = switch ($name) {
            'settingsadmin' { 'Laboratory Administrator' }
            'settingsroleonly' { 'Superuser' }
            default { 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' }
        }
        $users[$name] = [int](Invoke-OwnedSql @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus,PrcLicenseNumber)
SELECT @name,@first,'Historical',@email,@hash,RoleId,'Active',@license FROM Roles WHERE RoleName=@role RETURNING Id;
'@ @{name=$name;first=$name;email=($name+'@example.invalid');hash=$hash;role=$role;license=$(if ($name -eq 'settingscreator') {'1111111'} else {'2222222'})})
        Assert ($users[$name] -gt 0) "Fixture account was not created: $name"
    }
    # Update ONLY the already-seeded identity in the newly created, guarded database.
    # Never read a real database password/hash or use a known production login password.
    $superuserPassword = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    Assert ((Invoke-OwnedSql @'
UPDATE Users SET PasswordHash=@hash
WHERE Username COLLATE BINARY='mrhu.superuser' AND RoleId=(SELECT RoleId FROM Roles WHERE RoleName='Superuser');
SELECT changes();
'@ @{hash=[BCrypt.Net.BCrypt]::HashPassword($superuserPassword,12)}) -eq 1) 'Expected exactly one seeded superuser in the disposable database.'
    $superuserId = [int](Invoke-OwnedSql "SELECT Id FROM Users WHERE Username COLLATE BINARY='mrhu.superuser';")
    Assert ($superuserId -gt 0 -and $superuserId -ne $users.settingsroleonly) 'Seeded and role-only identities must be distinct.'
    $entry = [int](Invoke-OwnedSql @'
INSERT INTO laboratoryrequest(PatientId,PatientName,FirstName,LastName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
VALUES('SETTINGS-ENTRY','Fixture Patient','Fixture','Patient','Test address','1990-01-02','Female','Single','TEST-PHY','2026-10-01 09:00:00','2026-10-01 12:00:00','Serum',@creator,'LABCLCH',1,@submission,@hash) RETURNING EntryId;
'@ @{creator=$users.settingscreator;submission=[Guid]::NewGuid().ToString();hash=('A'*64)})
    [void](Invoke-OwnedSql @'
INSERT INTO LaboratoryRequestResult(EntryId,RowNumber,Section,Test,Result,Unit,ReferenceRange,LowerLimit,UpperLimit,Description,AfbField)
VALUES(@entry,1,'Chemistry','Glucose','5.2','mmol/L','3-6','3','6','','');
INSERT INTO LaboratoryRequestSignatory(EntryId,Role,Name,UpdatedByUserId,UserId) VALUES
(@entry,'Examiner','Original signed examiner',@creator,@creator),
(@entry,'Verifier','settingsverifier Historical',@creator,@verifier);
INSERT INTO ActivityLog(ActorUserId,ActorUsername,Action,EntryId,Details) VALUES
(@creator,'settingscreator','LaboratoryRequestCreated',@entry,'Retained creator activity'),
(@verifier,'settingsverifier','LaboratorySignatoriesUpdated',@entry,'Retained verifier activity');
SELECT 1;
'@ @{entry=$entry;creator=$users.settingscreator;verifier=$users.settingsverifier})
    $image = [Drawing.Bitmap]::new(40,20)
    $imageStream = [IO.MemoryStream]::new()
    try { $image.Save($imageStream, [Drawing.Imaging.ImageFormat]::Png); $signatureHex = [BitConverter]::ToString($imageStream.ToArray()).Replace('-','') }
    finally { $image.Dispose(); $imageStream.Dispose() }
    [void](Invoke-OwnedSql "UPDATE LaboratoryRequestSignatory SET Signature=X'$signatureHex' WHERE EntryId=@entry AND Role='Examiner'; SELECT 1;" @{entry=$entry})
    $unsignedEntry = [int](Invoke-OwnedSql @'
INSERT INTO laboratoryrequest(PatientId,PatientName,FirstName,LastName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
VALUES('SETTINGS-UNSIGNED','Unsigned Fixture','Unsigned','Fixture','Test address','1990-01-02','Female','Single','TEST-PHY','2026-10-01 09:00:00','2026-10-01 12:00:00','Serum',@creator,'LABCLCH',2,@submission,@hash) RETURNING EntryId;
'@ @{creator=$users.settingscreator;submission=[Guid]::NewGuid().ToString();hash=('B'*64)})
    # A separate released/signed request keeps both historical PDF regression fixtures unchanged.
    $correctionEntry = [int](Invoke-OwnedSql @'
INSERT INTO laboratoryrequest(PatientId,PatientName,FirstName,LastName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
VALUES('SETTINGS-CORRECTION','Correction Fixture','Correction','Fixture','Correction address','1988-03-04','Male','Married','CORRECTION-MD','2026-10-02 08:00:00','2026-10-02 11:00:00','Sputum',@creator,'LABASSS',3,@submission,@hash) RETURNING EntryId;
'@ @{creator=$users.settingscreator;submission=[Guid]::NewGuid().ToString();hash=('C'*64)})
    Assert ($correctionEntry -gt 0 -and $correctionEntry -notin @($entry,$unsignedEntry)) 'Correction fixture must be a separate entry.'
    [void](Invoke-OwnedSql @'
INSERT INTO LaboratoryRequestResult(EntryId,RowNumber,Section,Test,Result,Unit,ReferenceRange,LowerLimit,UpperLimit,Description,AfbField) VALUES
(@entry,1,'AFB examination','Specimen 1','1+','/100 fields','No AFB seen','0','0','Original first specimen','10 AFB / 100 fields'),
(@entry,2,'AFB examination','Specimen 2','Negative','/100 fields','No AFB seen','0','0','Original second specimen','0 AFB / 100 fields');
INSERT INTO LaboratoryRequestSignatory(EntryId,Role,Name,UpdatedByUserId,UserId) VALUES
(@entry,'Examiner','Correction examiner',@creator,@creator),
(@entry,'Verifier','Correction verifier',@creator,@verifier),
(@entry,'Pathologist','Correction pathologist',@creator,NULL);
INSERT INTO LaboratoryRequestSerial(LaboratoryCode,CreatedByUserId,LastSerial) VALUES('LABASSS',@creator,3);
SELECT 1;
'@ @{entry=$correctionEntry;creator=$users.settingscreator;verifier=$users.settingsverifier})
    [void](Invoke-OwnedSql "UPDATE LaboratoryRequestSignatory SET Signature=X'$signatureHex' WHERE EntryId=@entry; SELECT 1;" @{entry=$correctionEntry})
    $originalValues = @(
        [pscustomobject]@{Result='1+';Description='Original first specimen';AfbField='10 AFB / 100 fields'},
        [pscustomobject]@{Result='Negative';Description='Original second specimen';AfbField='0 AFB / 100 fields'}
    )
    $correctedValues = @(
        [pscustomobject]@{Result='2+';Description='Corrected first specimen';AfbField='20 AFB / 100 fields'},
        $originalValues[1]
    )
    $historySql = @'
SELECT json_group_array(json_object('Id',Id,'ActorUserId',ActorUserId,'ActorUsername',ActorUsername,'Action',Action,'TargetUserId',TargetUserId,'EntryId',EntryId,'Details',Details,'CreatedAt',CreatedAt))
FROM (SELECT * FROM ActivityLog WHERE ActorUserId IN (@creator,@verifier) ORDER BY Id);
'@
    $historyParameters = @{creator=$users.settingscreator;verifier=$users.settingsverifier}
    $process = Start-Process -FilePath $AppPath -PassThru
    # The app creates the vendor-only super.admin account on start; this run gives that row a disposable password.
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'login ready')
    $superAdminPassword = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    Assert ((Invoke-OwnedSql @'
UPDATE Users SET PasswordHash=@hash
WHERE Username COLLATE BINARY='super.admin' AND RoleId=(SELECT RoleId FROM Roles WHERE RoleName='Superuser') AND AccountStatus='Active';
SELECT changes();
'@ @{hash=[BCrypt.Net.BCrypt]::HashPassword($superAdminPassword,12)}) -eq 1) 'The app must create the active super.admin account on start.'
    $superAdminId = [int](Invoke-OwnedSql "SELECT Id FROM Users WHERE Username COLLATE BINARY='super.admin';")
    Assert ($superAdminId -gt 0 -and $superAdminId -ne $superuserId) 'The vendor account and the seeded superuser must be distinct.'
    Check-SharedSettings 'settingsadmin' $password
    Check-SharedSettings 'settingsroleonly' $password
    Check-StaffAccount 'settingscreator' $password
    Check-StaffAccount 'settingsverifier' $password
    Login 'mrhu.superuser' $superuserPassword
    $password = $superuserPassword = $hash = $null
    Assert ((Find-Id 'SettingsTab') -and !(Find-Id 'SettingsTab').Current.IsOffscreen) 'Seeded mrhu.superuser cannot see Settings.'
    Assert (!(Find-Id 'SuperAdminTab') -and !(Find-Id 'WorkstationLicenseTab')) 'Seeded mrhu.superuser must not see a vendor tab.'
    Tab 'SettingsTab'
    # The seeded superuser keeps the deletion section but not the workstation's raw data, which is the vendor's alone.
    foreach ($id in @('ExportLaboratoryButton', 'ExportUsersButton', 'CopySetupButton')) {
        Assert (!(Find-Id $id)) "Vendor export control $id reached the Settings page for the seeded superuser."
    }
    Capture 'settings-overview.png'
    if ($OnlyLicensing) {
        # Licensing needs only the super.admin session and its own page, so it can be exercised without the
        # unrelated correction, report-preview and deletion phases that follow it in the full run.
        Enter-LicensePage
        Invoke-LicensingScenario
        Invoke-Id 'AdminSignOutButton'
        Use-Window 'LoginButton'
        Write-Output "ARTIFACTS=$runDirectory"
        return
    }
    if ($OnlyFolders) {
        # The PDF folder picker serves every account that opens Settings, so it stays in this session. The setup copy
        # belongs to super.admin alone and opens its own session below. Both skip the unrelated correction,
        # report-preview and deletion phases that follow them in the full run.
        Invoke-Id 'BrowsePdfFolderButton'
        Cancel-FolderDialog
        Ready
        if (!(Find-Id 'SettingsResultText').Current.Name.StartsWith('Folder Selection Cancelled; the PDF Folder location is unchanged.')) { throw 'PDF folder cancellation is not reported.' }
        Invoke-Id 'BrowsePdfFolderButton'
        Pick-Path $pdfDirectory -Folder
        Ready
        if ((Get-Text 'PdfFolderText') -ne $pdfDirectory) { throw 'PDF folder was not saved.' }
        Tab 'UsersTab'; Tab 'SettingsTab'
        Scroll-To 'DeleteEntryButton'
        Write-Output 'PASS the settings page reveals its deletion section.'
        Scroll-To 'ResetPdfFolderButton'
        Write-Output 'PASS folder picker drives the cancellation and the PDF folder save.'
        Enter-VendorSettings
        Invoke-Id 'CopySetupButton'
        Pick-Path $runDirectory -Folder
        Ready
        if (!(Get-ChildItem $runDirectory -Filter 'SetupDatabase.ps1' -Recurse)) { throw 'Setup script was not copied.' }
        Invoke-Id 'AdminSignOutButton'
        Use-Window 'LoginButton'
        Write-Output 'PASS the vendor account alone reaches the setup copy.'
        Write-Output "ARTIFACTS=$runDirectory"
        return
    }
    if ((Find-Id 'DeleteUserButton').Current.IsEnabled -or (Find-Id 'DeleteEntryButton').Current.IsEnabled) { throw 'Deletion is enabled without selection.' }
    Assert (!(Find-Id 'LoadEditEntryButton').Current.IsEnabled -and !(Find-Id 'SaveResultsButton').Current.IsEnabled) 'Result load/save is enabled without selection.'

    $originalState = Entry-State $correctionEntry
    $metadata = Entry-State $correctionEntry -MetadataOnly
    $signedReportState = Entry-State $entry
    $unsignedReportState = Entry-State $unsignedEntry
    $initial = ConvertFrom-Json $originalState
    Assert ($initial.Request.DateTimeReleased -ceq '2026-10-02 11:00:00' -and
        $initial.Signatories.Count -eq 3 -and @($initial.Signatories | Where-Object { $_.Signature -ceq $signatureHex }).Count -eq 3 -and
        $initial.Audit.Count -eq 0) 'Correction fixture must begin released, signed, and without correction activity.'
    Set-Text 'EditEntrySearchInput' 'SETTINGS-UNSIGNED'
    Invoke-Id 'FindEditEntryButton'; Ready
    Select-Combo 'EditEntryInput' 'SETTINGS-UNSIGNED'
    Assert ((Find-Id 'LoadEditEntryButton').Current.IsEnabled -and !(Find-Id 'SaveResultsButton').Current.IsEnabled -and
        @(Result-Rows).Count -eq 0) 'Selecting an entry must require explicit Load before editing.'
    Load-Correction
    Assert-EditorValues $originalValues
    Assert ($null -ne (Find-Id 'ResultEditStatusText')) 'Result editor status control is missing.'
    Focus-Control (Find-Id 'EditResultInput'); Capture 'settings-results-loaded.png'

    Set-ResultRow 0 $correctedValues[0]
    Invoke-Id 'CancelResultEditButton'; Ready
    Assert ((Entry-State $correctionEntry) -ceq $originalState) 'Cancel edit changed saved results, release, signatures, numbering, or audit.'
    if (@(Result-Rows).Count -gt 0) { Assert-EditorValues $originalValues }
    Load-Correction
    Assert-EditorValues $originalValues
    Set-ResultRow 0 $correctedValues[0]
    Correction-Confirmation 'Cancel'; Ready
    Assert ((Entry-State $correctionEntry) -ceq $originalState) 'Cancelling save confirmation changed the database or audit.'
    Load-Correction
    Assert-EditorValues $originalValues
    Set-ResultRow 0 $correctedValues[0]
    Correction-Confirmation 'Save corrections'; Ready
    Assert-SavedValues $correctedValues
    Assert ((Entry-State $correctionEntry -MetadataOnly) -ceq $metadata) 'Correction changed request identity, TEST/unit/ranges, row numbers, serials, or signatory names/UserId.'
    $saved = ConvertFrom-Json (Entry-State $correctionEntry)
    Assert ($null -eq $saved.Request.DateTimeReleased -and $saved.Signatories.Count -eq 3 -and
        @($saved.Signatories | Where-Object { $null -ne $_.Signature }).Count -eq 0) 'Changed results must clear release and all signature images, retaining attribution for review/rerelease.'
    # Three changed fields produce three exact before/after pairs and one summary.
    Assert ($saved.Audit.Count -eq 7) 'Correction must audit every changed field plus one result-update summary.'
    foreach ($event in $saved.Audit) {
        Assert ($event.ActorUserId -eq $superuserId -and $event.ActorUsername -ceq 'mrhu.superuser' -and
            $event.EntryId -eq $correctionEntry -and $null -eq $event.TargetUserId) 'Correction audit attribution or entry is incorrect.'
    }
    $auditIndex = 0
    foreach ($field in @('Result','Description','AfbField')) {
        foreach ($change in @(
            @{Action='LaboratoryResultBefore';Values=$originalValues[0]},
            @{Action='LaboratoryResultAfter';Values=$correctedValues[0]}
        )) {
            $event = $saved.Audit[$auditIndex++]
            Assert ($event.Action -ceq $change.Action) 'Missing or out-of-order result audit before/after event.'
            $detail = ConvertFrom-Json $event.Details
            Assert ($detail.RowNumber -eq 1 -and $detail.Test -ceq 'Specimen 1' -and
                $detail.Field -ceq $field -and $detail.Value -ceq $change.Values.$field) "Exact $field audit value or row identity mismatch."
        }
    }
    Assert ($saved.Audit[6].Action -ceq 'LaboratoryResultsUpdated' -and
        $saved.Audit[6].Details.StartsWith('3 result fields corrected.') -and
        $saved.Audit[6].Details.Contains('Release and signature images cleared')) 'Missing correction summary and review/release invalidation audit.'
    $savedState = Entry-State $correctionEntry
    Tab 'UsersTab'; Tab 'SettingsTab'
    Load-Correction
    Assert-EditorValues $correctedValues
    Assert ((Entry-State $correctionEntry) -ceq $savedState) 'Reload changed the saved correction or audit.'
    Focus-Control (Find-Id 'EditResultInput'); Capture 'settings-results-reloaded.png'
    Write-Output 'PASS result search/select/explicit load, exact fields, both cancellations, saved correction/audit, cleared release/signatures, and reload.'

    # Keep the loaded UI snapshot stale while an independent connection changes another row.
    Set-ResultRow 0 ([pscustomobject]@{Result='3+';Description='Stale draft must not save';AfbField='30 AFB / 100 fields'})
    Assert ((Invoke-OwnedSql @'
UPDATE LaboratoryRequestResult SET Result='Concurrent finding'
WHERE EntryId=@entry AND RowNumber=2 AND Result='Negative';
SELECT changes();
'@ @{entry=$correctionEntry}) -eq 1) 'Concurrent fixture edit did not affect exactly one row.'
    $concurrentState = Entry-State $correctionEntry
    Correction-Confirmation 'Save corrections'
    [void](Wait-For {
        $adminStatus = Find-Id 'AdminStatusText'
        $editStatus = Find-Id 'ResultEditStatusText'
        $message = $adminStatus.Current.Name + ' ' + $editStatus.Current.Name
        (Find-Id 'AdminSignOutButton').Current.IsEnabled -and $message -match '(?i)(changed|stale|conflict)' -and $message -match '(?i)(reload|load .*again)'
    } 'stale result save rejected with reload guidance')
    Assert ((Entry-State $correctionEntry) -ceq $concurrentState) 'Stale save overwrote concurrent results or changed release, signatures, metadata, or audit.'
    Assert ((Entry-State $correctionEntry -MetadataOnly) -ceq $metadata) 'Stale save changed immutable metadata.'
    Capture 'settings-results-stale-rejected.png'
    Load-Correction
    Assert-EditorValues @($correctedValues[0], [pscustomobject]@{Result='Concurrent finding';Description='Original second specimen';AfbField='0 AFB / 100 fields'})
    Assert ((Entry-State $entry) -ceq $signedReportState -and (Entry-State $unsignedEntry) -ceq $unsignedReportState) 'Correction touched a historical PDF regression fixture.'
    Invoke-Id 'CancelResultEditButton'; Ready
    Tab 'LaboratoryEntriesTab'
    Set-Text 'LabSearchInput' 'SETTINGS-CORRECTION'
    Invoke-Id 'RefreshEntriesButton'; Ready
    $item = Wait-For { Find-Name 'SETTINGS-CORRECTION' } 'corrected laboratory entry'
    $selection = $null
    while ($item -and !$item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection)) { $item = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item) }
    $selection.Select()
    Invoke-Id 'ReprintPdfButton'
    [void](Wait-For { Find-Name 'Not Yet Released?' } 'corrected entry requires release again')
    Invoke-Name 'Yes'
    Use-Window 'SavePdfButton'
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled -and (Find-Id 'ReportStatusText').Current.Name.StartsWith('Review the report') } 'corrected report ready')
    Assert (!(Find-Name 'Remove examiner signature').Current.IsEnabled -and !(Find-Name 'Remove verifier signature').Current.IsEnabled) 'Old signature images reappeared in the corrected report.'
    Focus-Control (Find-Id 'PrintReportButton')
    Capture 'settings-corrected-report.png'
    Assert ((Invoke-OwnedSql 'SELECT COUNT(*) FROM LaboratoryRequestSignatory WHERE EntryId=@entry AND Signature IS NOT NULL;' @{entry=$correctionEntry}) -eq 0) 'Preview restored invalidated signatures.'
    Close-Preview
    Tab 'SettingsTab'
    Write-Output 'PASS corrected native report preview requires release again and has no carried-over signature images.'
    Find-Entry 'SETTINGS-CORRECTION'
    Invoke-Id 'DeleteEntryButton'
    Confirm-Deletion ([string]$correctionEntry)
    Assert ((Invoke-OwnedSql @'
SELECT (SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@entry)
     + (SELECT COUNT(*) FROM LaboratoryRequestResult WHERE EntryId=@entry)
     + (SELECT COUNT(*) FROM LaboratoryRequestSignatory WHERE EntryId=@entry);
'@ @{entry=$correctionEntry}) -eq 0) 'Correction fixture was not completely removed before chart-empty regression.'
    Assert ((Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog WHERE EntryId=@entry AND Action='LaboratoryResultsUpdated';" @{entry=$correctionEntry}) -eq 1) 'Correction cleanup lost its audit.'
    Write-Output 'PASS stale correction rejection, concurrent value reload, unchanged metadata/report fixtures, and correction fixture cleanup.'

    Invoke-Id 'BrowsePdfFolderButton'
    Cancel-FolderDialog
    Ready
    if (!(Find-Id 'SettingsResultText').Current.Name.StartsWith('Folder Selection Cancelled; the PDF Folder location is unchanged.')) { throw 'PDF folder cancellation is not reported.' }
    # This run already files its exports in its own folder, so the picker has to move the setting somewhere else
    # before the save and the reload prove anything. A stored folder the application cannot find is ignored, so
    # the destination is created before it is named.
    $pickedFolder = Join-Path $runDirectory 'PDF destination picked'
    New-Item -ItemType Directory -Force -Path $pickedFolder | Out-Null
    Invoke-Id 'BrowsePdfFolderButton'
    Pick-Path $pickedFolder -Folder
    Ready
    if ((Get-Text 'PdfFolderText') -ne $pickedFolder) { throw 'PDF folder was not saved.' }
    Tab 'UsersTab'; Tab 'SettingsTab'
    if ((Get-Text 'PdfFolderText') -ne $pickedFolder) { throw 'PDF folder did not persist across reload.' }
    Write-Output 'PASS PDF folder picker cancellation, save, and reload persistence.'

    Scroll-To 'DeleteEntryButton'
    Capture 'settings-deletion-controls.png'
    Find-User 'mrhu.superuser'
    if ((Find-Id 'DeleteUserButton').Current.IsEnabled) { throw 'Seeded superuser self deletion is enabled.' }
    Find-User 'settingsroleonly'
    if ((Find-Id 'DeleteUserButton').Current.IsEnabled) { throw 'Superuser-role account deletion is enabled.' }
    Find-User 'settingsadmin'
    if (!(Find-Id 'DeleteUserButton').Current.IsEnabled) { throw 'Ordinary administrator was incorrectly treated as the current/protected account.' }
    Find-User 'settingscreator'
    # Deletion must not touch what these two accounts already did, so measure their activity at this point rather
    # than assuming which of the earlier phases happened to leave rows behind.
    $actorActivity = Invoke-OwnedSql 'SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId IN (@creator,@verifier);' $historyParameters
    Write-Output "ACTOR_ROWS=$actorActivity"
    if ($actorActivity -lt 1) { throw 'The fixtures left no activity attributed to the accounts to delete.' }
    Invoke-Id 'DeleteUserButton'
    [void](Wait-For { Find-Id 'DeletionConfirmInput' } 'user delete confirmation')
    Capture 'settings-delete-confirmation.png'
    Invoke-Name 'Cancel'; Ready
    if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM Users WHERE Id=@id;' @{id=$users.settingscreator}) -ne 1) { throw 'Cancel deleted an account.' }
    Invoke-Id 'DeleteUserButton'
    Confirm-Deletion 'settingscreator'
    Find-User 'settingsverifier'
    Invoke-Id 'DeleteUserButton'
    Confirm-Deletion 'settingsverifier'
    if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM Users WHERE Id IN (@creator,@verifier);' @{creator=$users.settingscreator;verifier=$users.settingsverifier}) -ne 0) { throw 'Accounts remain after deletion.' }
    $retainedActivity = Invoke-OwnedSql 'SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId IN (@creator,@verifier);' $historyParameters
    Write-Output "ACTOR_ROWS_AFTER=$retainedActivity"
    if ($retainedActivity -ne $actorActivity) { throw "Historical user activity was lost ($actorActivity expected, $retainedActivity remained)." }
    if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM LaboratoryRequestSignatory WHERE EntryId=@entry;' @{entry=$entry}) -ne 2) { throw 'Saved report attribution was lost.' }
    Write-Output 'PASS protected accounts, cancellation, typed user deletion, and retained activity/signatories.'

    Tab 'LaboratoryEntriesTab'
    Set-Text 'LabSearchInput' 'SETTINGS-ENTRY'
    Invoke-Id 'RefreshEntriesButton'; Ready
    $item = Wait-For { Find-Name 'SETTINGS-ENTRY' } 'retained laboratory entry'
    $selection = $null
    while ($item -and !$item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection)) { $item = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item) }
    $selection.Select()
    Invoke-Id 'ReprintPdfButton'
    Use-Window 'SavePdfButton'
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled -and (Find-Id 'ReportStatusText').Current.Name.StartsWith('Review the report') } 'retained report ready')
    $examinerName = (Find-Id 'ExaminerNameInput').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()[0].Current.Name
    if ($examinerName -ne 'Original signed examiner') { throw 'Historical examiner name was replaced.' }
    if ((Find-Name 'Attach examiner signature').Current.IsEnabled -or (Find-Name 'Remove examiner signature').Current.IsEnabled) { throw 'Deleted examiner signature is editable.' }
    Capture 'settings-historical-report.png'
    Invoke-Id 'SavePdfButton'
    $reportPath = Join-Path $pdfDirectory 'historical-report.pdf'
    Pick-Path $reportPath
    [void](Wait-For { (Test-Path $reportPath) -and (Get-Item $reportPath).Length -gt 1000 } 'saved retained report')
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled } 'report save complete')
    Close-Preview
    Write-Output 'PASS report preview and PDF save after creator/verifier deletion.'

    Set-Text 'LabSearchInput' 'SETTINGS-UNSIGNED'
    Invoke-Id 'RefreshEntriesButton'; Ready
    $item = Wait-For { Find-Name 'SETTINGS-UNSIGNED' } 'unsigned historical laboratory entry'
    $selection = $null
    while ($item -and !$item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection)) { $item = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item) }
    $selection.Select()
    Invoke-Id 'ReprintPdfButton'
    Use-Window 'SavePdfButton'
    Invoke-Name 'No'
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled -and (Find-Id 'ReportStatusText').Current.Name.StartsWith('Review the report') } 'unsigned historical report ready')
    if ((Find-Name 'Attach examiner signature').Current.IsEnabled) { throw 'Unsigned deleted creator can attach a new signature.' }
    Invoke-Id 'SavePdfButton'
    $unsignedPath = Join-Path $pdfDirectory 'unsigned-historical-report.pdf'
    Pick-Path $unsignedPath
    [void](Wait-For { (Test-Path $unsignedPath) -and (Get-Item $unsignedPath).Length -gt 1000 } 'unsigned historical PDF saved')
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name.StartsWith('PDF saved:') } 'unsigned PDF audit complete')
    if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM LaboratoryRequestSignatory WHERE EntryId=@entry AND Role=''Examiner'';' @{entry=$unsignedEntry}) -ne 0) { throw 'Deleted examiner was newly assigned to an unsigned entry.' }
    Close-Preview
    Write-Output 'PASS unsigned historical PDF without copying or creating a deleted-account signature.'

    Tab 'SettingsTab'
    Find-Entry 'SETTINGS-ENTRY'
    Invoke-Id 'DeleteEntryButton'
    [void](Wait-For { Find-Id 'DeletionConfirmInput' } 'entry delete confirmation')
    Invoke-Name 'Cancel'; Ready
    if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@id;' @{id=$entry}) -ne 1) { throw 'Cancel deleted a laboratory entry.' }
    # The earlier phases legitimately add rows for these accounts, so retention is judged against the state reached here
    # rather than against the seeded fixtures.
    $historicalActivity = Invoke-OwnedSql $historySql $historyParameters
    if ([string]::IsNullOrWhiteSpace($historicalActivity) -or $historicalActivity -eq '[]') { throw 'No historical activity remained to protect before the entry deletion.' }
    Invoke-Id 'DeleteEntryButton'
    Confirm-Deletion ([string]$entry)
    if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@id;' @{id=$entry}) -ne 0) { throw 'Entry remains after deletion.' }
    if ((Invoke-OwnedSql $historySql $historyParameters) -cne $historicalActivity) { throw 'Entry deletion changed historical activity.' }
    if (!(Test-Path $reportPath)) { throw 'Entry deletion removed an exported PDF.' }
    Write-Output 'PASS typed entry deletion retains activity and exported PDFs.'
    if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@id;' @{id=$unsignedEntry}) -ne 1) { throw 'Deleting one entry removed a different entry.' }
    Find-Entry 'SETTINGS-UNSIGNED'
    Invoke-Id 'DeleteEntryButton'
    Confirm-Deletion ([string]$unsignedEntry)
    Assert ((Invoke-OwnedSql 'SELECT COUNT(*) FROM laboratoryrequest;') -eq 0) 'A fixture remains before the empty laboratory chart check.'
    Scroll-To 'ResetPdfFolderButton'
    Invoke-Id 'ResetPdfFolderButton'; Ready
    # Resetting deletes the stored setting, so the page names the operator's own Documents\MRHUMedLIS archive again
    # rather than the folder this run isolated its exports in.
    $defaultFolder = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::MyDocuments)) 'MRHUMedLIS'
    if ((Get-Text 'PdfFolderText') -ne $defaultFolder) { throw 'Desktop default was not restored.' }
    Enter-VendorSettings
    # The export rows only exist in this session now, so the save pickers are exercised here rather than beside the
    # PDF folder controls that every administrator shares.
    Invoke-Id 'ExportLaboratoryButton'
    Cancel-Picker
    Ready
    if (!(Find-Id 'SettingsResultText').Current.Name.StartsWith('Export Cancelled; no Workbook was Created.')) { throw 'Export cancellation is not reported.' }
    $labExport = Join-Path $runDirectory 'laboratory.xlsx'
    Invoke-Id 'ExportLaboratoryButton'
    Pick-Path $labExport
    Ready
    if (!(Test-Path $labExport)) { throw 'Laboratory workbook was not saved.' }
    $userExport = Join-Path $runDirectory 'users.xlsx'
    Invoke-Id 'ExportUsersButton'
    Pick-Path $userExport
    Ready
    if (!(Test-Path $userExport)) { throw 'User workbook was not saved.' }
    Invoke-Id 'CopySetupButton'
    # The Settings browse buttons use the WinRT FolderPicker, whose dialog only takes a path typed into its name field.
    Pick-Path $runDirectory -Folder
    Ready
    if (!(Get-ChildItem $runDirectory -Filter 'SetupDatabase.ps1' -Recurse)) { throw 'Setup script was not copied.' }
    Capture 'settings-vendor-exports.png'
    Write-Output 'PASS vendor save pickers, export cancellation, and setup folder copy.'
    Tab 'WorkstationLicenseTab'
    Invoke-LicensingScenario
    Tab 'ActivityLogTab'
    Set-Text 'ActivitySearchInput' 'settingscreator'
    Invoke-Id 'RefreshActivityButton'; Ready
    [void](Wait-For { Find-Name 'Retained creator activity' } 'deleted user activity remains visible')
    Set-Text 'ActivitySearchInput' 'Deleted'
    Invoke-Id 'RefreshActivityButton'; Ready
    [void](Wait-For { (Text-Matches 'Account Deleted') -and (Text-Matches 'Laboratory Entry Deleted') -and !(Text-Matches 'PDF Save Folder Reset') } 'filtered deletion audit visible')
    Capture 'settings-retained-activity.png'
    Tab 'DashboardTab'
    [void](Wait-For { $c = Find-Id 'RequestsValue'; $c -and $c.Current.Name -eq '0' } 'dashboard emptied after deletion')
    Tab 'UsersTab'
    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    Write-Output 'PASS Settings reset and existing activity/status/users/sign-out workflows.'
    Write-Output "ARTIFACTS=$runDirectory"
} catch {
    $failure = $_
    if ($window -and $process -and !$process.HasExited) {
        try {
            Capture 'settings-failure.png'
            Write-Output ('UI_DIAGNOSTIC=' + (((Controls ([Windows.Automation.ControlType]::Text)) | ForEach-Object { $_.Current.Name }) -join ' | '))
            foreach ($candidate in [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))) {
                Write-Output ('OWNED_WINDOW=' + $candidate.Current.Name)
                foreach ($control in (Controls ([Windows.Automation.ControlType]::Edit) $candidate)) { Write-Output ('EDIT=' + $control.Current.AutomationId + ' / ' + $control.Current.Name) }
                foreach ($control in (Controls ([Windows.Automation.ControlType]::Button) $candidate)) { Write-Output ('BUTTON=' + $control.Current.AutomationId + ' / ' + $control.Current.Name) }
            }
        } catch { Write-Output ('UI_DIAGNOSTIC_UNAVAILABLE=' + $_.Exception.Message) }
    }
    throw $failure
} finally {
    try {
        if ($process) {
            try {
                if (!$process.HasExited) {
                    [void]$process.CloseMainWindow()
                    if (!$process.WaitForExit(5000)) { $process.Kill(); [void]$process.WaitForExit(5000) }
                }
            } finally { $process.Dispose() }
        }
    } finally {
        $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
        if ($secret) { $secret.Dispose() }
        $password = $superuserPassword = $superAdminPassword = $hash = $null
        # Keep screenshots/exports, but never retain disposable login/encryption credentials. A WebView2 child
        # can outlive the app and hold files, and a cleanup error must not mask the workflow result it follows.
        if ($ownsDirectory -and (Test-Path -LiteralPath $dataDirectory)) {
            $cleanup = [Diagnostics.Stopwatch]::StartNew()
            $removed = $false
            while (!$removed -and $cleanup.Elapsed.TotalSeconds -lt 20) {
                try { Remove-Item -LiteralPath $dataDirectory -Recurse -Force -ErrorAction Stop; $removed = $true }
                catch { Start-Sleep -Milliseconds 500 }
            }
            if (!$removed) { Write-Output "CLEANUP_INCOMPLETE=$dataDirectory" }
        }
    }
}
