param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$AppPath
)

# Proves the trailing segment of a generated Patient ID is alphanumeric rather than digits only. A GRAM STAIN counter
# is seeded below a seven-digit serial, so the entry page must preview, assign, store and list a scrambled Base36
# identifier for that serial.
$ErrorActionPreference = 'Stop'
if (!$AppPath) { $AppPath = Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe' }
$AppPath = [IO.Path]::GetFullPath($AppPath)
if (!(Test-Path -LiteralPath $AppPath -PathType Leaf)) { throw 'Build the requested app before running this smoke test.' }
if (!(Test-Path -LiteralPath $OutputDirectory -PathType Container)) { throw 'Output directory must exist.' }
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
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
if (!('PatientIdNative' -as [type])) {
    Add-Type -TypeDefinition @'
public static class PatientIdNative {
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, System.UIntPtr extra);
}
'@
}

$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$runDirectory = Join-Path $OutputDirectory ([Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($runDirectory)
$dataDirectory = Join-Path $runDirectory 'database'
$process = $window = $null

# The identifier under test: the GRAM STAIN counter is seeded below a seven-digit serial, so the entry page must
# preview, assign, store and list a scrambled Base36 segment that mixes letters with digits and is never the
# plain serial number. The segment text itself depends on the database key, so it is read from the app, not predicted.
$seededSerial = 66136161L
$patientIdPattern = '^MRHU-LABGRAM-[0-9A-Z]{6,}$'
$sequentialSpellings = @('1Z2A32', '1Z2A33', ('{0:D8}' -f ($seededSerial + 1)), ('{0:D8}' -f ($seededSerial + 2)))

function Assert([bool]$ok, [string]$message) { if (!$ok) { throw $message } }
function Wait-For([scriptblock]$condition, [string]$description, [int]$seconds = 30) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Find-Id($id, $parent = $window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Find-Name($name, $parent = $window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function Find-Texts {
    $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
}
function Use-Window($id) {
    $script:window = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))
        foreach ($candidate in $windows) { if (Find-Id $id $candidate) { return $candidate } }
    } "own window containing $id" 60
}
function Show-RequestForm([string]$probeId) {
    # The landing dashboard load can still hold the page lock when the first tab press arrives, and a press on a
    # locked tab is a silent no-op, so keep pressing until the form control is actually published.
    try {
        [void](Wait-For {
            if (Find-Id $probeId) { return $true }
            try { (Find-Id 'RequestEntryTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() } catch { }
            Start-Sleep -Milliseconds 400
            return $false
        } ('request form forward holding ' + $probeId))
    } catch {
        # A tab press can land on a locked page and the form controls can stay unpublished, so report what the
        # window does show before the failure travels on.
        $tab = Find-Id 'RequestEntryTab'
        $state = 'unreadable'
        if ($tab) { try { $state = $tab.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState } catch { } }
        Write-Output ('DUMP tab enabled=' + ($null -ne $tab -and $tab.Current.IsEnabled) + ' state=' + $state)
        Write-Output ('DUMP form present=' + ($null -ne (Find-Id 'FormScrollViewer')))
        $ids = @($window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition) |
            ForEach-Object { $_.Current.AutomationId } | Where-Object { $_ })
        Write-Output ('DUMP control ids: ' + ($ids -join ' | '))
        $walker = [Windows.Automation.TreeWalker]::RawViewWalker
        $stack = New-Object System.Collections.Generic.Stack[Windows.Automation.AutomationElement]
        $push = { param($node) while ($node) { $stack.Push($node); $node = $walker.GetNextSibling($node) } }
        & $push $walker.GetFirstChild($window)
        $raw = @()
        while ($stack.Count) {
            $node = $stack.Pop()
            if ($node.Current.AutomationId) { $raw += $node.Current.AutomationId }
            & $push $walker.GetFirstChild($node)
        }
        Write-Output ('DUMP raw ids: ' + (($raw | Select-Object -Unique) -join ' | '))
        throw
    }
}
function Try-Focus($element) {
    if (!$element) { return $false }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 5) {
        try { $element.SetFocus(); return $true } catch { Start-Sleep -Milliseconds 200 }
    }
    $false
}
function Focus-Control($control) {
    # WinUI refuses UIA SetFocus while another process holds the foreground lock, so activate this window natively.
    [void](Try-Focus $window)
    [void][PatientIdNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    $form = Find-Id 'FormScrollViewer'
    if ($control.Current.IsOffscreen -and $form) {
        $outside = Find-Id 'SignOutButton'
        if (Try-Focus $outside) { [void](Wait-For { $outside.Current.HasKeyboardFocus } 'focus outside the scrolling form' 15) }
        $scroll = $form.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) {
            $across = [double]$scroll.Current.HorizontalScrollPercent
            for ($pass = 1; $pass -le 3 -and $control.Current.IsOffscreen; $pass++) {
                for ($percent = 0; $percent -le 100; $percent += 4) {
                    try { $scroll.SetScrollPercent($across, $percent) } catch { continue }
                    [void][PatientIdNative]::DwmFlush()
                    if (!$control.Current.IsOffscreen) { break }
                }
            }
        }
    }
    [void](Wait-For { !$control.Current.IsOffscreen } ('control scrolled into view: ' + $control.Current.AutomationId) 15)
    [void](Try-Focus $control)
}
function Value-Pattern($control) {
    Assert ($null -ne $control) 'Required value control is missing.'
    if ($control.Current.ControlType -eq [Windows.Automation.ControlType]::ComboBox) {
        $edit = $control.FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
        Assert ($null -ne $edit) 'Editable combo has no inner Edit.'
        return $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    }
    $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
}
function Read-Value($control) { (Value-Pattern $control).Current.Value }
function Write-Value($control, [string]$value) {
    Focus-Control $control
    try { (Value-Pattern $control).SetValue($value) }
    catch { throw ('Cannot set ' + $control.Current.AutomationId + ': ' + $_.Exception.Message) }
    $seen = ''
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 15) {
        $seen = (Value-Pattern $control).Current.Value
        if ($seen -ceq $value) { return }
        Start-Sleep -Milliseconds 120
    }
    throw ('Cannot hold ' + $value + ' in ' + $control.Current.AutomationId + ', which reads: ' + $seen)
}
function Write-Prefix($control, [string]$value) {
    # A town typed into the municipality box is completed against the list on offer, so only what was typed is owed by
    # the write itself; the completion is asserted afterwards from the field.
    Focus-Control $control
    try { (Value-Pattern $control).SetValue($value) }
    catch { throw ('Cannot set ' + $control.Current.AutomationId + ': ' + $_.Exception.Message) }
    $seen = ''
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 15) {
        $seen = (Value-Pattern $control).Current.Value
        if ($seen.StartsWith($value, [StringComparison]::Ordinal)) { return $seen }
        Start-Sleep -Milliseconds 120
    }
    throw ('Cannot hold ' + $value + ' in ' + $control.Current.AutomationId + ', which reads: ' + $seen)
}
function Invoke-Control($control) { $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Invoke-Id($id) { Invoke-Control (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id") }
function Invoke-Name($name) { Invoke-Control (Wait-For { $c = Find-Name $name; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $name") }
function Check-Lab($code, [bool]$checked) {
    $toggle = (Wait-For { Find-Id "LaboratoryCode_$code" } "laboratory selector $code").GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $state = if ($checked) { [Windows.Automation.ToggleState]::On } else { [Windows.Automation.ToggleState]::Off }
    if ($toggle.Current.ToggleState -ne $state) { $toggle.Toggle() }
    [void](Wait-For { $toggle.Current.ToggleState -eq $state } 'laboratory selection' 15)
    if ($checked) { Expect-ReceivedDetails ('select ' + $code) }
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
function Wait-Lab($code) {
    [void](Wait-For { $c = Find-Id 'LaboratorySectionTitle'; $c -and $c.Current.Name.EndsWith($code) } "active laboratory $code" 20)
}
function Select-Combo($id, $name, [switch]$Verify, [switch]$Retried) {
    $combo = Wait-For { Find-Id $id } "combo loaded: $id"
    Focus-Control $combo
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $item = Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)))
    } "selectable option $name in $id" 15
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { $expand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed } 'combo closed' 15)
    if (!$Verify.IsPresent) { return }
    # Asked for by the address boxes, whose names a dropdown closed earlier still publishes as hidden containers, so an
    # exact name can select an entry nobody meant. Believed only when the box reads back the choice; typed if not.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 5) {
        if ((Read-Combo-Text $id) -ceq $name) { return }
        Start-Sleep -Milliseconds 150
    }
    Write-Output ('RETRY| ' + $id + ' read ' + (Read-Combo-Text $id) + ' instead of ' + $name)
    # The miss is the hidden container rather than the page, so the row is taken again from a dropdown realized fresh.
    if (!$Retried.IsPresent) { Select-Combo $id $name -Verify -Retried; return }
    # Still missed in a box that can be typed is settled at the keyboard, which is how an operator leaves it anyway.
    $edit = $combo.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
    if (!$edit) { throw ('Cannot choose ' + $name + ' in ' + $id + ', which reads: ' + (Read-Combo-Text $id)) }
    Write-Value $combo $name
    Press-Key 0x09
    [void](Wait-For { (Read-Combo-Text $id) -ceq $name } ('typing ' + $name + ' into ' + $id) 15)
}
function Open-Combo($id) {
    $combo = Wait-For { Find-Id $id } "combo loaded: $id"
    Focus-Control $combo
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    [void](Wait-For { $expand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded } "opened $id" 15)
    $expand
}
function Get-Options {
    # Every entry the dropdowns publish right now, including the offscreen ones a virtualized list still reports by name,
    # so narrowing is judged on the whole list rather than on which few rows the screen happens to realize.
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)
    try { return @($window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition) | ForEach-Object { [string]$_.Current.Name }) }
    catch { return @() }
}
function Get-Visible-Options {
    # Only the rows an open dropdown draws on screen. A dropdown that closed keeps its former entries published but
    # hidden, so the hidden ones describe the list the control no longer has.
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)
    try { return @($window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition) |
        Where-Object { !$_.Current.IsOffscreen -and $_.Current.Name } | ForEach-Object { [string]$_.Current.Name }) }
    catch { return @() }
}
function Show-Options([string]$label) {
    # Print every entry the window publishes, with a tilde on the ones the screen hides, so a failed expectation says
    # whether the app left the list alone or a dropdown closed earlier kept its entries behind in the tree.
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)
    $marked = @()
    try {
        $marked = @($window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition) | ForEach-Object {
            $_.Current.Name + $(if ($_.Current.IsOffscreen) { '~' } else { '' })
        })
    } catch { $marked = @('(tree still settling)') }
    Write-Output ('OPTS| ' + $label + ' [' + $marked.Count + '] ' + ($marked -join ' | '))
}
function Press-Key([byte]$key) {
    # The arrow keys drive the dropdown the way the operator's keyboard does, which is what answers for a list whose
    # stale entries a dropdown closed earlier still leaves published in the automation tree.
    [PatientIdNative]::keybd_event($key, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 90
    [PatientIdNative]::keybd_event($key, 0, 2, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 200
}
function Press-Up { Press-Key 0x26 }
function Clear-Combo($id) {
    # Emptied at the edit first: holding Backspace needs the caret inside the text box, which the dropdown that was
    # used a moment ago does not leave it in. Whichever way the text goes, it goes while the selection is still under
    # it, which is the only moment the page can see the deletion rather than the box answering with its own entry.
    $combo = Wait-For { Find-Id $id } "combo to clear: $id"
    Focus-Control $combo
    try { (Value-Pattern $combo).SetValue('') } catch { }
    Start-Sleep -Milliseconds 400
    if ((Read-Combo-Text $id).Length -eq 0) { return }
    $length = [Math]::Max(1, (Read-Combo-Text $id).Length)
    Press-Key 0x23
    for ($step = 0; $step -lt ($length + 3); $step++) { Press-Key 0x08 }
    [void](Wait-For { (Read-Combo-Text $id).Length -eq 0 } ("clearing $id left text behind; barangay=" +
        (Read-Combo-Text 'BarangayInput') + ' municipality=' + (Read-Combo-Text 'MunicipalityInput')) 15)
}
function Type-Into($id, [string]$text) {
    # Written at the keyboard and left with TAB, which is the only way to learn what a typeable box keeps of a name it
    # was never offered: automation sets a value the box has no reason to answer for, so it never has to hold on to it.
    Assert ($text -notmatch '[+^%~(){}\[\]]') 'Type-Into requires literal smoke text.'
    $combo = Wait-For { Find-Id $id } "combo to type in: $id"
    Focus-Control $combo
    $edit = $combo.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::Edit))
    Assert ($null -ne $edit) ("editable combo has no inner Edit: $id")
    [void](Try-Focus $edit)
    [void](Wait-For { $edit.Current.HasKeyboardFocus } ("inner Edit has the keyboard: $id") 15)
    Assert ([PatientIdNative]::GetForegroundWindow() -eq [IntPtr]$window.Current.NativeWindowHandle) 'Refusing SendKeys with another window in the foreground.'
    [System.Windows.Forms.SendKeys]::SendWait('^a' + $text + '{TAB}')
    Start-Sleep -Milliseconds 600
}
function Select-First-Option($id) {
    $combo = Wait-For { Find-Id $id } "combo loaded: $id"
    Focus-Control $combo
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $chosen = Wait-For {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)
        $items = @($window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition) |
            Where-Object { $_.Current.Name -and !$_.Current.IsOffscreen })
        # Popup entries realized after the window opened can be missing from the control view, so take the raw view.
        if ($items.Count -le 1) {
            $walker = [Windows.Automation.TreeWalker]::RawViewWalker
            $stack = New-Object System.Collections.Generic.Stack[Windows.Automation.AutomationElement]
            $push = { param($node) while ($node) { $stack.Push($node); $node = $walker.GetNextSibling($node) } }
            & $push $walker.GetFirstChild($window)
            $items = @()
            while ($stack.Count) {
                $node = $stack.Pop()
                if ($node.Current.IsSelectionItemPatternAvailable -and $node.Current.Name) { $items += $node }
                & $push $walker.GetFirstChild($node)
            }
        }
        if ($items.Count -gt 1) { $items[0] }
    } "first option in $id" 15
    $name = $chosen.Current.Name
    $chosen.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { $expand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed } 'combo closed' 15)
    $name
}
function Result-Rows {
    # WinUI omits layout containers from UIA, so each TEST editor begins the next row in template order.
    $condition = [Windows.Automation.OrCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'TestInput'),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'ResultChoiceInput'),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'ResultInput')))
    $rows = @()
    $row = $null
    foreach ($control in $window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
        if ($control.Current.AutomationId -eq 'TestInput') {
            if ($row) { $rows += [pscustomobject]$row }
            $row = [ordered]@{ Test = $control; Result = $null }
        } elseif ($row -and !$row.Result) {
            $row.Result = $control
        }
    }
    if ($row) { $rows += [pscustomobject]$row }
    $rows
}
function Select-Row($listId, $text) {
    $item = Wait-For { Find-Name $text (Find-Id $listId) } "row $text" 20
    $pattern = $null
    while ($item -and !$item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
        $item = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item)
    }
    if (!$pattern) { throw "No selectable row: $text" }
    $pattern.Select()
}
function Read-AllTexts {
    # A ContentDialog can publish its body only in the UIA raw view, so read both views.
    $found = New-Object System.Collections.Generic.List[string]
    foreach ($text in @(Find-Texts)) { if ($text.Current.Name) { [void]$found.Add($text.Current.Name) } }
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $stack = New-Object System.Collections.Generic.Stack[Windows.Automation.AutomationElement]
    $push = { param($node) while ($node) { $stack.Push($node); $node = $walker.GetNextSibling($node) } }
    & $push $walker.GetFirstChild($window)
    while ($stack.Count) {
        $node = $stack.Pop()
        if ($node.Current.ControlType -eq [Windows.Automation.ControlType]::Text -and $node.Current.Name) { [void]$found.Add($node.Current.Name) }
        & $push $walker.GetFirstChild($node)
    }
    , @($found | Select-Object -Unique)
}
function Button($name) {
    $found = @($window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)) |
        Where-Object { $_.Current.Name -ceq $name -and $_.Current.IsEnabled })
    if ($found) { return ,$found }
    # A dialog published after the window opened can be absent from the control view, so fall back to the raw view.
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $stack = New-Object System.Collections.Generic.Stack[Windows.Automation.AutomationElement]
    $push = { param($node) while ($node) { $stack.Push($node); $node = $walker.GetNextSibling($node) } }
    & $push $walker.GetFirstChild($window)
    while ($stack.Count) {
        $node = $stack.Pop()
        if ($node.Current.ControlType -eq [Windows.Automation.ControlType]::Button -and $node.Current.Name -ceq $name -and $node.Current.IsEnabled) { return ,$node }
        & $push $walker.GetFirstChild($node)
    }
    , @()
}
function Visible-Buttons {
    $names = New-Object System.Collections.Generic.List[string]
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $stack = New-Object System.Collections.Generic.Stack[Windows.Automation.AutomationElement]
    $push = { param($node) while ($node) { $stack.Push($node); $node = $walker.GetNextSibling($node) } }
    & $push $walker.GetFirstChild($window)
    while ($stack.Count) {
        $node = $stack.Pop()
        if ($node.Current.ControlType -eq [Windows.Automation.ControlType]::Button -and $node.Current.IsEnabled -and $node.Current.Name) { [void]$names.Add($node.Current.Name) }
        & $push $walker.GetFirstChild($node)
    }
    , @($names | Select-Object -Unique)
}
function Find-Window-Text([string]$pattern) {
    # Read-AllTexts hands back one array for the page, so a plain Where-Object would test that array as a single line
    # and report the page's first label as what matched. The lines are taken apart before one is quoted.
    $lines = @()
    foreach ($group in Read-AllTexts) { $lines += [string[]]$group }
    @($lines | Where-Object { $_ -clike ('*' + $pattern + '*') })
}
function Read-Combo-Text($id) {
    # Mirrors the product's ComboText, with one distinction the page need not make: a combo that cannot be typed into
    # still answers the value pattern with text another box left behind, so typed text is only asked of a box that
    # reports itself typeable. The product reads its own Text property, which stays empty in that box.
    $combo = Find-Id $id
    if (!$combo) { return '' }
    $typed = ''
    if ($combo.Current.IsValuePatternAvailable) {
        $boxValue = $combo.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        if (!$boxValue.Current.IsReadOnly) {
            $edit = $combo.FindFirst([Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
            if ($edit) { $typed = ([string]$edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value).Trim() }
        }
    }
    $selection = $combo.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
    if ($typed) { return $typed }
    if ($selection.Count) { return ([string]$selection[0].Current.Name).Trim() }
    ''
}
function Read-SettledTown([string]$expected) {
    # Choosing a barangay rebuilds the town list behind the box, so the town text reads empty for a moment; the value
    # is judged once it has settled.
    $seen = ''
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 15) {
        $seen = Read-Combo-Text 'MunicipalityInput'
        if ($seen -ceq $expected) { return $seen }
        Start-Sleep -Milliseconds 150
    }
    $seen
}
function Read-Field($id) {
    $control = Find-Id $id
    if (!$control) { return '(absent)' }
    if ($control.Current.ControlType -eq [Windows.Automation.ControlType]::ComboBox) {
        $selection = $control.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
        if ($selection.Count) { return $selection[0].Current.Name }
        return '(nothing selected)'
    }
    try { return (Read-Value $control) } catch { return $control.Current.Name }
}
function Dump-State {
    foreach ($id in 'PatientFirstNameInput','PatientMiddleNameInput','PatientLastNameInput','PatientAddressInput','BarangayInput',
                    'MunicipalityInput','PhysicianIdInput','SexInput','CivilStatusInput','SpecimenTypeInput','DateOfBirthInput') {
        Write-Output ('FIELD| ' + $id + ' = ' + (Read-Field $id))
    }
    foreach ($row in @(Result-Rows)) {
        $test = try { Read-Value $row.Test } catch { '(unreadable)' }
        $result = if ($row.Result) { try { Read-Value $row.Result } catch { '(unreadable)' } } else { '(no result control)' }
        Write-Output ('ROW| ' + $test + ' = ' + $result)
    }
}

try {
    $appName = [IO.Path]::GetFileNameWithoutExtension($AppPath)
    if (Get-Process -Name $appName -ErrorAction SilentlyContinue) {
        throw "Another $appName instance is running and already holds the single-instance lease. Close it before running this smoke test."
    }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $password = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    $hash = [BCrypt.Net.BCrypt]::HashPassword($password, 12)
    $username = 'alnumfixture_' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $accountId = [int](Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus,PrcLicenseNumber)
SELECT @name,'Alphanumeric','Verification',@email,@hash,RoleId,'Active','1234567' FROM Roles
WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' RETURNING Id;
'@ @{name=$username; email=($username + '@example.invalid'); hash=$hash})
    Assert ($accountId -gt 0) 'The laboratory fixture account was not created.'
    $seeded = [int](Invoke-SqliteScalar @'
INSERT INTO LaboratoryRequestSerial (LaboratoryCode, CreatedByUserId, LastSerial)
VALUES ('LABGRAM', @id, @serial) RETURNING LastSerial;
'@ @{id=$accountId; serial=$seededSerial})
    Assert ($seeded -eq $seededSerial) 'The GRAM STAIN counter was not seeded.'
    Write-Output "FIXTURE_USER=$username"

    $process = Start-Process -FilePath $AppPath -PassThru
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'login ready' 60)
    Write-Value (Find-Id 'UsernameInput') $username
    $show = (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($show.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $show.Toggle() }
    Write-Value (Find-Id 'PasswordRevealInput') $password
    $captcha = @(Find-Texts | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Assert ($captcha.Length -gt 0) 'The login captcha was not found.'
    Write-Value (Find-Id 'CaptchaInput') $captcha
    Invoke-Id 'LoginButton'
    Use-Window 'SignOutButton'
    [void](Wait-For { (Find-Id 'SignOutButton').Current.IsEnabled } 'laboratory entry ready' 60)
    # The entry page opens on its Laboratory Dashboard now, so bring the request form forward for the fixture.
    Show-RequestForm 'SubmitEntryButton'
    Use-Window 'SubmitEntryButton'

    Check-Lab 'LABGRAM' $true
    Wait-Lab 'LABGRAM'
    $preview = Wait-For { $text = Read-Value (Find-Id 'PatientIdInput'); if ($text -cmatch $patientIdPattern) { $text } } 'scrambled Base36 Patient ID preview' 25
    Assert ((Find-Id 'PatientIdInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.IsReadOnly) 'The generated Patient ID must stay read-only.'
    Assert ($preview.Split('-')[-1] -cmatch '[A-Z]') "The trailing segment carries no letters: $preview"
    Assert ($sequentialSpellings -notcontains $preview.Split('-')[-1]) "The trailing segment still reads as a sequential counter value: $preview"
    Write-Output "PASS the laboratory entry page previews the alphanumeric Patient ID $preview."

    Write-Value (Find-Id 'PatientFirstNameInput') 'Alphanumeric'
    Write-Value (Find-Id 'PatientLastNameInput') 'Verification'
    # The two dropdowns answer for each other: a town leaves only its barangays, a barangay leaves only its town.
    $glan = 'Glan, Sarangani Province 9517'
    $maitum = 'Maitum, Sarangani Province 9515'
    $malungon = 'Malungon, Sarangani Province 9503'
    $alabel = 'Alabel, Sarangani Province 9501'
    $expand = Open-Combo 'MunicipalityInput'
    Show-Options 'municipality at the start'
    [void](Wait-For { $o = Get-Options; if (($o -contains $glan) -and ($o -contains $malungon) -and ($o -contains $alabel)) { $true } } 'The municipality dropdown no longer offers the province with its zip codes.' 15)
    $expand.Collapse()
    Select-Combo 'MunicipalityInput' $glan
    $expand = Open-Combo 'BarangayInput'
    Show-Options 'barangay under Glan'
    [void](Wait-For { $o = Get-Options; if (($o -contains 'Rio del Pilar') -and !($o -contains 'Upper Mainit')) { $true } } 'Choosing Glan did not leave only Glan barangays to pick from.' 15)
    $expand.Collapse()
    Select-Combo 'BarangayInput' 'Poblacion'
    $townAfterPoblacion = Read-SettledTown $glan
    Assert ($townAfterPoblacion -ceq $glan) 'A shared barangay moved the entry away from the town already chosen.'
    # Glan sits last among the seven towns, so stepping up can only leave it while the other towns are still on offer.
    Focus-Control (Find-Id 'MunicipalityInput')
    Press-Up
    Press-Up
    Show-Options 'municipality after Poblacion'
    Assert ((Read-Combo-Text 'MunicipalityInput') -ceq $glan) 'Picking a barangay did not narrow the municipality to its own town.'
    Write-Output ('PASS a barangay narrows the municipality to its town and a municipality narrows the barangays: ' + (Read-Combo-Text 'BarangayInput') + ', ' + (Read-Combo-Text 'MunicipalityInput'))
    # A bare typed town is completed with the province and its zip code, and a barangay of another town is refused.
    $townBox = Wait-For { $c = Find-Id 'MunicipalityInput'; if ($c) { $c } } 'municipality combo for typing' 20
    [void](Write-Prefix $townBox 'Maitum')
    Focus-Control (Find-Id 'PatientFirstNameInput')
    $typed = Read-Combo-Text 'MunicipalityInput'
    # Read from the element already waited for: a combo is briefly between peers as focus leaves it, and a fresh lookup
    # taken at that moment hands back nothing to read a value from.
    Write-Output ('TOWN| edit=' + (Read-Value $townBox) + ' selected=' + (Read-Field 'MunicipalityInput') + ' text=' + $typed)
    Assert ($typed -ceq $maitum) ('A typed town was not completed with its province and zip code, it reads: ' + $typed)
    $expand = Open-Combo 'BarangayInput'
    Show-Options 'barangay under Maitum'
    [void](Wait-For { $o = Get-Options; if ($o -contains 'Old Poblacion') { $true } } 'Typing Maitum did not offer the barangays of that town.' 15)
    $expand.Collapse()
    Invoke-Id 'SubmitEntryButton'
    $refused = Wait-For { @(Read-AllTexts | Where-Object { $_ -clike '*is not a barangay of*' } | Select-Object -First 1) } 'mismatched barangay refusal' 30
    Write-Output ('REFUSED| ' + (([string]$refused[0]) -replace "`r|`n", ' / '))
    Invoke-Name 'OK'
    [void](Wait-For { !(Find-Name 'Check Entry') } 'refusal dismissed' 20)
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE LaboratoryCode=@code;' @{code='LABGRAM'}) -eq 0) 'A mismatched barangay persisted a laboratory request.'
    Select-Combo 'BarangayInput' 'Old Poblacion' -Verify
    $townAfter = Read-SettledTown $maitum
    Assert ($townAfter -ceq $maitum) ('A barangay of the chosen town moved the municipality to: ' + $townAfter + ' with barangay ' + (Read-Combo-Text 'BarangayInput'))
    Assert ((Read-Combo-Text 'BarangayInput') -ceq 'Old Poblacion') ('The barangay of the chosen town was not selected, it reads: ' + (Read-Combo-Text 'BarangayInput'))
    Write-Output 'PASS a typed town keeps its province and zip code and a barangay of another town is refused without saving.'
    # Typed by hand, because this is the moment the field used to lose the name: as the caret leaves, the box answers
    # with its own entry, and a barangay the province catalog never held has no entry to answer with.
    $freeBarangay = 'Smoke Free Barangay'
    Type-Into 'BarangayInput' $freeBarangay
    # Judged on the box rather than its inner edit: the combo answers the value pattern with the text the page holds,
    # which is what a submit stores, while the edit keeps reporting a value the box has already let go of.
    $held = ''
    $typedWait = [Diagnostics.Stopwatch]::StartNew()
    while ($typedWait.Elapsed.TotalSeconds -lt 15) {
        $held = [string](Find-Id 'BarangayInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($held -ceq $freeBarangay) { break }
        Start-Sleep -Milliseconds 200
    }
    Write-Output ('TYPED| box=' + $held + ' edit=' + (Read-Combo-Text 'BarangayInput') + ' town=' + (Read-Combo-Text 'MunicipalityInput'))
    Assert ($held -ceq $freeBarangay) ('Typing a barangay the catalog does not know cleared the field, the page holds: <' +
        $held + '>')
    $townStanding = Read-SettledTown $maitum
    Assert ($townStanding -ceq $maitum) ('A barangay the catalog does not know moved the town showing to: ' + $townStanding)
    Write-Output ('PASS a barangay typed by hand stays in the field and leaves the town standing: ' + $held + ', ' + $townStanding)
    Write-Value (Find-Id 'PhysicianIdInput') 'ALNUM-MD'
    Select-Combo 'SexInput' 'Male'
    # Settled rather than read once: the row is chosen as the dropdown closes, and one read taken in that moment reports
    # the box before its own selection landed.
    $sexWait = [Diagnostics.Stopwatch]::StartNew()
    $sex = ''
    while ($sexWait.Elapsed.TotalSeconds -lt 10) {
        $sex = Read-Combo-Text 'SexInput'
        if ($sex -ceq 'Male') { break }
        Start-Sleep -Milliseconds 200
    }
    Assert ($sex -ceq 'Male') ('Gender was not selected, it reads: ' + $sex)
    try { Select-Combo 'CivilStatusInput' 'Single' } catch { }
    $civil = Read-Combo-Text 'CivilStatusInput'
    if ($civil -cne 'Single') { $civil = Select-First-Option 'CivilStatusInput' }
    Assert ($civil.Length -gt 0) 'Civil status was not selected.'
    Write-Output ('CIVIL=' + $civil)
    Focus-Control (Find-Id 'DateOfBirthInput'); Invoke-Id 'DateOfBirthInput'
    $calendar = Wait-For { Find-Id 'CalendarView' } 'DOB calendar' 20
    $day = [string][Math]::Min(6, [DateTime]::Today.Day)
    (Find-Name $day $calendar).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { !(Find-Id 'CalendarView') } 'DOB selected' 20)
    $specimen = Select-First-Option 'SpecimenTypeInput'
    Write-Output "SPECIMEN=$specimen"
    # The blank barangay is checked once the other fields stand, so its own refusal is the one quoted rather than some
    # emptier field's. Every municipality of the province comes back on offer while the town already showing stays put,
    # judged on the rows the open dropdown draws: entries a closed dropdown left published sit offscreen.
    Clear-Combo 'BarangayInput'
    Write-Output ('CLEARED| barangay=' + (Read-Combo-Text 'BarangayInput') + ' municipality=' + (Read-Combo-Text 'MunicipalityInput'))
    $townDrop = Open-Combo 'MunicipalityInput'
    $listed = @(Get-Visible-Options | Where-Object { $_ -clike '*Sarangani Province *' })
    Write-Output ('LISTED| [' + $listed.Count + '] ' + ($listed -join ' | '))
    Assert ($listed.Count -ge 2) ('A blank barangay left the municipality offering one town only: ' + ($listed -join ' | '))
    Assert ($listed -contains $alabel) ('A blank barangay did not put the whole province back on offer: ' + ($listed -join ' | '))
    $townDrop.Collapse()
    [void](Wait-For { $townDrop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed } 'municipality closed again' 15)
    # Settled rather than read once: the box repaints its completed town over the typed text as the dropdown closes, and
    # a read taken in that moment reports text that is on its way out.
    $settle = [Diagnostics.Stopwatch]::StartNew()
    $shown = ''
    while ($settle.Elapsed.TotalSeconds -lt 12) {
        $shown = Read-Combo-Text 'MunicipalityInput'
        if ($shown -ceq $maitum) { break }
        Start-Sleep -Milliseconds 250
    }
    Assert ($shown -ceq $maitum) ('Opening the widened list moved the town showing to <' + $shown + '> from <' + $maitum + '>')
    Assert ((Read-Combo-Text 'BarangayInput').Length -eq 0) ('Opening the municipality list refilled the barangay with: ' + (Read-Combo-Text 'BarangayInput'))
    Write-Output 'PASS a blank barangay opens the whole province again and leaves the chosen town standing.'
    Invoke-Id 'SubmitEntryButton'
    # Quoted as a line, not an element: one match comes back as a string, so indexing it would read its first letter.
    $blank = Wait-For { $m = @(Find-Window-Text "the patient's Barangay"); if ($m.Count) { $m | Select-Object -First 1 } } 'blank barangay refusal' 30
    Write-Output ('BLANKREFUSED| ' + (([string]$blank) -replace "`r|`n", ' / '))
    Assert (([string]$blank) -clike '*Barangay*') ('The blank barangay was refused in other wording: ' + $blank)
    Invoke-Name 'OK'
    [void](Wait-For { !(Find-Name 'Check Entry') } 'blank refusal dismissed' 20)
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE LaboratoryCode=@code;' @{code='LABGRAM'}) -eq 0) 'A blank barangay persisted a laboratory request.'
    Write-Output 'PASS a blank barangay is refused at Submit Entry and saves nothing.'
    Select-Combo 'BarangayInput' 'Old Poblacion' -Verify
    foreach ($row in @(Result-Rows)) {
        if (![string](Read-Value $row.Test)) { Write-Value $row.Test 'ALNUM SMOKE TEST' }
        if ($row.Result -and ![string](Read-Value $row.Result)) { Write-Value $row.Result 'ALNUM SMOKE RESULT' }
    }

    $baselineTexts = @(Read-AllTexts)
    Invoke-Id 'SubmitEntryButton'
    # Submitting asks for any unentered results, accepted by Proceed.
    $submitted = $null
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 45 -and !$submitted) {
        $hit = @(Read-AllTexts | Where-Object { $_ -clike "*Patient ID: $preview*" -and $_ -clike '*saved successfully*' } | Select-Object -First 1)
        if ($hit) { $submitted = $hit[0]; break }
        $proceed = Button 'Proceed'
        if ($proceed) { $proceed[0].GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); continue }
        $ok = Button 'OK'
        if ($ok) {
            # An OK-only dialog means the entry was refused; keep its wording before dismissing it.
            $blocked = @(Read-AllTexts | Where-Object { "$_".Length -lt 300 -and $baselineTexts -notcontains $_ } | ForEach-Object { ([string]$_ -replace "`r|`n", ' / ') })
            $ok[0].GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
            if ($blocked) { Write-Output ('REFUSED| ' + (($blocked | Select-Object -Last 6) -join ' || ')) }
        }
        Start-Sleep -Milliseconds 1000
    }
    if (!$submitted) {
        Write-Output ('BUTTONS=' + ((Visible-Buttons) -join ', '))
        @(Read-AllTexts | Where-Object { "$_".Length -lt 300 -and $baselineTexts -notcontains $_ } | ForEach-Object { Write-Output ('TEXT| ' + ([string]$_ -replace "`r|`n", ' / ')) })
        Dump-State
        throw 'The submission confirmation never named the identifier.'
    }
    Write-Output 'PASS the native submission confirmation prints the alphanumeric identifier in its dialog text.'
    $flat = [regex]::Replace("$submitted", '\s+', ' ')
    $shownAt = $flat.IndexOf("Patient ID: $preview", [StringComparison]::Ordinal)
    if ($shownAt -lt 0) { $shownAt = 0 }
    Write-Output ('CONFIRM| ' + $flat.Substring($shownAt, [Math]::Min(120, $flat.Length - $shownAt)))
    Invoke-Name 'OK'
    [void](Wait-For { (Read-Value (Find-Id 'PatientFirstNameInput')) -eq '' -and (Find-Id 'SubmitEntryButton').Current.IsEnabled } 'post-submit reset' 30)

    $stored = Invoke-SqliteScalar 'SELECT PatientId || (char(31)) || SerialNumber FROM laboratoryrequest WHERE LaboratoryCode = @code ORDER BY EntryId DESC LIMIT 1;' @{code='LABGRAM'}
    $storedParts = "$stored".Split([char]31)
    Assert ($storedParts.Count -eq 2) "The stored identifier could not be read back: $stored"
    Assert ($storedParts[0] -ceq $preview) "Stored Patient ID is not the alphanumeric preview: $($storedParts[0])"
    Assert ([long]$storedParts[1] -eq ($seededSerial + 1)) "Stored numeric serial is not $($seededSerial + 1): $($storedParts[1])"
    $columnType = Invoke-SqliteScalar "SELECT typeof(PatientId) FROM laboratoryrequest WHERE LaboratoryCode = 'LABGRAM' LIMIT 1;" @{}
    Assert ($columnType -ceq 'text') "SQLCipher did not store the identifier as text: $columnType"
    Write-Output "PASS SQLCipher stores $preview as typeof $($columnType) with the numeric serial $($storedParts[1]) behind it."

    (Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    [void](Wait-For { $c = Find-Id 'EntriesStatusText'; $c -and $c.Current.Name -eq 'Ready' -and (Find-Id 'RefreshEntriesButton').Current.IsEnabled } 'entries loaded' 40)
    Select-Row 'LaboratoryEntriesList' $preview
    $details = (Wait-For { $c = Find-Id 'LabDetailsText'; if ($c -and $c.Current.Name -clike "Patient ID: $preview*") { $c } } 'entry details naming the identifier').Current.Name
    Write-Output 'PASS the Laboratory Entries list row and the details panel both render the alphanumeric identifier.'

    (Find-Id 'RequestEntryTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    [void](Wait-For { Find-Id 'LaboratoryCode_LABGRAM' } 'request form restored' 20)
    Check-Lab 'LABGRAM' $true
    Wait-Lab 'LABGRAM'
    $next = Wait-For { $text = Read-Value (Find-Id 'PatientIdInput'); if ($text -cmatch $patientIdPattern -and $text -cne $preview) { $text } } 'next scrambled Base36 preview' 25
    Assert ($next.Split('-')[-1] -cne $preview.Split('-')[-1]) "The next preview repeated the issued segment: $next"
    $allocated = Invoke-SqliteScalar @'
SELECT MAX(COALESCE((SELECT MAX(SerialNumber) FROM laboratoryrequest WHERE LaboratoryCode = @code), 0),
           COALESCE((SELECT MAX(LastSerial) FROM LaboratoryRequestSerial WHERE LaboratoryCode = @code), 0)) + 1;
'@ @{code='LABGRAM'}
    Assert ([long]$allocated -eq ($seededSerial + 2)) "The GRAM STAIN counter is $allocated rather than one past the issued serial $($seededSerial + 1)."
    Write-Output "PASS each selected laboratory form issues its own unique identifier: $preview then $next."

    # One patient with several laboratory types selected together must list one identifier per form.
    Check-Lab 'LABCLCH' $true
    Check-Lab 'LABHEMA' $true
    $multi = Wait-For {
        $lines = @((Read-Value (Find-Id 'PatientIdInput')) -split "`r" | Where-Object { $_ -cmatch '^MRHU-' })
        if ($lines.Count -ge 3) { $lines }
    } 'one Patient ID per selected laboratory type' 30
    $listedCodes = @($multi | ForEach-Object { @($_ -split '-')[1] } | Sort-Object)
    Assert (($listedCodes -join ',') -ceq 'LABCLCH,LABGRAM,LABHEMA') "Selected forms did not each get an identifier: $($multi -join ' ')"
    $listedTails = @($multi | ForEach-Object { @($_ -split '-')[-1] })
    Assert (@($listedTails | Select-Object -Unique).Count -eq $listedTails.Count) "Forms shared a trailing segment: $($multi -join ' ')"
    Assert (@($multi | Select-Object -Unique).Count -eq $multi.Count) 'The preview listed the same identifier twice.'
    Write-Output ('PASS one identifier per selected laboratory type, each with its own segment: ' + ($multi -join ' '))
    Write-Output 'PASS alphanumeric Patient ID verified through preview, submit, storage and the entries list.'
} catch {
    Write-Output ('FAILURE=' + $_.Exception.Message)
    throw
} finally {
    if ($process -and !$process.HasExited) {
        try { $process.Kill(); [void]$process.WaitForExit(5000) } catch { }
    }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
    if (Test-Path -LiteralPath $runDirectory) {
        Remove-Item -LiteralPath $runDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
}
