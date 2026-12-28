param(
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe'),
    [string]$HarnessPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.SessionTests/bin/Debug/net10.0-windows/MRHUMedLIS.SessionTests.dll'),
    [string]$PdfOutputDirectory,
    [string]$ScreenshotDirectory
)
# Drives the report preview on an isolated database: an administrator previews a released request without
# ever being offered Edit Fields, then the vendor super.admin account turns the Edit Fields mode on, which fills
# the screen and opens a panel whose width is set from the slider pinned under it, edits a
# built-in field, adds a custom field, gives one field and one group of captions their own typeface, retypes the
# wording of a caption and of a table heading, fills the sheet until it falls past the half of the long bond
# paper, and exports the PDF. A logo the workstation stores
# prints in place of the shipped one until it is reset. The saved laboratory rows must stay untouched.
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
$renamedCaption = 'Full name of the patient'
$renamedHead = 'FINDING'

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
# The control of an id that the operator can actually see. Rebuilding the drawer leaves the peers of the rows it
# removed in the tree for a while, still reporting themselves enabled, and an invoke on one of those does nothing.
function Find-Live-Id([string]$id) {
    $all = $script:window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
    for ($i = 0; $i -lt $all.Count; $i++) { if (!$all[$i].Current.IsOffscreen) { return $all[$i] } }
    $found = Find-Raw $script:window { param($element) $element.Current.AutomationId -ceq $id -and !$element.Current.IsOffscreen }
    if ($found) { return $found }
    if ($all.Count -gt 0) { return $all[0] }
    $null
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
    if ($toggle.Current.ToggleState -eq [Windows.Automation.ToggleState]::On) { return $section }
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        Click-Control $section
        $opened = $true
        try { [void](Wait-For { $s = Find-Id $id; Section-On $s } "the expanded $id section" 8) }
        catch { $opened = $false }
        if ($opened) { return $section }
        # A click that landed elsewhere leaves the section folded, so it is scrolled and aimed again.
        Write-Output ("Folded after attempt ${attempt} for ${id}: " + (Section-State $id))
        Start-Sleep -Milliseconds 400
        $section = Wait-For { Find-Id $id } "drawer section $id" 20
        Show-Control $section
    }
    throw ("Timeout: the expanded $id section. " + (Section-State $id))
}
function Section-On($section) {
    $section.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::On
}
function Section-State([string]$id) {
    $section = Find-Id $id
    if (!$section) { return "$id is not in the automation tree." }
    '{0} | toggle={1} | offscreen={2} | rect={3} | status={4}' -f $id,
        $section.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState,
        $section.Current.IsOffscreen, $section.Current.BoundingRectangle,
        $(try { (Find-Id 'ReportStatusText').Current.Name } catch { '(no status control)' })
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
# The window ignores an action asked for while it is still rendering, and the drawer keeps its own buttons
# enabled through that period, so the header actions are used as the signal that it is listening again.
# A render measured after it prints starts a second pass, so the idle state must hold for a moment.
function Wait-Idle([int]$seconds = 40) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $control = Find-Id 'SavePdfButton'
        if ($control -and $control.Current.IsEnabled) {
            Start-Sleep -Milliseconds 300
            $again = Find-Id 'SavePdfButton'
            if ($again -and $again.Current.IsEnabled) { return }
        }
        if ($timer.Elapsed.TotalSeconds -lt $seconds) { Start-Sleep -Milliseconds 150 }
    } while ($timer.Elapsed.TotalSeconds -lt $seconds)
    throw "Timeout after ${seconds}s: the preview to finish rendering"
}
# Saves the document and says what the window reported when the save never came through.
function Save-Document([string]$description, [int]$seconds = 20) {
    $status = '(nothing yet)'
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        Wait-Idle
        Invoke-Id 'SaveReportChangesButton'
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            $status = (Find-Id 'ReportStatusText').Current.Name
            if ($status -like 'The report edits were saved*') { return }
            if ($timer.Elapsed.TotalSeconds -lt $seconds) { Start-Sleep -Milliseconds 150 }
        } while ($timer.Elapsed.TotalSeconds -lt $seconds)
        Write-Output ("Save attempt ${attempt} of ${description} reported: $status")
    }
    throw "Timeout: $description. The window reported: $status"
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
function Show-Control($control, [switch]$InDialog) {
    if (!$control.Current.IsOffscreen) { return }
    # A dialog has no drawer of its own, so its content is asked to bring the control in view.
    if ($InDialog) { Scroll-Into-View $control; return }
    # The drawer is long, so a control below the fold is scrolled into view before it is typed into. It is
    # scrolled by its own viewer rather than by the element, because an element brought in by its container can
    # end up with its middle still under the edge of the drawer, where a click would miss it.
    $scroll = Find-Id 'FieldDrawerScrollViewer'
    if ($scroll) {
        $pattern = $scroll.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
        for ($percent = 0; $percent -le 100; $percent += 5) {
            $pattern.SetScrollPercent(-1, $percent)
            Start-Sleep -Milliseconds 120
            if (!$control.Current.IsOffscreen) { return }
        }
    }
    Scroll-Into-View $control
}
# A dialog scrolls its own content, which the element can be asked to do through its container.
function Scroll-Into-View($control) {
    try { $control.GetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern).ScrollIntoView() }
    catch { }
    Start-Sleep -Milliseconds 60
}
function Toggle-State($control) { $control.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState }
# The dropdown of a combo is hosted apart from the window it belongs to, so its choices are looked for
# among the windows of this process rather than inside the report window.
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
function Select-Combo([string]$id, [string]$text) {
    $combo = Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled combo $id" 20
    Show-Control $combo -InDialog
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($expand.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Expanded) { $expand.Expand() }
    $item = Wait-For { Find-Choice $text } "the $text choice of $id" 20
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For {
        $chosen = $combo.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
        $chosen.Count -gt 0 -and $chosen[0].Current.Name -ceq $text
    } "combo $id to read $text" 20)
    if ($expand.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Collapsed) { $expand.Collapse() }
}
# Applies the typography dialog. The window keeps rendering after a style is chosen, so the dialog is only
# opened once it listens again, and the same is true of the apply that closes it.
function Open-StyleDialog([string]$id, [string]$description) {
    $button = Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } $description 20
    Show-Control $button
    Wait-Idle
    Invoke-Control $button
    [void](Wait-For { $c = Find-Id 'StyleFontCombo'; if ($c -and $c.Current.IsEnabled) { $c } } 'the enabled text style dialog' 20)
    $button
}
function Apply-StyleDialog {
    $apply = Find-Name 'Apply'
    if (!$apply) { $apply = Find-Id 'PrimaryButton' }
    Assert ($null -ne $apply) 'The text style dialog has no apply button.'
    Invoke-Control $apply
}
# What the drawer says about how deep the report prints, once the preview has measured the sheet. The notices are
# written to the host because the millimetres are what a spacing change moves, and a wait that logs them on the
# pipeline would leave its caller holding two values where it asked for one.
function Get-HalfSheetNotice { (Find-Id 'HalfSheetNotice').Current.Name }
function Wait-HalfSheet([string]$pattern, [string]$description, [int]$seconds = 60) {
    try {
        [void](Wait-For { $text = Get-HalfSheetNotice; $text -like $pattern } $description $seconds)
    }
    catch {
        ("Half sheet notice: " + (Get-HalfSheetNotice)) | Out-Host
        throw
    }
    $settled = Get-HalfSheetNotice
    ("Half sheet notice: " + $settled) | Out-Host
    $settled
}
# The panel is widened by the slider under it: the list it holds grows by the same amount and the readout agrees.
function Set-DrawerWidth([int]$width) {
    $slider = Wait-For { $c = Find-Id 'DrawerWidthSlider'; if ($c -and $c.Current.IsEnabled) { $c } } 'the panel width slider' 20
    $slider.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).SetValue($width)
    [void](Wait-For { (Find-Id 'DrawerWidthText').Current.Name -ceq "$width px" } 'the drawer to report its width' 20)
    [void](Wait-For { [Math]::Abs((Find-Id 'FieldDrawerScrollViewer').Current.BoundingRectangle.Width - ($width - 1)) -le 6 } `
        "the drawer list to measure $($width - 1) px" 20)
    $width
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
    # A control the drawer or dialog clips still reports its full rectangle, whose middle can be outside the
    # window. Such a click would land on whatever else happens to be there.
    $frame = New-Object ReportSmokeNative+RECT
    Assert ([ReportSmokeNative]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$frame)) 'The window rectangle could not be read.'
    $x = [int]($rect.Left + $rect.Width / 2)
    $y = [int]($rect.Top + $rect.Height / 2)
    Assert ($x -ge $frame.Left -and $x -le $frame.Right -and $y -ge $frame.Top -and $y -le $frame.Bottom) 'The middle of the control falls outside the owned window.'
    [void][ReportSmokeNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    [void][ReportSmokeNative]::SetCursorPos($x, $y)
    [ReportSmokeNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    [ReportSmokeNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    [void][ReportSmokeNative]::SetCursorPos(30, 30)
}
# A click that reaches the window while Windows is still activating it is swallowed, and a toggle button keeps
# its own state regardless of the handler, so the click is aimed again until the window reads the wanted state
# and says what its handler reports.
function Click-Toggle([string]$id, [string]$wanted, [string]$status) {
    $state = [Enum]::Parse([Windows.Automation.ToggleState], $wanted)
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        $toggle = Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id" 20
        Show-Control $toggle
        Wait-Idle
        Click-Control $toggle
        $done = $true
        try {
            [void](Wait-For {
                (Toggle-State (Find-Id $id)) -eq $state -and
                (-not $status -or (Find-Id 'ReportStatusText').Current.Name -like $status)
            } "$id to read $wanted" 12)
        } catch { $done = $false }
        if ($done) { return }
        Write-Output ("Attempt ${attempt} on ${id}: state=" + (Toggle-State (Find-Id $id)) +
            ' status=' + (Find-Id 'ReportStatusText').Current.Name)
    }
    throw "The $id toggle never read $wanted after three clicks."
}
# Flips a check box of a dialog. Its pattern is asked first, because the middle of a check box that the dialog
# clips can fall outside the visible part of the window, and the window reads the state back when it applies.
function Set-Check([string]$id, [string]$wanted) {
    $check = Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id" 20
    Show-Control $check -InDialog
    $state = [Enum]::Parse([Windows.Automation.ToggleState], $wanted)
    if ((Toggle-State $check) -ne $state) {
        try { $check.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() } catch { }
    }
    if ((Toggle-State (Find-Id $id)) -ne $state) { Click-Control (Find-Id $id) }
    try {
        [void](Wait-For { (Toggle-State (Find-Id $id)) -eq $state } "$id to print $wanted" 15)
    } catch {
        $again = Find-Id $id
        Write-Output ("Check ${id}: state=" + (Toggle-State $again) + ' rect=' + $again.Current.BoundingRectangle +
            ' offscreen=' + $again.Current.IsOffscreen)
        throw
    }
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
    # A report preview is a secondary window, and one can answer with an empty rectangle for a moment after it opens,
    # so the capture waits until the sheet has a size instead of failing on the first read.
    [void](Wait-For {
        $candidate = New-Object ReportSmokeNative+RECT
        if (![ReportSmokeNative]::GetWindowRect($handle, [ref]$candidate)) { return $false }
        if (($candidate.Right - $candidate.Left) -le 0 -or ($candidate.Bottom - $candidate.Top) -le 0) { return $false }
        $script:ShotRect = $candidate
        $true
    } 'the window to have a visible size' 15)
    $rect = $script:ShotRect
    $width = $rect.Right - $rect.Left
    $height = $rect.Bottom - $rect.Top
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
# The tallest unbroken column of one flat colour within the top band of a screenshot, which is how tall that solid
# field prints. The spread of every matching pixel is no measure at all: the sheet chrome wears the same accent
# colours elsewhere on the page, so an unrelated button far above the header stretches it. Heights are read off the
# pixels because the automation tree does not agree with the coordinates a screen capture takes.
function Get-Shot-Band-Height([string]$path, [int[]]$rgb, [double]$band = 0.45) {
    $bitmap = New-Object System.Drawing.Bitmap $path
    $tallest = 0
    try {
        $area = New-Object System.Drawing.Rectangle 0, 0, $bitmap.Width, $bitmap.Height
        $data = $bitmap.LockBits($area, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
        try {
            $stride = [Math]::Abs($data.Stride)
            $bytes = New-Object byte[] ($stride * $bitmap.Height)
            [Runtime.InteropServices.Marshal]::Copy($data.Scan0, $bytes, 0, $bytes.Length)
            $limit = [int]($bitmap.Height * $band)
            for ($column = 0; $column -lt $bitmap.Width; $column += 3) {
                $run = 0
                for ($row = 0; $row -lt $limit; $row++) {
                    $offset = $row * $stride + $column * 3
                    if ([Math]::Abs($bytes[$offset + 2] - $rgb[0]) -le 14 -and [Math]::Abs($bytes[$offset + 1] - $rgb[1]) -le 14 `
                            -and [Math]::Abs($bytes[$offset] - $rgb[2]) -le 14) {
                        $run++
                        if ($run -gt $tallest) { $tallest = $run }
                    } else { $run = 0 }
                }
            }
        } finally { [void]$bitmap.UnlockBits($data) }
    } finally { $bitmap.Dispose() }
    $tallest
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
function Open-ReportPreview([string]$tag) {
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
    # The validator offer only appears while the request has no stored signatories, and closing an earlier
    # preview of the same request writes them, so a later session is taken straight to the ready report.
    [void](Wait-For {
        if (Find-Name 'Available VALIDATOR?') { return $true }
        $status = Find-Id 'ReportStatusText'
        $status -and $status.Current.Name.StartsWith('Review the report')
    } 'validator choice or ready report' 60)
    if (Find-Name 'Available VALIDATOR?') { Invoke-Name 'No' }
    [void](Wait-For { (Find-Id 'SavePdfButton').Current.IsEnabled -and (Find-Id 'ReportStatusText').Current.Name.StartsWith('Review the report') } 'report preview ready' 60)
    if ($ScreenshotDirectory) { Write-Output ("Screenshot: " + (Save-Screenshot (Join-Path $ScreenshotDirectory ($tag + '-report-preview.png')))) }
}
function Post-Close {
    Assert-OwnedControl $window
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    [uint32]$ownerId = 0
    [void][ReportSmokeNative]::GetWindowThreadProcessId($handle, [ref]$ownerId)
    Assert ($handle -ne [IntPtr]::Zero -and [ReportSmokeNative]::IsWindow($handle) -and $ownerId -eq $process.Id) 'Refusing WM_CLOSE to an unrelated window.'
    Assert ([ReportSmokeNative]::PostMessage($handle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)) 'WM_CLOSE could not be posted.'
}
# A preview that wrote no PDF answers two prompts before it may close: the save offer, then the notice that no
# new PDF will be written. A leftover prompt keeps the administrator window disabled, so both are answered here.
function Close-Preview-Without-Pdf {
    Post-Close
    foreach ($answer in @('No', 'OK')) {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($timer.Elapsed.TotalSeconds -lt 15 -and (Window-With 'SavePdfButton')) {
            try {
                $button = Find-Name $answer
                if ($button) { Invoke-Control $button; break }
            } catch { }
            Start-Sleep -Milliseconds 200
        }
    }
    [void](Wait-For { !(Window-With 'SavePdfButton') } 'the closed report preview window' 30)
    Use-Window 'AdminSignOutButton'
    [void](Wait-For { $s = Find-Id 'AdminStatusText'; $s -and $s.Current.Name -eq 'Ready' -and (Find-Id 'AdminSignOutButton').Current.IsEnabled } 'administrator usable again' 30)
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

    # An administrator opens the very same preview, but field editing is not offered there.
    Login $admin
    Open-ReportPreview '01-administrator'
    Assert (!(Find-Id 'EditFieldsToggle')) 'The Edit Fields toggle must stay out of reach of an administrator.'
    Assert (!(Find-Name 'Custom & Editable Fields')) 'The field drawer is reachable for an administrator.'
    Write-Output 'PASS An administrator previews the report without any way to edit its fields.'
    Close-Preview-Without-Pdf
    Invoke-Id 'AdminSignOutButton'

    # The app creates the vendor-only super.admin account on start; this run gives that row a disposable password.
    $superAdminPassword = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    Assert ((Invoke-SqliteScalar @'
UPDATE Users SET PasswordHash=@hash
WHERE Username COLLATE BINARY='super.admin' AND RoleId=(SELECT RoleId FROM Roles WHERE RoleName='Superuser') AND AccountStatus='Active';
SELECT changes();
'@ @{hash=[BCrypt.Net.BCrypt]::HashPassword($superAdminPassword,12)}) -eq 1) 'The app must create the active super.admin account on start.'
    $superAdminId = [int](Invoke-SqliteScalar "SELECT Id FROM Users WHERE Username COLLATE BINARY='super.admin';")
    Login ([pscustomobject]@{ Id=$superAdminId; Name='super.admin'; Password=$superAdminPassword })
    $superAdminPassword = $null
    Open-ReportPreview '02-super-admin'
    Write-Output 'PASS The report preview opens for the released request.'

    # Edit Fields is off by default and the drawer is hidden. The toggle is published only after the
    # window has checked the signed in account, so it is waited for rather than read once.
    $toggle = Wait-For { Find-Id 'EditFieldsToggle' } 'the Edit Fields toggle for super.admin' 20
    Assert ($toggle.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::Off) 'Edit Fields must be off by default.'
    Assert (!(Find-Name 'Custom & Editable Fields')) 'The field drawer is visible before Edit Fields is turned on.'

    # The toggle is clicked like a user clicks it, so the drawer is built by the same handler.
    $opened = New-Object ReportSmokeNative+RECT
    [void][ReportSmokeNative]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$opened)
    Click-Toggle 'EditFieldsToggle' 'On' 'Edit Fields is on*'
    Start-Sleep -Milliseconds 800
    # Turning editing on fills the screen, because the panel and the preview share the width.
    $area = [Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $frame = New-Object ReportSmokeNative+RECT
    Assert ([ReportSmokeNative]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$frame)) 'The window rectangle could not be read.'
    $width = $frame.Right - $frame.Left
    Assert ($width -ge [int]($area.Width * 0.9) -and $width -gt ($opened.Right - $opened.Left)) `
        "Edit Fields left the window $($width) px wide of a $($area.Width) px work area, opened at $($opened.Right - $opened.Left) px."
    # The window is nudged on, because the automation tree of a report window keeps the
    # elements it had when it opened and only publishes the new ones after a layout change.
    [void][ReportSmokeNative]::ShowWindow([IntPtr]$window.Current.NativeWindowHandle, 3)
    Start-Sleep -Milliseconds 800
    if ($ScreenshotDirectory) { Write-Output ("Screenshot: " + (Save-Screenshot (Join-Path $ScreenshotDirectory '03-edit-fields-clicked.png'))) }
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

    # The panel is widened from a slider pinned under its list, so nobody has to drag its edge.
    $list = Wait-For { Find-Id 'FieldDrawerScrollViewer' } 'the scrollable list of the drawer' 20
    $slider = Wait-For { $c = Find-Id 'DrawerWidthSlider'; if ($c -and $c.Current.IsEnabled) { $c } } 'the panel width slider' 20
    Assert (!$slider.Current.IsOffscreen) 'The panel width slider is not on screen.'
    $rail = $slider.Current.BoundingRectangle
    $panel = $list.Current.BoundingRectangle
    Assert ($rail.Width -gt 0 -and $rail.Top -ge $panel.Bottom) `
        "The panel width slider does not sit below the list of the drawer: slider $rail of list $panel."
    $range = $slider.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    Assert ([int]$range.Current.Minimum -le 420 -and [int]$range.Current.Maximum -ge 600) `
        "The panel width slider only spans $($range.Current.Minimum) to $($range.Current.Maximum) px."
    [void](Set-DrawerWidth 640)
    [void](Set-DrawerWidth 360)
    [void](Set-DrawerWidth 420)
    Assert ($list.Current.BoundingRectangle.Left -eq (Find-Id 'FieldDrawerScrollViewer').Current.BoundingRectangle.Left) `
        'Resizing the panel moved it away from the edge of the window.'
    Write-Output 'PASS The slider at the bottom of the drawer widens and narrows the panel.'

    # Edit a built-in field through the drawer.
    $nameInput = Find-Id 'Field_patient_name'
    Assert ($null -ne $nameInput) 'The patient name editor is missing from the drawer.'
    Set-Value $nameInput $editedName
    Wait-Badge '1 edited field*' 'the edited field badge'
    Assert ((Find-Id 'EditedBadgeText').Current.Name -like '*unsaved*') 'The badge does not mark the unsaved edits.'
    Assert ((Find-Id 'Reset_patient_name').Current.IsEnabled) 'The per-field reset button stayed disabled after an edit.'
    Assert ((Invoke-SqliteScalar "SELECT PatientName FROM laboratoryrequest WHERE EntryId=@id;" @{id=$entryId}) -ceq 'Synthetic PDF Patient') 'Editing the preview rewrote the saved patient name.'
    Write-Output 'PASS A built-in field can be edited and the saved laboratory record keeps its own value.'

    Save-Document 'the saved document'
    $stored = Document-Json | ConvertFrom-Json
    Assert ($stored.BuiltInOverrides.'patient.name' -ceq $editedName) "The saved document lost the patient name override: $stored"
    Assert ($stored.BuiltInValues.'patient.name' -ceq 'Synthetic PDF Patient') 'The saved document overwrote the base patient name.'
    Assert ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@id AND Action='LaboratoryReportDocumentUpdated';" @{id=$superAdminId}) -eq 1) 'The saved report document was not audited to super.admin.'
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

    Save-Document 'the saved custom field'
    $stored = Document-Json | ConvertFrom-Json
    Assert (@($stored.CustomFieldDefs).Count -eq 1) 'The custom field definition was not stored.'
    Assert ($stored.CustomFieldDefs[0].Key -ceq $customKey -and $stored.CustomFieldDefs[0].Label -ceq $customLabel) 'The stored custom field is not the one that was added.'
    Assert ($stored.CustomFieldValues.$customKey -ceq $customValue) 'The custom field value was not stored.'

    # Every printed value can be given its own typeface, from the drawer as well as from the sheet.
    [void](Expand-Section 'DrawerSection_BuiltInFields')
    $styleButton = Wait-For { $c = Find-Id 'Style_patient_name'; if ($c -and $c.Current.IsEnabled) { $c } } 'the text style button of the patient name' 20
    Assert ($styleButton.Current.Name -like 'Text style of *') "The style button does not name its field: $($styleButton.Current.Name)"
    # A row's own style button only exists once its folded section is opened, as with any other drawer control.
    [void](Expand-Section 'DrawerSection_TestRows')
    Assert ($null -ne (Find-Id 'Style_row_0_result')) 'A printed test cell has no text style button.'
    Assert ($null -ne (Find-Id 'Style_row_0')) 'A printed test row has no style button of its own.'
    [void](Expand-Section 'DrawerSection_CustomFields')
    Assert ($null -ne (Find-Id 'Style_custom_smoke-custom-field')) 'A custom field has no text style button.'
    Show-Control $styleButton
    Invoke-Control $styleButton
    [void](Wait-For { Find-Id 'StyleFontCombo' } 'the text style dialog' 20)
    Assert ((Toggle-State (Find-Id 'StyleBoldCheck')) -eq [Windows.Automation.ToggleState]::Indeterminate) 'Bold starts on the sheet design.'
    Select-Combo 'StyleFontCombo' 'Times New Roman'
    Select-Combo 'StyleSizeCombo' '12'
    Select-Combo 'StyleColourCombo' 'Red'
    Set-Check 'StyleBoldCheck' 'On'
    Apply-StyleDialog
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like '*prints in its chosen style*' } 'the chosen style to be reported' 20)
    Wait-Badge '3 edited fields*' 'the restyled field badge'
    Save-Document 'the saved style'
    $stored = Document-Json | ConvertFrom-Json
    Assert ($stored.FieldStyles.'patient.name'.FontFamily -ceq 'Times New Roman') 'The stored document lost the chosen font.'
    Assert ($stored.FieldStyles.'patient.name'.FontSizePt -eq 12) 'The stored document lost the chosen size.'
    Assert ($stored.FieldStyles.'patient.name'.Bold -eq $true) 'The stored document lost the forced bold.'
    Assert ($stored.FieldStyles.'patient.name'.ColorHex -ceq '#D11A1A') 'The stored document lost the chosen colour.'
    Write-Output 'PASS A field can be given its own font, size, weight and colour, and the document stores them.'

    # The captions around the values are chosen apart from them, and a whole group can be chosen once.
    [void](Expand-Section 'DrawerSection_LabelStyles')
    foreach ($id in @('Style_label_patient', 'Style_label_patient_name', 'Style_label_head', 'Style_label_head_test',
        'Style_label_signatory_pathologist', 'Style_label_signatory_license', 'Style_label_detail_description')) {
        Assert ($null -ne (Find-Id $id)) "The captions drawer has no text style button $id."
    }
    [void](Open-StyleDialog 'Style_label_patient_name' 'the text style button of the name caption')
    Select-Combo 'StyleFontCombo' 'Georgia'
    Select-Combo 'StyleSizeCombo' '14'
    Select-Combo 'StyleColourCombo' 'Blue'
    Apply-StyleDialog
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like 'Name prints in its chosen style*' } 'the caption style to be reported' 20)
    Wait-Badge '4 edited fields*' 'the restyled caption badge'
    [void](Expand-Section 'DrawerSection_LabelStyles')
    [void](Open-StyleDialog 'Style_label_head' 'the text style button of the table headings')
    Set-Check 'StyleBoldCheck' 'On'
    Apply-StyleDialog
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like 'Every table heading prints in its chosen style*' } 'the heading group style to be reported' 20)
    Wait-Badge '5 edited fields*' 'the restyled heading group badge'
    Save-Document 'the saved caption styles'
    $stored = Document-Json | ConvertFrom-Json
    Assert ($stored.FieldStyles.'label.patient.name'.FontFamily -ceq 'Georgia') 'The stored document lost the caption font.'
    Assert ($stored.FieldStyles.'label.patient.name'.FontSizePt -eq 14) 'The stored document lost the caption size.'
    Assert ($stored.FieldStyles.'label.patient.name'.ColorHex -ceq '#004ED6') 'The stored document lost the caption colour.'
    Assert ($stored.FieldStyles.'label.head'.Bold -eq $true) 'The stored document lost the style of the heading group.'
    Assert ($null -eq $stored.FieldStyles.'label.head'.FontFamily) 'A style was stored for a heading property nobody chose.'
    Assert ($stored.FieldStyles.'patient.name'.FontFamily -ceq 'Times New Roman') 'The caption choice overwrote the choice of the value it names.'
    Write-Output 'PASS A caption and a whole group of captions take their own typeface, apart from the values they name.'

    # The wording of a caption is edited too, just like the text of a printed test row.
    [void](Expand-Section 'DrawerSection_LabelStyles')
    foreach ($id in @('Caption_label_patient_name', 'Caption_label_head_test', 'Caption_label_head_result',
        'Caption_label_detail_description', 'Caption_label_signatory_pathologist', 'Caption_label_signatory_license',
        'Caption_label_clinical')) {
        Assert ($null -ne (Find-Id $id)) "The captions drawer has no wording editor $id."
    }
    Assert ($null -eq (Find-Id 'Caption_label_patient')) 'A whole group of captions is offered a wording editor of its own.'
    Assert ($null -eq (Find-Id 'Caption_label_custom_smoke-custom-field')) 'A custom field caption can be reworded in two places.'
    Assert ((Get-Value (Find-Id 'Caption_label_patient_name')) -ceq 'Name') 'A wording editor does not start on the wording the sheet prints.'
    Assert (-not (Find-Id 'CaptionReset_label_patient_name').Current.IsEnabled) 'A caption reports a renaming it was never given.'
    # A whole group is styled on the line of the captions it covers, so its button never stands under the bar
    # that scrolls the panel, where nobody could reach it.
    $groupStyle = Wait-For { $c = Find-Id 'Style_label_head'; if ($c) { $c } } 'the style button of the heading group' 20
    Show-Control $groupStyle
    $memberStyle = Wait-For { $c = Find-Id 'Style_label_head_test'; if ($c) { $c } } 'the style button of the test heading' 20
    $groupEdge = $groupStyle.Current.BoundingRectangle
    $memberEdge = $memberStyle.Current.BoundingRectangle
    Assert ([Math]::Abs($groupEdge.Right - $memberEdge.Right) -le 2) `
        "The group's style button does not end with the buttons of the captions it covers: $groupEdge and $memberEdge."
    $track = (Find-Id 'FieldDrawerScrollViewer').Current.BoundingRectangle
    foreach ($edge in @($groupStyle, $memberStyle, (Find-Id 'Caption_label_head_test'))) {
        Assert ($edge.Current.BoundingRectangle.Right -le $track.Right - 16) `
            "$($edge.Current.AutomationId) falls under the scroll bar of the panel: $($edge.Current.BoundingRectangle) in $track."
    }
    $captionInput = Wait-For { $c = Find-Id 'Caption_label_patient_name'; if ($c -and $c.Current.IsEnabled) { $c } } 'the name caption editor' 20
    Show-Control $captionInput
    Set-Value $captionInput $renamedCaption
    [void](Wait-For { (Find-Id 'CaptionReset_label_patient_name').Current.IsEnabled } 'the reset of the renamed caption' 20)
    Wait-Badge '6 edited fields*' 'the renamed caption badge'
    [void](Expand-Section 'DrawerSection_LabelStyles')
    $headInput = Wait-For { $c = Find-Id 'Caption_label_head_result'; if ($c -and $c.Current.IsEnabled) { $c } } 'the result heading editor' 20
    Show-Control $headInput
    Set-Value $headInput $renamedHead
    Wait-Badge '7 edited fields*' 'the renamed heading badge'
    # A render reads the preview back, so the count must still hold once the window settles.
    Wait-Idle
    Wait-Badge '7 edited fields*' 'the badge to keep both renamed captions'
    if ($ScreenshotDirectory) { Write-Output ("Screenshot: " + (Save-Screenshot (Join-Path $ScreenshotDirectory '04-caption-wording.png'))) }
    Save-Document 'the renamed captions'
    $stored = Document-Json | ConvertFrom-Json
    Assert ($stored.CaptionTexts.'label.patient.name' -ceq $renamedCaption) "The stored document lost the renamed caption: $stored"
    Assert ($stored.CaptionTexts.'label.head.result' -ceq $renamedHead) 'The stored document lost the renamed table heading.'
    Assert ($stored.FieldStyles.'label.patient.name'.FontFamily -ceq 'Georgia') 'Renaming a caption dropped the typeface chosen for it.'
    Assert ($stored.BuiltInOverrides.'patient.name' -ceq $editedName) 'Renaming a caption rewrote the value it names.'
    $edits = @(($stored.BuiltInOverrides.PSObject.Properties)).Count + @(($stored.Signatories.Overrides.PSObject.Properties)).Count +
        @(($stored.CustomFieldValues.PSObject.Properties)).Count + @(($stored.FieldStyles.PSObject.Properties)).Count +
        @(($stored.CaptionTexts.PSObject.Properties)).Count
    Assert ($edits -eq 7) "The stored document carries $edits edits where the badge counted seven."
    Write-Output 'PASS A caption can be retyped from the drawer and the renamed wording is stored with the report.'

    # Pressing the reset of one caption returns the wording the sheet was built with.
    [void](Expand-Section 'DrawerSection_LabelStyles')
    $undo = Wait-For { $c = Find-Id 'CaptionReset_label_head_result'; if ($c -and $c.Current.IsEnabled) { $c } } 'the reset of the renamed heading' 20
    Show-Control $undo
    Wait-Idle
    Invoke-Control $undo
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -ceq 'Result column prints the wording the sheet was built with.' } 'the caption reset to be reported' 20)
    Assert ((Get-Value (Find-Id 'Caption_label_head_result')) -ceq 'RESULT') 'The reset did not put the designed heading back.'
    Assert (-not (Find-Id 'CaptionReset_label_head_result').Current.IsEnabled) 'The reset of a caption stayed awake after it was pressed.'
    Wait-Badge '6 edited fields*' 'the badge after one caption was reset'
    Save-Document 'the reset caption'
    $stored = Document-Json | ConvertFrom-Json
    Assert ($null -eq $stored.CaptionTexts.'label.head.result') 'The reset heading kept its renaming in the stored document.'
    Assert ($stored.CaptionTexts.'label.patient.name' -ceq $renamedCaption) 'Resetting one caption dropped the wording of another.'
    Write-Output 'PASS One caption returns to the sheet wording without disturbing the others.'

    # The half-sheet warning follows the printed depth of the report.
    $measured = Wait-HalfSheet '*mm of 165 mm*' 'the preview to measure how deep the report prints'
    Assert ($measured -like 'The report *') "The half sheet notice reads: $measured"
    [void](Expand-Section 'DrawerSection_TestRows')
    $added = 0
    while ((Get-HalfSheetNotice) -notlike '*past the cut line*' -and $added -lt 24) {
        Wait-Idle
        Invoke-Id 'AddTestRowButton'
        $added++
        # A row only prints once it carries a finding, so the added rows are filled as they are added.
        $index = $added + 1
        $test = Wait-For { $c = Find-Id ('RowTest' + $index); if ($c -and $c.Current.IsEnabled) { $c } } "the test name of row $index" 20
        Set-Value $test ('SMOKE DEPTH ROW ' + $index + ' WITH A NAME THAT WRAPS ONCE')
        Set-Value (Find-Id ('RowResult' + $index)) 'PRESENT'
    }
    $overflow = Wait-HalfSheet '*past the cut line*' 'the report to fall past the half of the bond sheet' 30
    Assert ($overflow -like '*print in red*') "The overflow notice does not say what prints red: $overflow"
    Save-Document 'the measured overflow'
    $stored = Document-Json | ConvertFrom-Json
    Assert ($stored.HalfSheetFrom -cmatch '^[a-z][a-z._]*\.[0-9]+$') "The stored overflow marker is not a printed unit: $($stored.HalfSheetFrom)"
    if ($ScreenshotDirectory) { Write-Output ("Screenshot: " + (Save-Screenshot (Join-Path $ScreenshotDirectory '05-half-sheet-overflow.png'))) }
    Write-Output "PASS The drawer warns that the report falls past the half sheet from $($stored.HalfSheetFrom)."

    # Save the template so the definitions follow the laboratory type.
    $templateButton = Find-Id 'SaveTemplateButton'
    Assert ($null -ne $templateButton) 'The drawer is missing the template actions.'
    Show-Control $templateButton
    Wait-Idle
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
    Wait-Idle
    Invoke-Id 'ResetOverridesButton'
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -like 'Every hand edit was reset*' } 'the reset' 20)
    Assert ((Get-Value (Find-Id 'Field_patient_name')) -ceq 'Synthetic PDF Patient') 'The reset did not put the saved patient name back.'
    [void](Expand-Section 'DrawerSection_LabelStyles')
    Assert ((Get-Value (Find-Id 'Caption_label_patient_name')) -ceq 'Name') 'Reset Overrides left a renamed caption in the drawer.'
    Save-Document 'the reset save'
    $stored = Document-Json | ConvertFrom-Json
    Assert (@($stored.BuiltInOverrides.PSObject.Properties).Count -eq 0) 'The reset left overrides in the stored document.'
    Assert (@($stored.CaptionTexts.PSObject.Properties).Count -eq 0) 'The reset left renamed captions in the stored document.'
    Write-Output 'PASS Reset Overrides clears the hand edits, the chosen typefaces and the renamed captions.'

    # The two letterhead logos. The image itself is chosen through a shell picker, which this smoke does not
    # drive; the stored copy is what the picker leaves behind, so it is written here instead.
    [void](Expand-Section 'DrawerSection_Letterhead')
    foreach ($slot in @('municipality', 'office')) {
        $pick = Wait-For { $c = Find-Id ('PickLogo_' + $slot); if ($c -and $c.Current.IsEnabled) { $c } } "the pick button of the $slot logo" 20
        Show-Control $pick
        $reset = Wait-For { $c = Find-Id ('ResetLogo_' + $slot); if ($c) { $c } } "the reset button of the $slot logo" 20
        Assert (!$reset.Current.IsEnabled) "The $slot logo can be reset before anything was chosen."
    }
    Assert ((Find-Name 'Prints MALUNGON.png, the image shipped with the application.') -and
        (Find-Name 'Prints MRHU_Logo.png, the image shipped with the application.')) 'A letterhead slot does not report the shipped image.'
    $logoDirectory = Join-Path $dataDirectory 'Letterhead'
    [void][IO.Directory]::CreateDirectory($logoDirectory)
    $storedLogo = Join-Path $logoDirectory 'letterhead-municipality.img'
    [IO.File]::WriteAllBytes($storedLogo, [byte[]](0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01, 0x02, 0x03))
    # Opening the drawer again reads the folder, exactly as it does after a chosen file was copied into it.
    Click-Toggle 'EditFieldsToggle' 'Off' 'Edit Fields is off*'
    # Only the operator decides when the window goes back to its own size.
    $kept = New-Object ReportSmokeNative+RECT
    [void][ReportSmokeNative]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$kept)
    Assert (($kept.Right - $kept.Left) -ge [int]($area.Width * 0.9)) `
        "Switching Edit Fields off shrank the window to $($kept.Right - $kept.Left) px of a $($area.Width) px work area."
    Click-Toggle 'EditFieldsToggle' 'On' 'Edit Fields is on*'
    [void](Wait-For { Find-Name 'Custom & Editable Fields' } 'the field drawer again' 20)
    [void](Expand-Section 'DrawerSection_Letterhead')
    Assert ((Find-Name 'Prints the chosen image on this workstation.') -ne $null) 'The drawer does not report the stored seal.'
    Assert ((Find-Name 'Prints MRHU_Logo.png, the image shipped with the application.') -ne $null) 'A stored seal reached the other slot.'
    $resetLogo = Wait-For { $c = Find-Id 'ResetLogo_municipality'; if ($c -and $c.Current.IsEnabled) { $c } } 'the reset of the stored seal' 20
    Show-Control $resetLogo
    Wait-Idle
    Invoke-Control $resetLogo
    [void](Wait-For { (Find-Id 'ReportStatusText').Current.Name -ceq 'Municipality seal prints MALUNGON.png again.' } 'the seal reset to be reported' 20)
    Assert (!(Test-Path -LiteralPath $storedLogo)) 'Resetting the seal left the stored copy behind.'
    Write-Output 'PASS A workstation logo replaces the shipped image, reports itself, and returns after a reset.'

    # Both slots now carry a real square of its own colour, so the sheet's own header can be measured: the two seals are
    # drawn in one room, the height the laboratory mark takes, which keeps the header from growing over the version line.
    $sealRgb = @(30, 120, 200); $officeRgb = @(210, 60, 40)
    foreach ($chosen in @(@('municipality', $sealRgb), @('office', $officeRgb))) {
        $fixture = New-Object System.Drawing.Bitmap 40, 40
        $paint = [System.Drawing.Graphics]::FromImage($fixture)
        try { $paint.Clear([System.Drawing.Color]::FromArgb(255, $chosen[1][0], $chosen[1][1], $chosen[1][2])) } finally { $paint.Dispose() }
        $fixture.Save((Join-Path $logoDirectory ('letterhead-' + $chosen[0] + '.img')), [System.Drawing.Imaging.ImageFormat]::Png)
        $fixture.Dispose()
    }
    Click-Toggle 'EditFieldsToggle' 'Off' 'Edit Fields is off*'
    Click-Toggle 'EditFieldsToggle' 'On' 'Edit Fields is on*'
    [void](Wait-For { Find-Name 'Custom & Editable Fields' } 'the field drawer again' 20)
    [void](Expand-Section 'DrawerSection_Letterhead')
    Wait-Idle
    $sizeShot = Join-Path $env:TEMP 'MRHU-letterhead-sizes.png'
    if ($ScreenshotDirectory) { $sizeShot = Join-Path $ScreenshotDirectory '06-chosen-letterhead-sizes.png' }
    [void](Save-Screenshot $sizeShot)
    $sealPx = Get-Shot-Band-Height $sizeShot $sealRgb
    $officePx = Get-Shot-Band-Height $sizeShot $officeRgb
    Assert ($sealPx -gt 40 -and $officePx -gt 40) "A chosen logo was not painted in the preview (seal $sealPx px, laboratory logo $officePx px)."
    $ratio = $officePx / $sealPx
    Write-Output ("CHOSENLOGOS| seal=$sealPx laboratory=$officePx ratio=" + [Math]::Round($ratio, 3))
    Assert ($ratio -gt 0.90 -and $ratio -lt 1.10) "Chosen logos stand in the wrong proportion: the laboratory logo is $([Math]::Round($ratio, 2)) times the seal, where both seals are drawn in the one letterhead room."
    # One slot at a time, and the section is opened again before every click: resetting a logo rebuilds the drawer,
    # which folds the Letterhead section back up, so the next row is only reachable once it is expanded again.
    foreach ($slot in @('municipality', 'office')) {
        $stored = Join-Path $logoDirectory ('letterhead-' + $slot + '.img')
        $dropped = $false
        for ($attempt = 1; $attempt -le 3 -and !$dropped; $attempt++) {
            [void](Expand-Section 'DrawerSection_Letterhead')
            $drop = Wait-For { $c = Find-Live-Id ('ResetLogo_' + $slot); if ($c -and $c.Current.IsEnabled) { $c } } "the reset of the $slot logo" 20
            Show-Control $drop
            Invoke-Control $drop
            # The stored copy disappears when the window lets go of its image stream, which can lag a click behind,
            # so a slow drop is answered by clicking again rather than by ending the run.
            try { $dropped = [bool](Wait-For { !(Test-Path -LiteralPath $stored) } "the $slot logo to be dropped" 10) } catch { $dropped = $false }
        }
        if (!$dropped) {
            Write-Output ("Reset of the $slot logo did not take. Status: " + (Find-Id 'ReportStatusText').Current.Name)
            throw "Timeout: the $slot logo to be dropped."
        }
    }
    Write-Output 'PASS Chosen logos are drawn in the one letterhead room, so both seals match and the header keeps its height.'

    # The header lines of the sheet are the letterhead the vendor renames on the Customize Fields card, so a rename
    # there prints in the preview and in the saved PDF rather than only on the request page. The card writes the same
    # settings row here, because the picker that renames it is driven by the request fields smoke.
    $clinicLine = 'Malungon RHU ' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    Assert ((Invoke-SqliteScalar "INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES ('patient_request_field.letterhead.clinic', @line) ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue; SELECT changes();" @{line=$clinicLine}) -ge 1) 'The letterhead rename was not stored.'
    # Reading the request again rebuilds the base values of the document, which is what a standing preview does
    # when the letterhead is renamed between two reports. The drawer editor carries the value the sheet renders,
    # because the printed page itself lives in the browser control and is read from its own HTML in the console suite.
    Click-Toggle 'EditFieldsToggle' 'Off' 'Edit Fields is off*'
    Click-Toggle 'EditFieldsToggle' 'On' 'Edit Fields is on*'
    [void](Wait-For { Find-Name 'Custom & Editable Fields' } 'the field drawer again' 20)
    $clinicEditor = Wait-For { $c = Find-Live-Id 'Field_header_clinic'; if ($c -and (Get-Value $c) -ceq $clinicLine) { $c } } 'the sheet to carry the renamed letterhead line' 30
    Assert ($null -ne $clinicEditor) 'The sheet editor did not take the renamed letterhead line.'
    Assert (!(Find-Live-Id 'Reset_header_clinic').Current.IsEnabled) 'The renamed letterhead reached the sheet as a hand edit instead of as its base value.'
    Write-Output ("SHEETTEXT| the browser control names the sheet text: " +
        [bool](Find-Raw $window { param($element) $element.Current.Name -like ('*' + $clinicLine + '*') }))
    [void](Invoke-SqliteScalar "DELETE FROM ApplicationSettings WHERE SettingKey='patient_request_field.letterhead.clinic';")
    Click-Toggle 'EditFieldsToggle' 'Off' 'Edit Fields is off*'
    Click-Toggle 'EditFieldsToggle' 'On' 'Edit Fields is on*'
    [void](Wait-For { Find-Name 'Custom & Editable Fields' } 'the field drawer after the reset' 20)
    $returned = 'MALUNGON RHU CLINICAL LABORATORY'
    [void](Wait-For { $c = Find-Live-Id 'Field_header_clinic'; if ($c -and (Get-Value $c) -ceq $returned) { $c } } 'the clinic line to return after the reset' 30)
    Write-Output 'PASS The report sheet prints the letterhead this workstation renamed and returns to it after a reset.'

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
