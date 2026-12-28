param(
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe'),
    [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$AppPath = [IO.Path]::GetFullPath($AppPath)
if (!(Test-Path -LiteralPath $AppPath -PathType Leaf)) { throw 'Build the requested app before running this smoke test.' }
if ($OutputDirectory) {
    if (!(Test-Path -LiteralPath $OutputDirectory -PathType Container)) { throw 'OutputDirectory must already exist.' }
    $OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
}
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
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
if (!('FecalysisNative' -as [type])) {
    Add-Type -TypeDefinition @'
public static class FecalysisNative {
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
}
'@
}
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$runId = [Guid]::NewGuid().ToString('N')
$dataDirectory = Join-Path ([IO.Path]::GetTempPath()) ('MRHUFecalysis_' + $runId)
$process = $secret = $window = $null
$ownsDirectory = $false
function Assert([bool]$ok, [string]$message) { if (!$ok) { throw $message } }
function Wait-For([scriptblock]$condition, [string]$description, [int]$seconds = 30) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Find-Id($id, $parent = $script:window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Find-Ids($id, $parent = $script:window) {
    $parent.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Find-Name($name, $parent = $script:window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function Find-IdRaw($id, $root = $script:window) {
    # A button published only when its Visibility flips away from Collapsed can stay absent from the control view,
    # so walk the raw view for it the same way popup entries are found.
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $stack = New-Object System.Collections.Generic.Stack[Windows.Automation.AutomationElement]
    $push = { param($node) while ($node) { $stack.Push($node); $node = $walker.GetNextSibling($node) } }
    & $push $walker.GetFirstChild($root)
    while ($stack.Count) {
        $node = $stack.Pop()
        if ($node.Current.AutomationId -ceq $id) { return $node }
        & $push $walker.GetFirstChild($node)
    }
    $null
}
function Find-IdShown($id) {
    $element = Find-Id $id
    if ($element) { return $element }
    Find-IdRaw $id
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
    [void](Wait-For {
        if (Find-Id $probeId) { return $true }
        try { (Find-Id 'RequestEntryTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() } catch { }
        Start-Sleep -Milliseconds 400
        return $false
    } ('request form forward holding ' + $probeId))
}
function Invoke-Control($control) { $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Invoke-Id($id) { Invoke-Control (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id") }
function Invoke-Name($name) { Invoke-Control (Wait-For { $c = Find-Name $name; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $name") }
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
function Get-Value($control) { (Value-Pattern $control).Current.Value }
function Set-Value($control, [string]$value) {
    Focus-Control $control
    try { (Value-Pattern $control).SetValue($value) }
    catch { throw ("Cannot set " + $control.Current.AutomationId + ": " + $_.Exception.Message) }
    [void](Wait-For { (Get-Value $control) -ceq $value } 'value readback')
}
function Try-Focus($element) {
    if (!$element) { return $false }
    # WinUI refuses UIA SetFocus while another process holds the foreground lock, and that refusal says nothing
    # about whether the window is usable: the native activation and the value readback decide that.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 5) {
        try { $element.SetFocus(); return $true } catch { Start-Sleep -Milliseconds 250 }
    }
    $false
}
function Focus-Control($control) {
    Assert ($null -ne $control -and $window.Current.ProcessId -eq $process.Id) 'Refusing to focus a missing control or unrelated window.'
    [void](Try-Focus $window)
    [void][FecalysisNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    [void](Wait-For { [FecalysisNative]::GetForegroundWindow() -eq [IntPtr]$window.Current.NativeWindowHandle } 'own window foreground')
    $form = Find-Id 'FormScrollViewer'
    if ($control.Current.IsOffscreen -and $form) {
        $outside = Find-Id 'SignOutButton'
        if (Try-Focus $outside) { [void](Wait-For { $outside.Current.HasKeyboardFocus } 'focus outside scrolling form') }
        $scroll = $form.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) {
            # The no-change sentinel is honoured only intermittently and a row realized after the request can be
            # missed, so sweep again until the control is shown. The horizontal axis must carry its live percent:
            # WinUI rejects a concrete value for an axis it reports as unscrollable, and that percent is -1 there.
            $across = [double]$scroll.Current.HorizontalScrollPercent
            for ($pass = 1; $pass -le 3 -and $control.Current.IsOffscreen; $pass++) {
                for ($percent = 0; $percent -le 100; $percent += 2) {
                    $before = $scroll.Current.VerticalScrollPercent
                    try { $scroll.SetScrollPercent($across, $percent) } catch { continue }
                    [void][FecalysisNative]::DwmFlush()
                    if ([Math]::Abs($before - $percent) -gt 0.5) {
                        [void](Wait-For { !$control.Current.IsOffscreen -or [Math]::Abs($scroll.Current.VerticalScrollPercent - $before) -gt 0.1 } 'scroll position applied')
                    }
                    if (!$control.Current.IsOffscreen) { break }
                }
            }
        }
    }
    [void](Wait-For { !$control.Current.IsOffscreen } ("control scrolled into view: " + $control.Current.AutomationId))
    if ($control.Current.IsKeyboardFocusable -and (Try-Focus $control)) {
        [void](Wait-For {
            try {
                $focused = [Windows.Automation.AutomationElement]::FocusedElement
                while ($focused) {
                    if ([Windows.Automation.Automation]::Compare($focused, $control)) { return $true }
                    $focused = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($focused)
                }
            } catch {
                # Reading the focused element navigates providers that a closing popup or a recycled virtualized row
                # can retire mid-call, which says nothing about the focus this step is waiting for.
                $false
            }
        } 'control received focus')
    }
}
function Read-OpenListItems {
    $condition = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true))
    $items = @($window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition))
    if ($items.Count) { return $items }
    # Popup entries realized after the window opened can be absent from the control view, so retry in the raw view.
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $found = New-Object System.Collections.Generic.List[Windows.Automation.AutomationElement]
    $stack = New-Object System.Collections.Generic.Stack[Windows.Automation.AutomationElement]
    $push = { param($node) while ($node) { $stack.Push($node); $node = $walker.GetNextSibling($node) } }
    & $push $walker.GetFirstChild($window)
    while ($stack.Count) {
        $node = $stack.Pop()
        if ($node.Current.ControlType -eq [Windows.Automation.ControlType]::ListItem -and $node.Current.IsSelectionItemPatternAvailable) { [void]$found.Add($node) }
        & $push $walker.GetFirstChild($node)
    }
    $found.ToArray()
}
function Select-Combo($id, $name) {
    $combo = Wait-For { Find-Id $id } ("combo loaded: " + $id)
    Focus-Control $combo
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $item = Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)))
    } "selectable option in $id"
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { $expand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed } 'combo closed')
    [void](Wait-For { Find-Id 'ClearEntryButton' } 'form restored after combo closes')
}
function Check-Lab($code, [bool]$checked) {
    $toggle = (Find-Id "LaboratoryCode_$code").GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $state = if ($checked) { [Windows.Automation.ToggleState]::On } else { [Windows.Automation.ToggleState]::Off }
    if ($toggle.Current.ToggleState -ne $state) { $toggle.Toggle() }
    [void](Wait-For { $toggle.Current.ToggleState -eq $state } 'laboratory selection')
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
    [void](Wait-For { $c = Find-Id 'LaboratorySectionTitle'; $c -and $c.Current.Name.EndsWith($code) } 'active laboratory')
}
# The trailing segment is a Base36 scramble of the stored serial keyed by the database, so a script cannot predict
# its text. It can still check the layout, the alphabet, that identifiers are never reused, and that the form's
# high-water serial advances by exactly one per submission.
$script:PatientIdPattern = '^MRHU-[A-Z]+-[0-9A-Z]{6,}$'
function Get-AllocatedSerial($code) {
    # Mirrors the app's allocation: the highest serial ever issued for the form, live rows or the counter table, plus one.
    Invoke-SqliteScalar @'
SELECT MAX(COALESCE((SELECT MAX(SerialNumber) FROM laboratoryrequest WHERE LaboratoryCode = @code), 0),
           COALESCE((SELECT MAX(LastSerial) FROM LaboratoryRequestSerial WHERE LaboratoryCode = @code), 0)) + 1;
'@ @{ code = $code }
}
function Get-PatientIdSegment($patientId) { @($patientId.Split('-'))[-1] }
function Assert-PatientIdShape($patientId, $code) {
    Assert ($patientId -cmatch $script:PatientIdPattern) "Patient ID '$patientId' is not MRHU-<form>-<six or more Base36 characters>."
    $parts = @($patientId.Split('-'))
    Assert ($parts.Count -eq 3 -and $parts[0] -ceq 'MRHU' -and $parts[1] -ceq $code) "Unexpected Patient ID layout: $patientId."
    Assert ($parts[2] -cmatch '^[0-9A-Z]+$') "Patient ID segment '$($parts[2])' is not uppercase Base36."
}
function Get-PreviewPatientId {
    (Wait-For { $text = Get-Value (Find-Id 'PatientIdInput'); if ($text -cmatch $script:PatientIdPattern) { $text } } 'scrambled Base36 Patient ID preview')
}
function Edit-Lab($name, $code) {
    $radio = Wait-For { Find-Name $name (Find-Id 'EditLabInput') } 'edit laboratory radio'
    $radio.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-Lab $code
    Expect-ReceivedDetails ('edit ' + $code)
}
function Rows {
    $ids = 'TestInput','ResultChoiceInput','ResultInput','UnitInput','RemoveFecalSmearButton','RemoveSkinSlitSmearButton','SkinSlitSmearDescriptionInput','AfbFieldInput'
    $condition = [Windows.Automation.OrCondition]::new([Windows.Automation.Condition[]]@($ids | ForEach-Object {
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $_)
    }))
    $row = $null
    # WinUI omits layout containers from UIA; each TEST begins the next group in template order.
    foreach ($control in $window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
        if ($control.Current.AutomationId -eq 'TestInput') {
            if ($row) { Assert ($null -ne $row.Choice) 'TEST has no result before the next row.'; [pscustomobject]$row }
            $row = [ordered]@{ Test=$control; Choice=$null; Unit=$null; Remove=$null; Description=$null; Afb=$null }
        } else {
            Assert ($null -ne $row) 'Result control appeared before its TEST.'
            $key = switch ($control.Current.AutomationId) {
                'ResultChoiceInput' { 'Choice' } 'ResultInput' { 'Choice' } 'UnitInput' { 'Unit' }
                'RemoveFecalSmearButton' { 'Remove' } 'RemoveSkinSlitSmearButton' { 'Remove' }
                'SkinSlitSmearDescriptionInput' { 'Description' } 'AfbFieldInput' { 'Afb' }
            }
            Assert ($null -eq $row[$key]) 'Duplicate control before the next TEST; refusing ambiguous row pairing.'
            $row[$key] = $control
        }
    }
    if ($row) { Assert ($null -ne $row.Choice) 'Final TEST has no result.'; [pscustomobject]$row }
}
function Row($name) {
    $matches = @(Rows | Where-Object { (Get-Value $_.Test) -ceq $name })
    Assert ($matches.Count -eq 1) 'Expected exactly one matching TEST row.'
    $matches[0]
}
function Snapshot {
    ConvertTo-Json -Compress -InputObject @(Rows | ForEach-Object {
        [ordered]@{ Test=(Get-Value $_.Test); Result=(Get-Value $_.Choice); Unit=$(if ($_.Unit) { Get-Value $_.Unit } else { '' }) }
    })
}
function Top-Snapshot {
    # Realized rows depend on the scroll offset, so both sides of every draft comparison start from the top.
    $form = Find-Id 'FormScrollViewer'
    if ($form) {
        $scroll = $form.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1, 0); [void][FecalysisNative]::DwmFlush() }
    }
    [void](Wait-For { @(Rows | Where-Object { (Get-Value $_.Test) -ceq 'Color' }).Count -eq 1 } 'form scrolled to the first row')
    Snapshot
}
function Add-Row {
    $count = @(Rows).Count
    $add = Wait-For { $c = Find-IdShown 'AddFecalSmearButton'; if ($c -and $c.Current.IsEnabled) { $c } } 'enabled add fecal smear button'
    Invoke-Control $add
    [void](Wait-For { @(Find-Ids 'TestInput').Count -eq $count + 1 } 'new smear row')
    $rows = @(Rows)
    $blanks = @($rows | Where-Object { (Get-Value $_.Test) -ceq '' })
    Assert ($blanks.Count -ge 1) 'Added TEST is not blank.'
    $new = $blanks[-1]
    $at = [array]::IndexOf($rows, $new)
    $marked = (@($rows | ForEach-Object { $t = Get-Value $_.Test; if ($t) { $t } else { '(blank)' } }) -join '|')
    # The app inserts at rows.Count - 1, so a new smear lands above the template's closing REMARKS line and after
    # every smear already added. Only realized rows are visible, so judge the neighbours rather than an index.
    $fixedAbove = 'Color','Consistency','DIRECT FECAL SMEAR','FECAL OCCULT BLOOD','REMARKS'
    $previous = if ($at -gt 0) { Get-Value $rows[$at - 1].Test } else { '' }
    $next = if ($at -lt $rows.Count - 1) { Get-Value $rows[$at + 1].Test } else { '' }
    Assert ($previous -ceq '' -or $fixedAbove -notcontains $previous) ('Added TEST landed after a fixed row: ' + $marked)
    Assert ($next -ceq '' -or $next -ceq 'REMARKS') ('Added TEST is not above REMARKS: ' + $marked)
    [void](Wait-For { $new.Test.Current.HasKeyboardFocus -and !$new.Test.Current.IsOffscreen } 'new TEST automatically focused and scrolled')
    Assert (!(Value-Pattern $new.Test).Current.IsReadOnly -and (Get-Value $new.Choice) -ceq '' -and (Get-Value $new.Unit) -ceq '/lpf') 'New smear editability/defaults are wrong.'
    Assert ($null -ne $new.Remove) 'New smear has no Remove entry button.'
    # The app focuses the new TEST, which opens the row at the viewport top; the button is the row's last element.
    Assert ($new.Remove.Current.IsEnabled) 'New smear Remove entry button is disabled.'
    Focus-Control $new.Remove
    $new
}
function Capture($name) {
    if (!$OutputDirectory) { return }
    [void][FecalysisNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    Assert ($process.WaitForInputIdle(5000)) 'Application did not become input-idle for screenshot.'
    Assert ([FecalysisNative]::DwmFlush() -eq 0) 'Desktop frame synchronization failed.'
    $r = $window.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$r.Width, [int]$r.Height); $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bitmap.Size); $bitmap.Save((Join-Path $OutputDirectory "$runId-$name.png")) }
    finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function Write-DialogDump([string]$stage) {
    $tops = @([Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)))
    Write-Output ("DUMP[$stage] windows: " + ((@($tops | ForEach-Object { $_.Current.Name }) | Where-Object { $_ }) -join ' | '))
    foreach ($top in $tops) {
        $body = @()
        foreach ($type in @([Windows.Automation.ControlType]::Text, [Windows.Automation.ControlType]::Button)) {
            $body += @($top.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ControlTypeProperty, $type)) |
                Where-Object { !$_.Current.IsOffscreen -and $_.Current.Name } | ForEach-Object { $_.Current.Name })
        }
        if ($body.Count) { Write-Output ("DUMP[$stage] shown: " + (($body | Select-Object -First 40) -join ' | ')) }
    }
}
function Read-DialogText {
    # The popup body is a single TextBlock holding the whole laboratory/test list, while the form labels are separate
    # elements, so only the bulleted dialog text is returned.
    $bodies = @($window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)) |
        Where-Object { !$_.Current.IsOffscreen -and $_.Current.Name -match '(?m)^- ' } | ForEach-Object { $_.Current.Name })
    $bodies -join "`n"
}
try {
    Assert (!(Test-Path -LiteralPath $dataDirectory)) 'Temporary directory unexpectedly already exists.'
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    Set-SmokePdfDirectory (Join-Path $dataDirectory 'reports')
    $fixture = 'fecalysis_' + $runId; $password = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    $fixtureId = [int](Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Smoke','Fecalysis',@email,@hash,RoleId,'Active' FROM Roles
WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' RETURNING Id;
'@ @{name=$fixture;email=($fixture+'@example.invalid');hash=[BCrypt.Net.BCrypt]::HashPassword($password,12)})
    Assert ($fixtureId -gt 0) 'MLS fixture creation failed.'
    $process = Start-Process -FilePath $AppPath -PassThru
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'login ready')
    Set-Value (Find-Id 'UsernameInput') $fixture
    (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Set-Value (Find-Id 'PasswordRevealInput') $password
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $captcha = ($texts | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Set-Value (Find-Id 'CaptchaInput') $captcha
    Invoke-Id 'LoginButton'; Use-Window 'RequestEntryTab'
    # The entry page opens on its Laboratory Dashboard now, so bring the request form forward for the fixture.
    Show-RequestForm 'SubmitEntryButton'
    Use-Window 'SubmitEntryButton'
    $password = $captcha = $null
    Assert (!(Find-Id 'PregnancyStatusInput') -or (Find-Id 'PregnancyStatusInput').Current.IsOffscreen) 'Pregnancy appears before Gender is selected.'
    Select-Combo 'SexInput' 'Female'; Select-Combo 'PregnancyStatusInput' 'Not specified'
    $gender = (Find-Id 'SexInput').Current.BoundingRectangle
    $pregnancy = (Find-Id 'PregnancyStatusInput').Current.BoundingRectangle
    Assert ($pregnancy.Top -ge $gender.Bottom -and [Math]::Abs($pregnancy.Left - $gender.Left) -lt 3) 'Pregnancy status is not directly below Gender.'
    Capture 'female-pregnancy-status'
    Select-Combo 'SexInput' 'Male'
    Assert (!(Find-Id 'PregnancyStatusInput') -or (Find-Id 'PregnancyStatusInput').Current.IsOffscreen) 'Pregnancy remains visible for Male.'
    Select-Combo 'SexInput' 'Female'
    Assert ((Find-Id 'PregnancyStatusInput').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection().Count -eq 0) 'Switching Gender retained pregnancy status.'
    Select-Combo 'PregnancyStatusInput' 'Not pregnant'
    $checks = @($window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::CheckBox)) | Where-Object { $_.Current.AutomationId -like 'LaboratoryCode_*' })
    $codes = @('LABCLCH','LABIMSER','LABHEMA','LABASSS','LABSTOE','LABURIA','LABGRAM')
    Assert ((($checks | ForEach-Object { $_.Current.AutomationId }) -join ',') -ceq (($codes | ForEach-Object { "LaboratoryCode_$_" }) -join ',')) 'Expected exactly seven laboratory checkboxes in workbook order.'
    foreach ($code in 'LABMAHP','LABCODP','LABHGB') { Assert (!(Find-Id "LaboratoryCode_$code")) 'Removed laboratory remains in new-entry selector.' }
    # The request card is drawn at one width whether or not a laboratory type is showing, so measuring the page before
    # the first tick is the reference for the check taken right after it.
    $restingAddress = (Find-Id 'PatientAddressInput').Current.BoundingRectangle
    $restingPatientId = (Find-Id 'PatientIdInput').Current.BoundingRectangle
    Focus-Control (Find-Id 'LaboratoryCode_LABGRAM'); Capture 'selection-list'
    foreach ($code in ($codes | Where-Object { $_ -ne 'LABSTOE' })) {
        Check-Lab $code $true; Wait-Lab $code
        if ($code -eq 'LABCLCH') {
            $scrollTop = (Find-Id 'FormScrollViewer').GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
            $scrollTop.SetScrollPercent(-1, 0)
            $address = (Find-Id 'PatientAddressInput').Current.BoundingRectangle
            $patientId = (Find-Id 'PatientIdInput').Current.BoundingRectangle
            Assert ($address.Width -gt 0 -and $patientId.Width -gt 0 `
                -and [Math]::Abs($address.Left - $restingAddress.Left) -lt 3 `
                -and [Math]::Abs($address.Width - $restingAddress.Width) -lt 3 `
                -and [Math]::Abs($patientId.Right - $restingPatientId.Right) -lt 3) `
                'Selecting a laboratory type moved the edges of the request form.'
        }
        Focus-Control (Find-Id 'ResultsToggle')
        $scroll = (Find-Id 'FormScrollViewer').GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1, 100) }
        Assert (!(Find-Id 'AddFecalSmearButton') -or (Find-Id 'AddFecalSmearButton').Current.IsOffscreen) 'Add smear leaked outside FECALYSIS.'
        $editableCount = @(Find-Ids 'TestInput' | Where-Object { !(Value-Pattern $_).Current.IsReadOnly }).Count
        Assert ($editableCount -eq $(if ($code -eq 'LABASSS') { 6 } else { 0 })) 'Unexpected editable TEST count outside FECALYSIS.'
        Assert (@(Find-Ids 'RemoveFecalSmearButton' | Where-Object { !$_.Current.IsOffscreen }).Count -eq 0) 'Remove smear leaked outside FECALYSIS.'
        if ($code -eq 'LABHEMA') {
            $hemoglobin = @(Find-Ids 'TestInput' | Where-Object { (Get-Value $_) -ceq 'Hemoglobin' })
            Assert ($hemoglobin.Count -eq 1 -and (Value-Pattern $hemoglobin[0]).Current.IsReadOnly) 'Primary Hemoglobin is missing or TEST is editable.'
        }
        Check-Lab $code $false
    }
    Write-Output 'PASS Seven ordered selectors; removed codes absent; primary Hemoglobin retained.'
    Write-Output 'PASS Choosing a laboratory type opens the request details window with the received date and an ok button.'
    Check-Lab 'LABSTOE' $true; Wait-Lab 'LABSTOE'
    # The results panel virtualizes, so only the rows near the viewport exist in the UIA tree. Everything
    # below compares a realized prefix against the template order rather than a fixed row count.
    [void](Wait-For { @(Rows | Where-Object { (Get-Value $_.Test) -ceq 'FECAL OCCULT BLOOD' }).Count -eq 1 } 'occult blood row realized')
    $defaults = Top-Snapshot
    $expectedOrder = 'Color','Consistency','DIRECT FECAL SMEAR','FECAL OCCULT BLOOD','DIRECT FECAL SMEAR (additional)','CELL STRUCTURE','REMARKS'
    $shown = @((Rows | ForEach-Object { Get-Value $_.Test }))
    Assert ($shown.Count -ge 4) ('Only ' + $shown.Count + ' Fecalysis rows are realized.')
    Assert (($expectedOrder[0..($shown.Count - 1)] -join '|') -ceq ($shown -join '|')) ('Unexpected Fecalysis defaults/order: ' + ($shown -join '|'))
    foreach ($row in @(Rows)) {
        $name = Get-Value $row.Test
        $optional = $name -ceq 'DIRECT FECAL SMEAR (additional)'
        # Occult blood keeps a fixed name yet still offers removal when the assay was not performed.
        $removable = $optional -or $name -ceq 'FECAL OCCULT BLOOD'
        Assert ((Value-Pattern $row.Test).Current.IsReadOnly -eq !$optional) 'Incorrect TEST read-only state.'
        Focus-Control $row.Test
        if ($removable) {
            Assert ($null -ne $row.Remove) 'Removable TEST row needs a Remove entry button.'
            Focus-Control $row.Remove
        } else { Assert (!$row.Remove -or $row.Remove.Current.IsOffscreen) 'Fixed TEST row exposes Remove entry.' }
        Assert (!(Value-Pattern $row.Choice).Current.IsReadOnly) 'Result combo must be editable.'
        if ($name -like 'DIRECT FECAL SMEAR*' -or $name -ceq 'FECAL OCCULT BLOOD') { Assert ((Get-Value $row.Unit) -ceq '/lpf') 'Smear unit must be /lpf.' }
    }
    $occult = Row 'FECAL OCCULT BLOOD'
    Assert ((Value-Pattern $occult.Test).Current.IsReadOnly -and $null -ne $occult.Remove) 'Occult blood must keep its fixed name yet stay removable.'
    Focus-Control $occult.Choice
    $occultExpand = $occult.Choice.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $occultExpand.Expand()
    $occultItems = @(Wait-For {
        $items = @(Read-OpenListItems)
        if (@($items).Count -eq 0) { $null }
        else { $visible = @($items | Where-Object { !$_.Current.IsOffscreen }); if ($visible.Count) { $visible } else { $items } }
    } 'occult blood dropdown realized')
    # The combo keeps a closed second popup host, so the visible set is compared by distinct finding names.
    $occultNames = @($occultItems | ForEach-Object { $_.Current.Name } | Select-Object -Unique)
    Assert (($occultNames -join ',') -ceq 'POSITIVE,NEGATIVE') ('Occult blood offers: ' + ($occultNames -join ', '))
    $occultExpand.Collapse()
    [void](Wait-For { $occultExpand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed } 'occult dropdown closed')
    Assert ((Get-Value $occult.Choice) -ceq '') 'Closing the occult blood dropdown selected a finding.'
    Write-Output 'PASS Ordered Fecalysis defaults; fixed occult blood with POSITIVE/NEGATIVE, /lpf and removal.'
    Focus-Control (Wait-For { Find-IdShown 'AddFecalSmearButton' } 'add fecal smear button published')
    $primary = Row 'DIRECT FECAL SMEAR'; Set-Value $primary.Unit ''; Assert (!$primary.Unit.Current.IsOffscreen) 'Clearing a smear unit removed its editor.'
    Set-Value $primary.Unit '/hpf'
    $optional = Row 'DIRECT FECAL SMEAR (additional)'; Set-Value $optional.Test 'Smoke optional renamed'; Set-Value $optional.Choice 'Optional finding'; Set-Value $optional.Unit '/field'
    $first = Add-Row; Set-Value $first.Test 'Smoke ova'; Set-Value $first.Choice 'Ova finding'; Set-Value $first.Unit '/slide'
    $second = Add-Row; Set-Value $second.Test 'Smoke cysts'
    Focus-Control $second.Choice
    $expand = $second.Choice.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern); $expand.Expand()
    # Popup items can be siblings of the combo; ListItem excludes the laboratory edit radios.
    $suggestions = @(Wait-For { $window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true))) } 'smear dropdown suggestions')
    Assert ($suggestions.Count -gt 0 -and $suggestions[0].Current.Name.Length -gt 0) 'Smear suggestions are empty.'
    $suggestion = $suggestions[0].Current.Name
    $suggestions[0].GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { $expand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed -and (Get-Value $second.Choice) -ceq $suggestion } 'selected suggestion readback')
    $edit = $second.Choice.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
    Focus-Control $edit
    $focused = [Windows.Automation.AutomationElement]::FocusedElement
    while ($focused -and ![Windows.Automation.Automation]::Compare($focused, $second.Choice)) { $focused = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($focused) }
    Assert ($null -ne $focused) 'Refusing SendKeys: focus is outside the intended result combo.'
    [Windows.Forms.SendKeys]::SendWait('^aCustom cyst finding{TAB}')
    [void](Wait-For { (Get-Value $second.Choice) -ceq 'Custom cyst finding' } 'typed custom result')
    Focus-Control $first.Test; Capture 'editable-test-added-rows'
    Focus-Control $second.Test; Capture 'editable-test-custom-result'
    $withAdded = @(Rows).Count
    Invoke-Control $first.Remove
    [void](Wait-For { @(Rows).Count -eq $withAdded - 1 } 'added row removed')
    Assert (@(Rows | Where-Object { (Get-Value $_.Test) -ceq 'Smoke ova' }).Count -eq 0) 'DataContext removal deleted the wrong row.'
    $draft = Top-Snapshot
    Check-Lab 'LABURIA' $true; Wait-Lab 'LABURIA'
    Assert (@(Find-Ids 'TestInput' | Where-Object { (Get-Value $_) -like 'Smoke*' }).Count -eq 0) 'Fecalysis TEST names leaked into urinalysis.'
    Assert (@(Find-Ids 'ResultChoiceInput' | Where-Object { (Get-Value $_) -match 'finding' }).Count -eq 0) 'Fecalysis results leaked into urinalysis.'
    Set-Value (Find-Id 'ResultChoiceInput') 'Urine-only smoke finding'
    Edit-Lab 'FECALYSIS' 'LABSTOE'; Assert ((Top-Snapshot) -ceq $draft) 'Edit radio lost Fecalysis draft.'
    Edit-Lab 'URINALYSIS' 'LABURIA'
    Assert ((Get-Value (Find-Id 'ResultChoiceInput')) -ceq 'Urine-only smoke finding') 'Edit radio lost the independent urinalysis draft.'
    Check-Lab 'LABSTOE' $false; Check-Lab 'LABSTOE' $true; Wait-Lab 'LABSTOE'
    Assert ((Top-Snapshot) -ceq $draft) 'Uncheck/recheck lost Fecalysis draft.'
    Check-Lab 'LABURIA' $false
    $beforeRemoval = @(Rows).Count
    Invoke-Control (Row 'Smoke optional renamed').Remove
    [void](Wait-For { @(Rows).Count -eq $beforeRemoval - 1 } 'predefined optional row removed')
    Assert ((Get-Value (Row 'DIRECT FECAL SMEAR').Test) -ceq 'DIRECT FECAL SMEAR' -and (Get-Value (Row 'CELL STRUCTURE').Test) -ceq 'CELL STRUCTURE') 'Fixed rows were removed.'
    Invoke-Id 'ClearEntryButton'
    [void](Wait-For { (Get-Value (Find-Id 'PatientIdInput')) -eq '' } 'clear completed')
    foreach ($code in $codes) { Assert ((Find-Id "LaboratoryCode_$code").GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::Off) 'Clear did not reset the selectors.' }
    Check-Lab 'LABURIA' $true; Wait-Lab 'LABURIA'
    Assert ((Get-Value (Find-Id 'ResultChoiceInput')) -ceq '') 'Clear retained an unchecked laboratory draft.'
    Check-Lab 'LABURIA' $false; Check-Lab 'LABSTOE' $true; Wait-Lab 'LABSTOE'
    Assert ((Top-Snapshot) -ceq $defaults) 'Clear did not restore the default rows with empty results.'
    Write-Output 'PASS Editable TEST rows, suggestions/custom typing, targeted removal, draft isolation and clear.'
    $previewPatientId = Get-PreviewPatientId
    $allocatedSerial = [long](Get-AllocatedSerial 'LABSTOE')
    Assert-PatientIdShape $previewPatientId 'LABSTOE'
    Set-Value (Find-Id 'PatientFirstNameInput') 'Synthetic'; Set-Value (Find-Id 'PatientLastNameInput') 'Fecalysis'
    Set-Value (Find-Id 'BarangayInput') 'Smoke Barangay'
    # A barangay the province catalog does not know must leave the default town, with its province and zip code, standing.
    Assert ((Get-Value (Find-Id 'MunicipalityInput')) -ceq 'Malungon, Sarangani Province 9503') 'The default municipality lost its province and zip code.'
    Focus-Control (Find-Id 'DateOfBirthInput'); Invoke-Id 'DateOfBirthInput'
    $calendar = Wait-For { Find-Id 'CalendarView' } 'DOB calendar'
    $day = [string][Math]::Min(6, [DateTime]::Today.Day)
    (Find-Name $day $calendar).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { !(Find-Id 'CalendarView') } 'DOB selected')
    Select-Combo 'SexInput' 'Female'; Select-Combo 'CivilStatusInput' 'Single'
    Set-Value (Find-Id 'PhysicianIdInput') 'SMOKE-MD'; Select-Combo 'SpecimenTypeInput' 'Stool'
    Focus-Control (Wait-For { Find-IdShown 'AddFecalSmearButton' } 'add fecal smear button published')
    $primary = Row 'DIRECT FECAL SMEAR'; Set-Value $primary.Unit '/hpf'; Set-Value $primary.Choice 'Primary saved finding'
    Set-Value (Row 'FECAL OCCULT BLOOD').Choice 'POSITIVE'
    $blank = Add-Row; Invoke-Id 'SubmitEntryButton'
    [void](Wait-For { Find-Name 'Every row needs a test name.' } 'blank TEST validation dialog')
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE CreatedByUserId=@id;' @{id=$fixtureId}) -eq 0) 'Invalid TEST persisted a laboratory request.'
    Invoke-Name 'OK'; [void](Wait-For { (Find-Id 'SubmitEntryButton').Current.IsEnabled } 'validation dismissed')
    Set-Value $blank.Test 'Smoke golden smear'; Set-Value $blank.Choice 'Golden custom finding'
    # The additional smear result is still blank, so it must be listed missing; its untouched /lpf unit alone must not.
    Invoke-Id 'SubmitEntryButton'
    [void](Wait-For { Find-Name 'Missing Laboratory Results' } 'missing results popup')
    $listed = ((Read-DialogText) -replace "[`r`n]+", ' / ')
    Assert ($listed -clike '*DIRECT FECAL SMEAR (additional)*') ('Blank additional smear not listed missing: ' + $listed)
    Assert ($listed -notmatch '/lpf') ('Missing results popup repeats the unit text: ' + $listed)
    Write-Output 'PASS Blank additional smear listed by name only.'
    Invoke-Name 'Review'; [void](Wait-For { !(Find-Name 'Missing Laboratory Results') } 'missing results reviewed')
    # The unit keeps its pre-filled /lpf: a result alone is enough to submit, and the field stays open for editing.
    $optional = Row 'DIRECT FECAL SMEAR (additional)'; Set-Value $optional.Test 'Smoke optional saved'; Set-Value $optional.Choice 'Optional saved finding'
    Assert ((Get-Value $optional.Unit) -ceq '/lpf' -and !(Value-Pattern $optional.Unit).Current.IsReadOnly) 'An untouched /lpf unit is no longer editable.'
    Set-Value (Row 'Color').Choice 'Yellow'; Set-Value (Row 'Consistency').Choice 'Formed'
    Set-Value (Row 'CELL STRUCTURE').Choice 'No abnormal cells seen'
    $expected = ConvertFrom-Json (Snapshot)
    Invoke-Id 'SubmitEntryButton'
    try { [void](Wait-For { Find-Name 'Entry Submitted' } 'native successful submission') }
    catch { Write-DialogDump 'submit'; Capture 'submit-blocked'; throw }
    Invoke-Name 'OK'; [void](Wait-For { (Get-Value (Find-Id 'PatientFirstNameInput')) -eq '' -and (Find-Id 'SubmitEntryButton').Current.IsEnabled } 'post-submit reset')
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE CreatedByUserId=@id;' @{id=$fixtureId}) -eq 1) 'Expected exactly one fixture request.'
    $entryId = Invoke-SqliteScalar "SELECT EntryId FROM laboratoryrequest WHERE CreatedByUserId=@id AND LaboratoryCode='LABSTOE' AND Specimen='Stool' AND DateTimeReleased IS NULL;" @{id=$fixtureId}
    Assert ($entryId -gt 0) 'Saved request identity/specimen/release state is wrong.'
    $patientId = Invoke-SqliteScalar 'SELECT PatientId FROM laboratoryrequest WHERE EntryId=@entry AND CreatedByUserId=@id;' @{entry=$entryId;id=$fixtureId}
    Assert ($patientId -ceq $previewPatientId) 'The previewed Patient ID was not the identifier assigned on submit.'
    Assert-PatientIdShape $patientId 'LABSTOE'
    $storedSerial = Invoke-SqliteScalar 'SELECT SerialNumber FROM laboratoryrequest WHERE EntryId=@entry;' @{entry=$entryId}
    Assert ([long]$storedSerial -eq $allocatedSerial) "The request stored serial $storedSerial instead of the allocated $allocatedSerial."
    Assert ((Invoke-SqliteScalar 'SELECT COALESCE(MAX(LastSerial), 0) FROM LaboratoryRequestSerial WHERE LaboratoryCode=@code;' @{code='LABSTOE'}) -ge [long]$storedSerial) 'The form counter did not record the issued serial.'
    $saved = ConvertFrom-Json (Invoke-SqliteScalar @'
SELECT json_group_array(json_object('RowNumber',RowNumber,'Test',Test,'Result',Result,'Section',Section,'Unit',Unit))
FROM (SELECT r.* FROM LaboratoryRequestResult r JOIN laboratoryrequest q ON q.EntryId=r.EntryId
      WHERE q.EntryId=@entry AND q.CreatedByUserId=@id ORDER BY r.RowNumber);
'@ @{entry=$entryId;id=$fixtureId})
    Assert ($saved.Count -eq $expected.Count -and $saved.Count -ge 7) "Saved row count $($saved.Count) differs from submitted count $($expected.Count)."
    $occultSaved = @($saved | Where-Object { $_.Test -ceq 'FECAL OCCULT BLOOD' })
    Assert ($occultSaved.Count -eq 1 -and $occultSaved[0].Result -ceq 'POSITIVE' -and $occultSaved[0].Unit -ceq '/lpf') 'Occult blood was not stored as POSITIVE with its /lpf unit.'
    $occultAt = [array]::IndexOf(@($saved.Test), 'FECAL OCCULT BLOOD')
    Assert ($occultAt -gt 0 -and @($saved.Test)[$occultAt - 1] -ceq 'DIRECT FECAL SMEAR') 'Occult blood is not stored directly after the primary smear.'
    $optionalStored = @($saved | Where-Object { $_.Test -ceq 'Smoke optional saved' })
    Assert ($optionalStored.Count -eq 1 -and $optionalStored[0].Unit -ceq '/lpf') 'Submitting with the /lpf unit untouched did not store it as shown.'
    for ($i = 0; $i -lt $saved.Count; $i++) {
        $section = if ($i -lt 2) { 'PHYSICAL EXAMINATION' } elseif ($expected[$i].Test -eq 'Smoke golden smear') { 'DIRECT FECAL SMEAR' } else { '' }
        Assert ($saved[$i].RowNumber -eq $i + 1 -and $saved[$i].Test -ceq $expected[$i].Test -and $saved[$i].Result -ceq $expected[$i].Result -and $saved[$i].Unit -ceq $expected[$i].Unit -and $saved[$i].Section -ceq $section) 'Saved TEST/result/section/unit/order mismatch.'
    }
    Check-Lab 'LABSTOE' $true; Wait-Lab 'LABSTOE'; Assert ((Top-Snapshot) -ceq $defaults) 'Submission did not reset Fecalysis drafts.'
    # The box still shows the submitted identifier until the async refresh lands, so wait for a different scrambled value.
    $nextPatientId = Wait-For {
        $text = Get-Value (Find-Id 'PatientIdInput')
        if ($text -cmatch '^MRHU-LABSTOE-[0-9A-Z]{6,}$' -and $text -cne $patientId) { $text }
    } 'Patient ID preview advanced past the submitted identifier'
    Assert-PatientIdShape $nextPatientId 'LABSTOE'
    Assert ((Get-PatientIdSegment $nextPatientId) -cne (Get-PatientIdSegment $patientId)) 'The preview after submit reused the submitted segment.'
    Assert ([long](Get-AllocatedSerial 'LABSTOE') -eq [long]$storedSerial + 1) "The form did not advance its high-water serial past $storedSerial."
    Write-Output "PASS Patient ID preview, assignment and advance: $patientId then $nextPatientId."
    Write-Output 'PASS Blank TEST rejected without persistence; native submit stores ordered custom rows and resets.'
    (Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    [void](Wait-For { $c = Find-Id 'EntriesStatusText'; $c -and $c.Current.Name -eq 'Ready' -and (Find-Id 'RefreshEntriesButton').Current.IsEnabled } 'entries loaded')
    Set-Value (Find-Id 'LabSearchInput') $patientId; Invoke-Id 'RefreshEntriesButton'
    [void](Wait-For { (Find-Id 'EntriesStatusText').Current.Name -eq 'Ready' -and (Find-Id 'RefreshEntriesButton').Current.IsEnabled } 'filtered entries loaded')
    $item = Wait-For { Find-Name $patientId (Find-Id 'LaboratoryEntriesList') } 'saved fixture entry'
    $selection = $null
    while ($item -and !$item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection)) { $item = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item) }
    Assert ($null -ne $selection) 'Saved entry is not selectable.'
    $selection.Select(); Invoke-Id 'ReprintPdfButton'
    try { [void](Wait-For { Find-Name 'Not Yet Released?' } 'release-before-preview prompt' 20) }
    catch { Write-DialogDump 'reprint'; Capture 'reprint-blocked'; throw }
    Invoke-Name 'Yes'
    Use-Window 'PrintReportButton'
    # The signatory prompt only appears on the first preview and can surface after the toolbar buttons are already in
    # the tree, so answer it inside the readiness wait instead of checking once.
    $ready = $false
    $previewTimer = [Diagnostics.Stopwatch]::StartNew()
    while (!$ready -and $previewTimer.Elapsed.TotalSeconds -lt 90) {
        if (Find-Name 'Available VALIDATOR?') { try { Invoke-Name 'No' } catch { Start-Sleep -Milliseconds 300 } }
        $ready = (Find-Id 'PrintReportButton').Current.IsEnabled -and (Find-Id 'SavePdfButton').Current.IsEnabled
        if (!$ready) { Start-Sleep -Milliseconds 400 }
    }
    if (!$ready) {
        $status = Find-Id 'ReportStatusText'
        if ($status) { Write-Output ('DUMP[preview] status: ' + $status.Current.Name) }
        Write-DialogDump 'preview'; Capture 'preview-stuck'; throw 'Timeout: preview never became ready'
    }
    Focus-Control (Find-Id 'PrintReportButton')
    Capture 'saved-report'
    Write-Output 'PASS Saved entry reopens in ready native PDF preview; screenshot available for visual inspection; no print invoked.'
} catch {
    Write-Output $_.ScriptStackTrace
    if ($window -and (Find-Id 'SubmitEntryButton')) { Capture 'failure' }
    throw
} finally {
    try {
        if ($process) {
            $process.Refresh()
            if (!$process.HasExited) { [void]$process.CloseMainWindow(); if (!$process.WaitForExit(5000)) { $process.Kill(); [void]$process.WaitForExit(5000) } }
            $process.Dispose()
        }
    } finally {
        if ($secret) { $secret.Dispose() }
        $password = $captcha = $null
        $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
        if ($ownsDirectory -and (Test-Path -LiteralPath $dataDirectory)) {
            # The preview hosts WebView2, whose browser process outlives the app for a moment and keeps a log file
            # inside this run directory. Only processes started against this run are stopped.
            $hosted = @(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" -ErrorAction SilentlyContinue |
                Where-Object { $_.CommandLine -and $_.CommandLine -clike ('*' + $runId + '*') })
            foreach ($orphan in $hosted) { try { Stop-Process -Id $orphan.ProcessId -Force -ErrorAction Stop } catch { } }
            $cleared = [Diagnostics.Stopwatch]::StartNew()
            while ($cleared.Elapsed.TotalSeconds -lt 15 -and (Test-Path -LiteralPath $dataDirectory)) {
                Remove-Item -LiteralPath $dataDirectory -Recurse -Force -ErrorAction SilentlyContinue
                if (Test-Path -LiteralPath $dataDirectory) { Start-Sleep -Milliseconds 500 }
            }
            if (Test-Path -LiteralPath $dataDirectory) { Write-Output "WARNING: WebView2 still locks the run directory: $dataDirectory" }
        }
    }
}
