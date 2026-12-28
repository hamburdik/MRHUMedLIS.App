param(
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe'),
    [string]$HarnessPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.SessionTests/bin/Debug/net10.0-windows/MRHUMedLIS.SessionTests.dll'),
    [switch]$Idle,
    [switch]$Pdf,
    [string]$PdfOutputDirectory
)
# Run in an unlocked interactive Windows desktop. Manual coverage always runs;
# -Idle additionally needs up to 750 seconds with NO keyboard/mouse activity anywhere.
# Never attach to existing apps, use seeded credentials, or open the normal database.
$ErrorActionPreference = 'Stop'
$AppPath = [IO.Path]::GetFullPath($AppPath)
$HarnessPath = [IO.Path]::GetFullPath($HarnessPath)
if ($PdfOutputDirectory) {
    if (!(Test-Path -LiteralPath $PdfOutputDirectory -PathType Container)) { throw 'PdfOutputDirectory must already exist.' }
    $PdfOutputDirectory = (Resolve-Path -LiteralPath $PdfOutputDirectory).Path
}
if ($Idle) {
    # The ten-minute expiry needs two signed-in sessions, but only one app process may hold the workstation
    # lease, so this case stays unreachable until it is reworked onto windows of a single instance.
    throw 'The -Idle case still launches a second app process, which the workstation lease refuses. Rework it onto one instance first.'
}
foreach ($path in @($AppPath, $HarnessPath)) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Build the app and standalone SessionTests harness first. Missing: $path" }
}
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
$script:SqliteSmokeHarnessPath = $HarnessPath
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Data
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
if (!('SessionSmokeNative' -as [type])) {
    Add-Type -TypeDefinition @'
public static class SessionSmokeNative {
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetWindow(System.IntPtr h, uint command);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetAncestor(System.IntPtr h, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError=true)] public static extern bool PostMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
    public static uint LastInputTick() {
        var info = new LASTINPUTINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(LASTINPUTINFO)) };
        if (!GetLastInputInfo(ref info)) throw new System.InvalidOperationException("GetLastInputInfo failed.");
        return info.dwTime;
    }
    public static uint IdleMilliseconds() { return unchecked((uint)GetTickCount64() - LastInputTick()); }
}
'@
}
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$runId = [Guid]::NewGuid().ToString('N')
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
$dataDirectory = Join-Path $tempRoot ('MRHUSession_' + $runId)
$markerPath = Join-Path $dataDirectory '.session-smoke-owner'
$ownedApps = [Collections.Generic.List[object]]::new()
$process = $window = $secret = $null
$ownsDirectory = $false
$accounts = @{}

function Assert([bool]$ok, [string]$message) { if (!$ok) { throw $message } }
function Wait-For([scriptblock]$condition, [string]$description, [int]$seconds = 30, [int]$intervalMs = 100) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $condition
        if ($result) { return $result }
        # Condition polling, not a fixed delay before observing an external process.
        if ($timer.Elapsed.TotalSeconds -lt $seconds) { Start-Sleep -Milliseconds $intervalMs }
    } while ($timer.Elapsed.TotalSeconds -lt $seconds)
    throw "Timeout after ${seconds}s: $description"
}
function Assert-IsolatedConfig([string]$path) {
    # AppConfig combines DataDirectory with these values; rooted values would escape it.
    $config = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    $names = @([string]$config.Database.KeyFile)
    foreach ($name in 'Default', 'LaboratoryEntry') {
        $builder = [Data.Common.DbConnectionStringBuilder]::new()
        # PowerShell adapts this IDictionary: property assignment would add a key.
        $builder.set_ConnectionString($config.ConnectionStrings.$name)
        Assert ($builder.ContainsKey('Data Source')) "No Data Source in $path ($name)."
        $names += [string]$builder['Data Source']
    }
    foreach ($name in $names) {
        Assert (![string]::IsNullOrWhiteSpace($name) -and $name -notmatch '[:/\\]' -and $name -notin @('.', '..')) "Refusing non-local database/key filename in $path."
    }
    $config
}
function Assert-OwnedProcess($app) {
    $owned = @($ownedApps | Where-Object { [object]::ReferenceEquals($_.Process, $app) })
    Assert ($owned.Count -eq 1) 'Refusing an unowned app process.'
    $app.Refresh()
    Assert (!$app.HasExited) "Owned app $($app.Id) exited unexpectedly."
    Assert ($app.StartTime.ToUniversalTime().Ticks -eq $owned[0].Started) 'Owned process identity changed.'
}
function Find-Id([string]$id, $parent = $script:window) {
    if ($null -eq $parent) { return $null }
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Find-Name([string]$name, $parent = $script:window) {
    if ($null -eq $parent) { return $null }
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function App-Windows($app = $script:process) {
    Assert-OwnedProcess $app
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id))
}
function Window-With([string]$id, $app = $script:process) {
    foreach ($candidate in (App-Windows $app)) {
        try { if (Find-Id $id $candidate) { return $candidate } }
        catch [Windows.Automation.ElementNotAvailableException] { } # Window transition; reacquire on the next condition check.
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
    Assert-OwnedProcess $script:process
    Assert ($null -ne $control -and $null -ne $script:window) 'Required control/window is missing.'
    Assert ($control.Current.ProcessId -eq $process.Id -and $window.Current.ProcessId -eq $process.Id) 'Refusing input to an unrelated process.'
}
function Focus-Control($control) {
    Assert-OwnedControl $control
    $window.SetFocus()
    [void][SessionSmokeNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    [void](Wait-For { [SessionSmokeNative]::GetForegroundWindow() -eq [IntPtr]$window.Current.NativeWindowHandle } 'owned foreground window')
    $form = Find-Id 'FormScrollViewer'
    if ($control.Current.IsOffscreen -and $form) {
        (Find-Id 'SignOutButton').SetFocus()
        $scroll = $form.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) {
            for ($percent = 0; $percent -le 100; $percent += 2) {
                $before = $scroll.Current.VerticalScrollPercent
                $scroll.SetScrollPercent(-1, $percent)
                [void][SessionSmokeNative]::DwmFlush()
                if ([Math]::Abs($before - $percent) -gt 0.5) {
                    [void](Wait-For { !$control.Current.IsOffscreen -or [Math]::Abs($scroll.Current.VerticalScrollPercent - $before) -gt 0.1 } 'scroll applied')
                }
                if (!$control.Current.IsOffscreen) { break }
            }
        }
    }
    [void](Wait-For { !$control.Current.IsOffscreen -and $control.Current.IsEnabled } 'visible enabled input')
    $control.SetFocus()
    [void](Wait-For { Focus-IsWithin $control } 'focus within intended control')
}
function Focus-IsWithin($control) {
    $focused = [Windows.Automation.AutomationElement]::FocusedElement
    while ($focused) {
        if ([Windows.Automation.Automation]::Compare($focused, $control)) { return $true }
        $focused = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($focused)
    }
    $false
}
function Value-Control($control) {
    Assert ($null -ne $control) 'Required value control is missing.'
    if ($control.Current.ControlType -eq [Windows.Automation.ControlType]::ComboBox) {
        $control = $control.FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
        Assert ($null -ne $control) 'Editable combo has no inner Edit.'
    }
    $control
}
function Get-Value($control) { (Value-Control $control).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Set-Value($control, [string]$value) {
    Focus-Control $control
    (Value-Control $control).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
    [void](Wait-For { (Get-Value $control) -ceq $value } 'value readback')
}
function Type-Value($control, [string]$value, [string]$expected = $value) {
    # Actual golden-path keyboard input, including editable-combo commit on TAB.
    # Restrict text to SendKeys literals so fixture strings cannot send commands.
    Assert ($value -notmatch '[+^%~(){}\[\]]') 'Type-Value requires literal smoke text.'
    Focus-Control $control
    $edit = Value-Control $control
    $edit.SetFocus()
    [void](Wait-For { Focus-IsWithin $edit } 'intended Edit has keyboard focus')
    Assert-OwnedControl $edit
    Assert ([SessionSmokeNative]::GetForegroundWindow() -eq [IntPtr]$window.Current.NativeWindowHandle -and (Focus-IsWithin $edit)) 'Refusing SendKeys outside the intended owned Edit.'
    $keys = if ($value.Length -eq 0) { '{BACKSPACE}' } else { $value }
    [Windows.Forms.SendKeys]::SendWait('^a' + $keys + '{TAB}')
    try { [void](Wait-For { (Get-Value $control) -ceq $expected } 'typed value committed') }
    catch { throw "Typed fixture readback failed in $($control.Current.AutomationId): expected '$expected'; actual '$(Get-Value $control)'." }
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
function Expect-ReceivedDetails([string]$stage) {
    # Choosing a laboratory type opens the request details in a window of its own, where the received date and time live.
    $picker = Wait-For { Find-Id 'ReceivedDetailsDateInput' } ($stage + ': the request details window opened') 20
    # The window belongs to the request page, so it hangs inside that page rather than beside it on the desktop.
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $node = $picker
    $popup = $null
    while ($node) {
        $parent = $walker.GetParent($node)
        if (!$parent) { break }
        if ($parent.Current.ControlType -eq [Windows.Automation.ControlType]::Window) { $popup = $parent; break }
        $node = $parent
    }
    Assert ($null -ne $popup) ($stage + ': the request details window is missing.')
    $band = $popup.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'ReceivedDetailsBandText'))
    Assert ($null -ne $band -and $band.Current.Name -ceq 'DATE AND TIME SAMPLE COLLECTED') ($stage + ': the collected date and time band does not read DATE AND TIME SAMPLE COLLECTED.')
    $ok = $popup.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'ReceivedDetailsOkButton'))
    Assert ($null -ne $ok -and $ok.Current.IsEnabled) ($stage + ': the ok button is missing or disabled.')
    Invoke-Control $ok
    [void](Wait-For { !(Find-Id 'ReceivedDetailsDateInput') } ($stage + ': the request details window closed') 20)
    [void](Wait-For {
        $button = Find-Id 'ClearEntryButton'
        return $button -and $button.Current.IsEnabled
    } ($stage + ': the request page is live again') 20)
}
function Post-Close {
    Assert-OwnedControl $window
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    [uint32]$ownerId = 0
    [void][SessionSmokeNative]::GetWindowThreadProcessId($handle, [ref]$ownerId)
    Assert ($handle -ne [IntPtr]::Zero -and [SessionSmokeNative]::IsWindow($handle) -and $ownerId -eq $process.Id) 'Refusing WM_CLOSE to an unrelated window.'
    Assert ([SessionSmokeNative]::PostMessage($handle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)) 'WM_CLOSE could not be posted.'
}
function Launch-App {
    Assert ($env:MRHUMEDLIS_DATA_DIRECTORY -ceq $dataDirectory -and $ownsDirectory) 'Isolated database environment was lost.'
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $AppPath
    $start.WorkingDirectory = [IO.Path]::GetDirectoryName($AppPath)
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['MRHUMEDLIS_DATA_DIRECTORY'] = $dataDirectory
    [Diagnostics.Process]::Start($start)
}
function Start-App {
    $app = Launch-App
    $ownedApps.Add([pscustomobject]@{ Process=$app; Started=$app.StartTime.ToUniversalTime().Ticks })
    Use-Window 'LoginButton' $app
    $app
}
function Login($account, [switch]$Administrator) {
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
    if ($Administrator) {
        Use-Window 'AdminSignOutButton'
        [void](Wait-For { $s = Find-Id 'AdminStatusText'; $s -and $s.Current.Name -eq 'Ready' -and (Find-Id 'AdminSignOutButton').Current.IsEnabled } 'administrator ready')
    } else {
        Use-Window 'RequestEntryTab'
        # The entry page opens on its Laboratory Dashboard; the request form returns once the page unlocks,
        # unless a resume prompt is waiting for an answer.
        [void](Wait-For {
            if (Find-Name 'Resume saved entry?') { return $true }
            $tab = Find-Id 'RequestEntryTab'
            $tab -and $tab.Current.IsEnabled
        } 'entry page interactive' 30)
        if (!(Find-Name 'Resume saved entry?')) {
            Show-RequestForm 'SubmitEntryButton'
            Use-Window 'SubmitEntryButton'
        }
    }
}
function Entry-Ready {
    [void](Wait-For { (Find-Name 'Resume saved entry?') -or ((Find-Id 'SubmitEntryButton').Current.IsEnabled -and (Find-Id 'ClearEntryButton').Current.IsEnabled) } 'entry ready or resume prompt')
    Assert (!(Find-Name 'Resume saved entry?')) 'Unexpected Resume saved entry? prompt.'
}
function Resume-Choice([ValidateSet('Resume entry', 'Start new entry', 'Sign out')][string]$choice) {
    [void](Wait-For { Find-Name 'Resume saved entry?' } 'Resume saved entry? dialog')
    Assert ((Find-Name 'Resume entry') -and (Find-Name 'Start new entry')) 'Resume dialog is missing its primary/secondary choices.'
    if ($choice -eq 'Sign out') {
        # Scope to the dialog button by built-in ContentDialog id; the page also has Sign out.
        Assert ((Find-Id 'CloseButton').Current.Name -ceq 'Sign out') 'Expected the resume dialog Sign out close button.'
        Invoke-Id 'CloseButton'
        Use-Window 'LoginButton'
    } else {
        Invoke-Name $choice
        [void](Wait-For {
            if (Find-Name 'Resume saved entry?') { return $false }
            # A resumed entry whose collected stamp was never edited asks for it again, exactly as a fresh
            # laboratory choice does, and the page stays disabled while that window stands.
            if (Find-Id 'ReceivedDetailsDateInput') { return $true }
            $tab = Find-Id 'RequestEntryTab'
            $null -ne $tab -and $tab.Current.IsEnabled
        } 'resume choice finished')
        if ($choice -ceq 'Start new entry') {
            # A fresh start lands on the Laboratory Dashboard, so bring the request form back for the fixture.
            Show-RequestForm 'SubmitEntryButton'
        }
        if (Find-Id 'ReceivedDetailsDateInput') { Expect-ReceivedDetails $choice }
        [void](Wait-For { (Find-Id 'SubmitEntryButton').Current.IsEnabled -and (Find-Id 'ClearEntryButton').Current.IsEnabled } 'request form ready' 30)
    }
}
function Sign-Out([switch]$Administrator) {
    $oldHandle = [IntPtr]$window.Current.NativeWindowHandle
    if ($Administrator) { Invoke-Id 'AdminSignOutButton' } else { Invoke-Id 'SignOutButton' }
    Use-Window 'LoginButton'
    [void](Wait-For { ![SessionSmokeNative]::IsWindow($oldHandle) } 'signed-out source window closed')
    Assert (@(App-Windows).Count -eq 1) 'Sign-out must leave exactly one owned login window.'
}
function Confirm-PdfName([string]$expected, [switch]$Cancel) {
    Assert-OwnedControl $window
    $reportHandle = [IntPtr]$window.Current.NativeWindowHandle
    $picker = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition)
        foreach ($candidate in $windows) {
            if ($candidate.Current.ProcessId -ne $process.Id -and [SessionSmokeNative]::GetWindow([IntPtr]$candidate.Current.NativeWindowHandle, 4) -ne $reportHandle) { continue }
            $edit = $candidate.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'File name:'),
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)))
            if ($edit -and !$edit.Current.IsOffscreen) {
                $handle = [SessionSmokeNative]::GetAncestor([IntPtr]$edit.Current.NativeWindowHandle, 2)
                if ($handle -ne [IntPtr]::Zero) { return @{ Window=[Windows.Automation.AutomationElement]::FromHandle($handle); Edit=$edit } }
            }
        }
    } 'owned PDF save picker'
    $actual = $picker.Edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    Assert ($actual -ceq $expected -or $actual -ceq ($expected + '.pdf')) "Wrong suggested PDF name: '$actual', expected '$expected'."
    $buttonId = if ($Cancel) { '2' } else { '1' }
    $buttonName = if ($Cancel) { 'Cancel' } else { 'Save' }
    # Shell file-list items reuse the dialog button IDs.
    $button = $picker.Window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $buttonId),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $buttonName)))
    Assert ($null -ne $button) 'Owned PDF picker confirmation button missing.'
    $button.SetFocus()
    Assert ($picker.Edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ceq $actual) 'Suggested filename changed before confirmation.'
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Draft-Payload($account) { Invoke-SqliteScalar 'SELECT Payload FROM AccountEntryDraft WHERE UserId=@id;' @{id=$account.Id} }
function Assert-NoDraft($account) {
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM AccountEntryDraft WHERE UserId=@id;' @{id=$account.Id}) -eq 0) 'An empty/discarded entry left a database draft.'
}
function Assert-Blank {
    Entry-Ready
    foreach ($id in 'PatientFirstNameInput','PatientMiddleNameInput','PatientLastNameInput','PatientSuffixInput','PatientAddressInput','BarangayInput','PhysicianIdInput') {
        Assert ((Get-Value (Find-Id $id)) -ceq '') "Blank entry retained $id."
    }
    # Municipality has a built-in default; only custom draft leakage is in scope here.
    Assert ((Get-Value (Find-Id 'MunicipalityInput')) -cne 'Smoke Municipality') 'Blank entry retained the custom draft municipality.'
    foreach ($code in 'LABCLCH','LABIMSER','LABHEMA','LABASSS','LABSTOE','LABURIA','LABGRAM') {
        Assert ((Find-Id "LaboratoryCode_$code").GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::Off) 'Blank entry retained a laboratory selection.'
    }
}
function Skin-Rows {
    # WinUI omits layout containers from UIA. Pair controls only within TEST boundaries.
    $ids = 'TestInput','ResultChoiceInput','ResultInput','SkinSlitSmearDescriptionInput','AfbFieldInput'
    $condition = [Windows.Automation.OrCondition]::new([Windows.Automation.Condition[]]@($ids | ForEach-Object {
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $_)
    }))
    $row = $null
    foreach ($control in $window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
        if ($control.Current.AutomationId -eq 'TestInput') {
            if ($row) { Assert ($null -ne $row.Result) 'TEST has no result.'; [pscustomobject]$row }
            $row = [ordered]@{ Test=$control; Result=$null; Description=$null; Afb=$null }
        } else {
            Assert ($null -ne $row) 'Result appeared before TEST.'
            $key = switch ($control.Current.AutomationId) {
                'ResultChoiceInput' { 'Result' } 'ResultInput' { 'Result' }
                'SkinSlitSmearDescriptionInput' { 'Description' } 'AfbFieldInput' { 'Afb' }
            }
            Assert ($null -eq $row[$key]) 'Ambiguous result row pairing.'
            $row[$key] = $control
        }
    }
    if ($row) { Assert ($null -ne $row.Result) 'Final TEST has no result.'; [pscustomobject]$row }
}
function Assert-GoldenDraft($payload) {
    Assert (![string]::IsNullOrWhiteSpace($payload)) 'Sign-out did not store a draft.'
    $draft = ConvertFrom-Json $payload
    Assert ($draft.FirstName -ceq 'Session' -and $draft.LastName -ceq 'Synthetic' -and $draft.Municipality -ceq 'Smoke Municipality' -and $draft.PhysicianId -ceq 'Smoke Physician') 'Stored patient/editable combo values differ from actual UI input.'
    Assert ($draft.Suffix -ceq 'III') 'Stored suffix lost uppercase III.'
    $labs = @($draft.Labs)
    Assert ($labs.Count -eq 1 -and $labs[0].Code -ceq 'LABASSS' -and $labs[0].IsSelected -and $draft.SelectedCode -ceq 'LABASSS') 'Stored skin smear selection is wrong.'
    $sites = @($labs[0].Rows | Where-Object { $_.Test -ceq 'Smoke skin site' })
    Assert ($sites.Count -eq 1 -and $sites[0].Result -ceq 'Smoke finding' -and $sites[0].Description -ceq 'Smoke description') 'Stored skin site/result/description differs from actual UI input.'
}
function Assert-GoldenUI {
    Entry-Ready
    foreach ($pair in @(@('PatientFirstNameInput','Session'), @('PatientLastNameInput','Synthetic'), @('PatientSuffixInput','III'), @('MunicipalityInput','Smoke Municipality'), @('PhysicianIdInput','Smoke Physician'))) {
        Assert ((Get-Value (Find-Id $pair[0])) -ceq $pair[1]) "Resume lost $($pair[0])."
    }
    Assert ((Find-Id 'LaboratoryCode_LABASSS').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::On) 'Resume lost skin smear selection.'
    $sites = @(Skin-Rows | Where-Object { (Get-Value $_.Test) -ceq 'Smoke skin site' })
    Assert ($sites.Count -eq 1 -and (Get-Value $sites[0].Result) -ceq 'Smoke finding' -and (Get-Value $sites[0].Description) -ceq 'Smoke description') 'Resume lost edited skin site/result/description.'
}

try {
    Assert (!(Test-Path -LiteralPath $dataDirectory)) 'Unique temporary directory already exists.'
    $sourceConfig = Assert-IsolatedConfig (Join-Path $PSScriptRoot '../MRHUMedLIS.App/appsettings.json')
    $appConfig = Assert-IsolatedConfig (Join-Path ([IO.Path]::GetDirectoryName($AppPath)) 'appsettings.json')
    $harnessConfig = Assert-IsolatedConfig (Join-Path ([IO.Path]::GetDirectoryName($HarnessPath)) 'appsettings.json')
    Assert ($sourceConfig.Database.KeyFile -ceq $appConfig.Database.KeyFile -and $sourceConfig.Database.KeyFile -ceq $harnessConfig.Database.KeyFile) 'App/harness/setup key filenames differ.'
    Assert ($appConfig.ConnectionStrings.Default -ceq $harnessConfig.ConnectionStrings.Default -and $appConfig.ConnectionStrings.LaboratoryEntry -ceq $harnessConfig.ConnectionStrings.LaboratoryEntry) 'App and harness database connection settings differ.'
    [void][IO.Directory]::CreateDirectory($dataDirectory)
    $marker = [IO.File]::Open($markerPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $bytes = [Text.Encoding]::UTF8.GetBytes($runId); $marker.Write($bytes, 0, $bytes.Length) } finally { $marker.Dispose() }
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $databasePath = [IO.Path]::GetFullPath((Invoke-SqliteScalar "SELECT file FROM pragma_database_list WHERE name='main';"))
    Assert ([IO.Path]::GetDirectoryName($databasePath) -ieq $dataDirectory) 'Harness did not use the isolated database.'
    Set-SmokePdfDirectory (Join-Path $dataDirectory 'reports')
    foreach ($kind in 'mls', 'other', 'admin') {
        $name = 'session_' + $kind + '_' + $runId
        $password = 'Session!26-' + [Guid]::NewGuid().ToString('N')
        $role = if ($kind -eq 'admin') { 'Laboratory Administrator' } else { 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' }
        $id = [int](Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Session','Synthetic',@email,@hash,RoleId,'Active' FROM Roles WHERE RoleName=@role RETURNING Id;
'@ @{name=$name;email=($name+'@example.invalid');hash=[BCrypt.Net.BCrypt]::HashPassword($password,12);role=$role})
        Assert ($id -gt 0) 'Generated account creation failed.'
        if ($kind -eq 'admin') {
            # The administrator deactivates an account later in this run, a duty the account only holds past two weeks.
            [void](Invoke-SqliteScalar "UPDATE Users SET CreatedAt=strftime('%Y-%m-%d %H:%M:%f','now','-15 days') WHERE Id=@id; SELECT 1;" @{id=$id})
        }
        $accounts[$kind] = [pscustomobject]@{ Id=$id; Name=$name; Password=$password }
    }
    $password = $null
    Write-Output 'PASS Fresh SQLCipher/DPAPI fixture and generated MLS/admin accounts; no normal database used.'

    $manualApp = Start-App
    Login $accounts.mls
    Assert-Blank
    foreach ($pair in @(@('JR.','Jr.'), @('sr.','Sr.'), @('iii','III'), @('Iii','III'), @('III','III'), @('',''))) {
        Type-Value (Find-Id 'PatientSuffixInput') $pair[0] $pair[1]
        Assert ((Get-Value (Find-Id 'PatientSuffixInput')) -ceq $pair[1]) "Suffix formatting failed for '$($pair[0])'."
    }
    Type-Value (Find-Id 'PatientSuffixInput') 'iii' 'III'
    Write-Output 'PASS Suffix keyboard input formats Jr./Sr., preserves III, and allows blank input.'
    Type-Value (Find-Id 'PatientFirstNameInput') 'Session'
    Type-Value (Find-Id 'PatientLastNameInput') 'Synthetic'
    Type-Value (Find-Id 'MunicipalityInput') 'Smoke Municipality'
    Type-Value (Find-Id 'PhysicianIdInput') 'Smoke Physician'
    $lab = Find-Id 'LaboratoryCode_LABASSS'
    Focus-Control $lab
    $lab.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    [void](Wait-For { $title = Find-Id 'LaboratorySectionTitle'; $title -and $title.Current.Name.EndsWith('LABASSS') } 'skin smear selected')
    Expect-ReceivedDetails 'select LABASSS'
    $site = @(Wait-For { $rows = @(Skin-Rows | Where-Object { $_.Description }); if ($rows.Count -gt 0) { $rows } } 'skin site rows')[0]
    Type-Value $site.Test 'Smoke skin site'
    Type-Value $site.Description 'Smoke description'
    Type-Value $site.Result 'Smoke finding'
    Sign-Out
    $golden = Draft-Payload $accounts.mls
    Assert-GoldenDraft $golden
    Write-Output 'PASS Manual sign-out stores actual patient, editable combos, skin site and result input.'

    # Exit from LOGIN, not from the entry form, then start a brand-new owned process. Closing the login page
    # hides it so overdue monitoring keeps running, which the tray smoke covers through the tray Exit item, so
    # this owned process is stopped here to free the workstation lease for the next launch.
    $loginHandle = [IntPtr]$window.Current.NativeWindowHandle
    Post-Close
    [void](Wait-For { ![SessionSmokeNative]::IsWindowVisible($loginHandle) } 'login close hid the window')
    $manualApp.Refresh()
    Assert (!$manualApp.HasExited) 'Login close must hide the window to the tray with monitoring still running.'
    $manualApp.Kill()
    Assert ($manualApp.WaitForExit(15000)) 'First app did not stop after its login close hid the window.'
    $manualApp = Start-App
    Assert ((Draft-Payload $accounts.mls) -ceq $golden) 'Restart changed the persisted draft.'
    Login $accounts.other
    Assert-Blank
    Assert-NoDraft $accounts.other
    Assert ((Draft-Payload $accounts.mls) -ceq $golden) 'Different MLS login changed the original draft.'
    Sign-Out
    Assert-NoDraft $accounts.other
    Write-Output 'PASS App restart persists draft; different MLS sees blank entry with no Resume prompt.'

    Login $accounts.mls
    Resume-Choice 'Sign out'
    Assert ((Draft-Payload $accounts.mls) -ceq $golden) 'Signing out from the resume dialog discarded the saved entry.'
    Login $accounts.mls
    Resume-Choice 'Resume entry'
    Assert-GoldenUI
    Write-Output 'PASS Resume-dialog sign-out preserves draft; primary Resume entry restores golden UI values after restart.'
    Sign-Out
    Assert-GoldenDraft (Draft-Payload $accounts.mls)
    Login $accounts.mls
    Resume-Choice 'Start new entry'
    Assert-Blank
    Assert-NoDraft $accounts.mls
    Write-Output 'PASS Secondary Start new entry deletes the database draft and resets the form.'

    # Closing the page never discards it: the window hides with the process alive, a relaunch wakes it, and only
    # sign out puts the entry in the database for the next login to resume.
    Type-Value (Find-Id 'PatientFirstNameInput') 'Native Close Draft'
    $entryHandle = [IntPtr]$window.Current.NativeWindowHandle
    Post-Close
    [void](Wait-For { $manualApp.Refresh(); !$manualApp.HasExited -and ![SessionSmokeNative]::IsWindowVisible($entryHandle) } 'native close hid the entry page')
    Assert (!(Window-With 'LoginButton')) 'Hiding the entry page opened a login window of its own.'
    $relaunch = Launch-App
    if (!$relaunch.WaitForExit(30000)) { $relaunch.Kill(); throw 'Relaunch of the hidden page kept running instead of waking it.' }
    Assert ($relaunch.ExitCode -eq 0) "Relaunch of the hidden page exited $($relaunch.ExitCode) instead of 0."
    $relaunch.Dispose()
    Use-Window 'SubmitEntryButton' $manualApp
    Assert ([SessionSmokeNative]::IsWindowVisible($entryHandle)) 'Relaunch did not wake the hidden entry page.'
    Assert ((Get-Value (Find-Id 'PatientFirstNameInput')) -ceq 'Native Close Draft') 'Hiding the page discarded the typed name.'
    Write-Output 'PASS Native close hides the entry page with its entry intact and a relaunch wakes that page.'
    Sign-Out
    $closeDraft = Draft-Payload $accounts.mls
    Assert ((ConvertFrom-Json $closeDraft).FirstName -ceq 'Native Close Draft') 'Sign out after a closed page lost the draft.'
    Login $accounts.mls
    Resume-Choice 'Resume entry'
    Assert ((Get-Value (Find-Id 'PatientFirstNameInput')) -ceq 'Native Close Draft') 'Closed-session draft did not resume.'
    Write-Output 'PASS Entry closed to the tray then signed out resumes under the same name at the next login.'

    # The workstation lease belongs to the running process, so a relaunch hands off to it and quits rather than
    # opening a second window over the signed-in account.
    $relaunch = Launch-App
    if (!$relaunch.WaitForExit(30000)) { $relaunch.Kill(); throw 'Relaunch kept running instead of handing off to the leased instance.' }
    Assert ($relaunch.ExitCode -eq 0) "Relaunch exited $($relaunch.ExitCode) instead of 0 after handing off."
    $relaunch.Dispose()
    Use-Window 'SubmitEntryButton' $manualApp
    Assert ((Get-Value (Find-Id 'PatientFirstNameInput')) -ceq 'Native Close Draft') 'Hand-off discarded the signed-in entry.'
    Assert ((Draft-Payload $accounts.mls) -ceq $closeDraft) 'Refused relaunch changed the saved draft.'
    Type-Value (Find-Id 'PatientFirstNameInput') 'Revoked Session Draft'
    $null = Invoke-SqliteScalar "UPDATE Users SET AccountStatus='Inactive' WHERE Id=@id;" @{id=$accounts.mls.Id}
    Sign-Out
    Assert ((ConvertFrom-Json (Draft-Payload $accounts.mls)).FirstName -ceq 'Revoked Session Draft') 'Deactivation prevented sign-out draft preservation.'
    $null = Invoke-SqliteScalar "UPDATE Users SET AccountStatus='Active' WHERE Id=@id;" @{id=$accounts.mls.Id}
    Login $accounts.mls
    Resume-Choice 'Resume entry'
    Assert ((Get-Value (Find-Id 'PatientFirstNameInput')) -ceq 'Revoked Session Draft') 'Reactivated account did not recover its draft.'
    Write-Output 'PASS Relaunch hands off to the leased instance; deactivated session can sign out and preserve its draft.'

    Invoke-Id 'ClearEntryButton'
    [void](Wait-For { (Get-Value (Find-Id 'PatientFirstNameInput')) -ceq '' -and (Find-Id 'ClearEntryButton').Current.IsEnabled } 'clear finished')
    Assert-Blank
    Assert-NoDraft $accounts.mls
    Sign-Out
    Assert-NoDraft $accounts.mls
    Login $accounts.mls
    Assert-Blank
    Sign-Out
    Assert-NoDraft $accounts.mls
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE CreatedByUserId IN (@mls,@other);' @{mls=$accounts.mls.Id;other=$accounts.other.Id}) -eq 0) 'Draft smoke unexpectedly submitted a laboratory request.'
    Write-Output 'PASS Clear Entry deletes the saved draft; blank sign-out/relogin does not recreate it.'

    Login $accounts.admin -Administrator
    Sign-Out -Administrator
    Assert ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@id AND Action='Logout' AND Details='';" @{id=$accounts.admin.Id}) -eq 1) 'Manual administrator sign-out audit is missing.'
    Write-Output 'PASS Administrator manual sign-out returns to login and records Logout.'
    if ($Pdf) {
        $pdfRoot = Join-Path $dataDirectory 'Pdfs'
        $null = Invoke-SqliteScalar "INSERT INTO ApplicationSettings(SettingKey,SettingValue) VALUES('PdfOutputDirectory',@path) ON CONFLICT(SettingKey) DO UPDATE SET SettingValue=excluded.SettingValue;" @{path=$pdfRoot}
        foreach ($index in 1, 2) {
            $middle = if ($index -eq 1) { 'Perez' } else { '' }
            $entryId = Invoke-SqliteScalar @'
INSERT INTO laboratoryrequest(PatientId,PatientName,FirstName,MiddleName,LastName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,LaboratoryCode,SerialNumber)
VALUES(@patient,'Synthetic PDF Patient','Edwin',@middle,'Ehidio','Synthetic test address','1990-01-01','Male','Single','Synthetic Physician','2026-10-28 08:00:00','2026-10-28 09:00:00','Skin smear',@owner,'LABASSS',@serial) RETURNING EntryId;
'@ @{patient="PDF-SYNTHETIC-$index";middle=$middle;owner=$accounts.mls.Id;serial=$index}
            $null = Invoke-SqliteScalar @'
INSERT INTO LaboratoryRequestResult(EntryId,RowNumber,Section,Test,Result,Unit,ReferenceRange,LowerLimit,UpperLimit,Description,AfbField)
VALUES(@entry,1,'','RIGHT EARLOBE','0','','','','','NEGATIVE FOR ACID FAST BACILLI','no bacilli in 100 fields'),
      (@entry,2,'','RESULT','NEGATIVE','','','','','','');
'@ @{entry=$entryId}
        }
        Login $accounts.admin -Administrator
        (Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        foreach ($index in 1, 2) {
            [void](Wait-For { $c = Find-Id 'LabSearchInput'; $c -and !$c.Current.IsOffscreen -and $c.Current.IsEnabled -and (Find-Id 'AdminSignOutButton').Current.IsEnabled -and (Find-Id 'AdminStatusText').Current.Name -ceq 'Ready' } 'laboratory entries ready')
            Set-Value (Find-Id 'LabSearchInput') "PDF-SYNTHETIC-$index"
            Invoke-Id 'RefreshEntriesButton'
            $item = Wait-For {
                $list = Find-Id 'LaboratoryEntriesList'
                if ($list.Current.IsEnabled -and (Find-Id 'AdminStatusText').Current.Name -ceq 'Ready') {
                    $items = $list.FindAll([Windows.Automation.TreeScope]::Children,
                        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem))
                    if ($items.Count -eq 1 -and (Find-Name "PDF-SYNTHETIC-$index" $items[0])) { return $items[0] }
                }
            } 'one refreshed synthetic PDF entry'
            $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Invoke-Id 'ReprintPdfButton'
            Use-Window 'SavePdfButton'
            [void](Wait-For { Find-Name 'Available VALIDATOR?' } 'validator choice')
            Invoke-Name 'No'
            [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled -and (Find-Id 'ReportStatusText').Current.Name.StartsWith('Review the report') } 'PDF preview ready' 60)
            $base = if ($index -eq 1) { 'Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR' } else { 'Ehidio,Edwin_ACID-FAST STAINING FOR SKIN SLIT SMEAR' }
            if ($index -eq 1) {
                Invoke-Id 'SavePdfButton'
                Confirm-PdfName $base -Cancel
                [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name.StartsWith('Save Cancelled') } 'PDF cancellation')
                Assert (@(Get-ChildItem -LiteralPath $pdfRoot -Filter '*.pdf' -Recurse).Count -eq 0) 'Cancelled PDF save created a file.'
            }
            $saves = if ($index -eq 1) { 2 } else { 1 }
            $firstHash = $null
            foreach ($number in 1..$saves) {
                $expected = if ($number -eq 1) { $base } else { "$base ($number)" }
                Invoke-Id 'SavePdfButton'
                Confirm-PdfName $expected
                try { [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled -and (Find-Id 'ReportStatusText').Current.Name.StartsWith('PDF saved:') } 'actual PDF export finished' 60) }
                catch {
                    Write-Output "PDF status: $((Find-Id 'ReportStatusText').Current.Name); save enabled=$((Find-Id 'SavePdfButton').Current.IsEnabled)."
                    throw
                }
                $path = (Find-Id 'ReportStatusText').Current.Name.Substring('PDF saved: '.Length)
                Assert ([IO.Path]::GetFullPath($path).StartsWith($pdfRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) 'PDF escaped the isolated output directory.'
                Assert ([IO.Path]::GetFileName($path) -ceq ($expected + '.pdf')) "Actual saved PDF filename '$([IO.Path]::GetFileName($path))' differs from '$expected.pdf'."
                $bytes = [IO.File]::ReadAllBytes($path)
                Assert ($bytes.Length -gt 1000 -and [Text.Encoding]::ASCII.GetString($bytes,0,5) -ceq '%PDF-') 'Saved file is not a nonempty PDF.'
                if ($number -eq 1) { $firstPath = $path; $firstHash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
                else { Assert ((Get-FileHash -LiteralPath $firstPath -Algorithm SHA256).Hash -ceq $firstHash) 'Second save overwrote the first PDF.' }
                if ($PdfOutputDirectory) {
                    $output = Join-Path $PdfOutputDirectory ($runId + '-' + [IO.Path]::GetFileName($path))
                    [IO.File]::Copy($path, $output, $false)
                    Write-Output "PDF artifact: $output"
                }
            }
            Post-Close
            Use-Window 'AdminSignOutButton'
        }
        Assert ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@id AND Action='LaboratoryPdfReprinted';" @{id=$accounts.admin.Id}) -eq 3) 'PDF saves were not audited exactly once each.'
        Sign-Out -Administrator
        Write-Output 'PASS Native PDF preview, full laboratory filename with/without middle initial, cancellation, duplicate protection, and export audits.'
    }
    $loginHandle = [IntPtr]$window.Current.NativeWindowHandle
    Post-Close
    [void](Wait-For { ![SessionSmokeNative]::IsWindowVisible($loginHandle) } 'final login close hid the window')
    $manualApp.Refresh()
    Assert (!$manualApp.HasExited) 'The final login close must hide to the tray like every other one.'
    $manualApp.Kill()
    Assert ($manualApp.WaitForExit(15000)) 'Manual test app did not stop after its final login close hid the window.'

    if ($Idle) {
        $mlsApp = Start-App
        Login $accounts.mls
        Assert-Blank
        $adminApp = Start-App
        Login $accounts.admin -Administrator
        (Find-Id 'UsersTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        [void](Wait-For { $c = Find-Id 'UserSearchInput'; $c -and !$c.Current.IsOffscreen -and $c.Current.IsEnabled } 'users section ready')
        Set-Value (Find-Id 'UserSearchInput') $accounts.other.Name
        Invoke-Id 'RefreshUsersButton'
        $otherItem = Wait-For {
            $list = Find-Id 'UsersList'
            if ($list.Current.IsEnabled) {
                $items = $list.FindAll([Windows.Automation.TreeScope]::Children,
                    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem))
                if ($items.Count -eq 1) { $items[0] }
            }
        } 'one filtered account'
        $otherItem.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Invoke-Id 'DeactivateUserButton'
        [void](Wait-For { Find-Name 'Deactivate account?' } 'administrator confirmation left open for idle expiry')
        Use-Window 'SubmitEntryButton' $mlsApp
        Type-Value (Find-Id 'PatientFirstNameInput') 'Idle Preserved Draft'
        $auditStart = [long](Invoke-SqliteScalar 'SELECT COALESCE(MAX(Id),0) FROM ActivityLog;')
        $lastTick = [SessionSmokeNative]::LastInputTick()
        $initialIdle = [SessionSmokeNative]::IdleMilliseconds()
        Assert ($initialIdle -lt 5000) 'Final typed draft did not establish a recent global input baseline.'
        $state = @{ ExternalActivity=$false; Mls=$false; Admin=$false; PreviousIdle=$initialIdle }
        $idleTimer = [Diagnostics.Stopwatch]::StartNew()
        Write-Output 'IDLE Waiting up to 750s for BOTH owned sessions. Do not use keyboard/mouse anywhere: GetLastInputInfo is global; external activity extends the 10-minute wait.'
        try {
            # Read-only UIA + native time queries only: no focus, Invoke, typing, or mouse input here.
            [void](Wait-For {
                if ([SessionSmokeNative]::LastInputTick() -ne $lastTick) { $state.ExternalActivity = $true }
                $globalIdle = [SessionSmokeNative]::IdleMilliseconds()
                foreach ($pair in @(@('Mls', $mlsApp), @('Admin', $adminApp))) {
                    $loginWindow = Window-With 'LoginButton' $pair[1]
                    if ($loginWindow -and !$state[$pair[0]]) {
                        # One polling interval of tolerance, including input immediately after logout.
                        Assert ([Math]::Max($globalIdle, $state.PreviousIdle) -ge 599000) "$($pair[0]) logged out before ten minutes of global inactivity."
                        $state[$pair[0]] = $true
                    }
                }
                $state.PreviousIdle = $globalIdle
                $state.Mls -and $state.Admin
            } 'both MLS and administrator idle login windows' 750 1000)
        } catch {
            Write-Output ("IDLE diagnostic: elapsed={0:N1}s; global inactivity={1:N1}s; external input observed={2}; MLS login={3}; admin login={4}. Global keyboard/mouse activity restarts the production timeout; rerun on an untouched unlocked desktop." -f $idleTimer.Elapsed.TotalSeconds, ([SessionSmokeNative]::IdleMilliseconds()/1000.0), $state.ExternalActivity, $state.Mls, $state.Admin)
            throw
        }
        foreach ($account in @($accounts.mls, $accounts.admin)) {
            $details = @(ConvertFrom-Json (Invoke-SqliteScalar "SELECT json_group_array(Details) FROM ActivityLog WHERE Id>@after AND ActorUserId=@id AND Action='Logout';" @{after=$auditStart;id=$account.Id}))
            Assert ($details.Count -eq 1 -and $details[0] -ceq 'Signed out after 10 minutes without keyboard or mouse activity.') 'Idle Logout audit does not identify the ten-minute keyboard/mouse timeout.'
        }
        Assert ((Invoke-SqliteScalar 'SELECT AccountStatus FROM Users WHERE Id=@id;' @{id=$accounts.other.Id}) -ceq 'Active') 'Idle expiry executed an unconfirmed administrator action.'
        $idleDraft = Draft-Payload $accounts.mls
        Assert ((ConvertFrom-Json $idleDraft).FirstName -ceq 'Idle Preserved Draft') 'Idle logout lost the MLS database draft.'
        Use-Window 'LoginButton' $mlsApp
        Login $accounts.mls
        Resume-Choice 'Resume entry'
        Assert ((Get-Value (Find-Id 'PatientFirstNameInput')) -ceq 'Idle Preserved Draft') 'Idle draft failed to resume after relogin.'
        Write-Output ('PASS Both owned windows idle-logout with timeout audits; MLS draft resumes ({0:N1}s).' -f $idleTimer.Elapsed.TotalSeconds)
    } else { Write-Output 'SKIP Idle timeout case (run with -Idle on an untouched desktop).' }
} catch {
    Write-Output $_.ScriptStackTrace
    throw
} finally {
    # Keep the isolated directory if any owned process cannot be stopped safely.
    $cleanupErrors = [Collections.Generic.List[string]]::new()
    try {
        foreach ($owned in $ownedApps) {
            $app = $owned.Process
            try {
                $app.Refresh()
                if (!$app.HasExited) {
                    Assert-OwnedProcess $app
                    # Cleanup may interrupt a failed draft operation, but ONLY in this disposable fixture.
                    $app.Kill()
                    Assert ($app.WaitForExit(10000)) 'Owned app did not exit during cleanup.'
                }
            } catch { $cleanupErrors.Add($_.Exception.Message) }
            finally { $app.Dispose() }
        }
    } finally {
        if ($secret) { $secret.Dispose() }
        foreach ($account in $accounts.Values) { $account.Password = $null }
        $password = $captcha = $null
        $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
        if ($ownsDirectory -and (Test-Path -LiteralPath $dataDirectory)) {
            try {
                Assert ($cleanupErrors.Count -eq 0) 'Keeping temporary data because owned process cleanup failed.'
                Assert ([IO.Path]::GetFullPath($dataDirectory) -ceq (Join-Path $tempRoot ('MRHUSession_' + $runId))) 'Refusing cleanup of an unexpected directory.'
                Assert ([IO.Path]::GetDirectoryName($dataDirectory) -ieq $tempRoot) 'Cleanup target is outside the temp root.'
                Assert (!((Get-Item -LiteralPath $dataDirectory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Refusing cleanup of a linked directory.'
                Assert ([IO.File]::ReadAllText($markerPath) -ceq $runId) 'Temporary directory ownership marker changed.'
                Assert (@(Get-ChildItem -LiteralPath $dataDirectory -Force -Recurse | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count -eq 0) 'Refusing cleanup through a linked fixture child.'
                Remove-Item -LiteralPath $dataDirectory -Recurse -Force
            } catch { $cleanupErrors.Add($_.Exception.Message) }
        }
    }
    if ($cleanupErrors.Count -gt 0) { throw "Cleanup incomplete; inspect $dataDirectory. $($cleanupErrors -join ' ')" }
}
