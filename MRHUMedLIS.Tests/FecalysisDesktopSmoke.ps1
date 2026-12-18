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
function Use-Window($id) {
    $script:window = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))
        foreach ($candidate in $windows) { if (Find-Id $id $candidate) { return $candidate } }
    } "own window containing $id" 60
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
function Focus-Control($control) {
    Assert ($null -ne $control -and $window.Current.ProcessId -eq $process.Id) 'Refusing to focus a missing control or unrelated window.'
    $window.SetFocus()
    [void][FecalysisNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle)
    [void](Wait-For { [FecalysisNative]::GetForegroundWindow() -eq [IntPtr]$window.Current.NativeWindowHandle } 'own window foreground')
    $form = Find-Id 'FormScrollViewer'
    if ($control.Current.IsOffscreen -and $form) {
        $outside = Find-Id 'SignOutButton'
        $outside.SetFocus()
        [void](Wait-For { $outside.Current.HasKeyboardFocus } 'focus outside scrolling form')
        $scroll = $form.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) {
            for ($percent = 0; $percent -le 100; $percent += 2) {
                $before = $scroll.Current.VerticalScrollPercent
                $scroll.SetScrollPercent(-1, $percent)
                [void][FecalysisNative]::DwmFlush()
                if ([Math]::Abs($before - $percent) -gt 0.5) {
                    [void](Wait-For { !$control.Current.IsOffscreen -or [Math]::Abs($scroll.Current.VerticalScrollPercent - $before) -gt 0.1 } 'scroll position applied')
                }
                if (!$control.Current.IsOffscreen) { break }
            }
        }
    }
    [void](Wait-For { !$control.Current.IsOffscreen } ("control scrolled into view: " + $control.Current.AutomationId))
    if ($control.Current.IsKeyboardFocusable) {
        $control.SetFocus()
        [void](Wait-For {
            $focused = [Windows.Automation.AutomationElement]::FocusedElement
            while ($focused) {
                if ([Windows.Automation.Automation]::Compare($focused, $control)) { return $true }
                $focused = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($focused)
            }
        } 'control received focus')
    }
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
}
function Wait-Lab($code) {
    [void](Wait-For { $c = Find-Id 'LaboratorySectionTitle'; $c -and $c.Current.Name.EndsWith($code) } 'active laboratory')
}
function Edit-Lab($name, $code) {
    $radio = Wait-For { Find-Name $name (Find-Id 'EditLabInput') } 'edit laboratory radio'
    $radio.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-Lab $code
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
function Add-Row {
    $count = @(Rows).Count
    Invoke-Id 'AddFecalSmearButton'
    [void](Wait-For { @(Find-Ids 'TestInput').Count -eq $count + 1 } 'new smear row')
    $rows = @(Rows); $new = $rows[-2]
    Assert ((Get-Value $rows[-1].Test) -ceq 'CELL STRUCTURE' -and (Get-Value $new.Test) -ceq '') 'Added TEST is not blank immediately before CELL STRUCTURE.'
    [void](Wait-For { $new.Test.Current.HasKeyboardFocus -and !$new.Test.Current.IsOffscreen } 'new TEST automatically focused and scrolled')
    Assert (!(Value-Pattern $new.Test).Current.IsReadOnly -and (Get-Value $new.Choice) -ceq '' -and (Get-Value $new.Unit) -ceq '/lpf') 'New smear editability/defaults are wrong.'
    Assert ($new.Remove -and !$new.Remove.Current.IsOffscreen) 'New smear has no visible Remove entry button.'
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
try {
    Assert (!(Test-Path -LiteralPath $dataDirectory)) 'Temporary directory unexpectedly already exists.'
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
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
    Invoke-Id 'LoginButton'; Use-Window 'SubmitEntryButton'
    $password = $captcha = $null
    Assert (!(Find-Id 'PregnancyStatusInput') -or (Find-Id 'PregnancyStatusInput').Current.IsOffscreen) 'Pregnancy appears before Gender is selected.'
    Select-Combo 'SexInput' 'Female'; Select-Combo 'PregnancyStatusInput' 'Unknown'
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
    Focus-Control (Find-Id 'LaboratoryCode_LABGRAM'); Capture 'selection-list'
    foreach ($code in ($codes | Where-Object { $_ -ne 'LABSTOE' })) {
        Check-Lab $code $true; Wait-Lab $code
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
    Check-Lab 'LABSTOE' $true; Wait-Lab 'LABSTOE'
    [void](Wait-For { @(Find-Ids 'TestInput').Count -eq 5 } 'five default rows')
    $defaults = Snapshot
    Assert (((Rows | ForEach-Object { Get-Value $_.Test }) -join '|') -ceq 'Color|Consistency|DIRECT FECAL SMEAR|DIRECT FECAL SMEAR (additional)|CELL STRUCTURE') 'Unexpected Fecalysis defaults/order.'
    foreach ($row in @(Rows)) {
        $optional = (Get-Value $row.Test) -ceq 'DIRECT FECAL SMEAR (additional)'
        Assert ((Value-Pattern $row.Test).Current.IsReadOnly -eq !$optional) 'Incorrect TEST read-only state.'
        Focus-Control $row.Test
        if ($optional) {
            Assert ($null -ne $row.Remove) 'Optional TEST row needs a Remove entry button.'
            Focus-Control $row.Remove
        } else { Assert (!$row.Remove -or $row.Remove.Current.IsOffscreen) 'Fixed TEST row exposes Remove entry.' }
        Assert (!(Value-Pattern $row.Choice).Current.IsReadOnly) 'Result combo must be editable.'
        if ((Get-Value $row.Test) -like 'DIRECT FECAL SMEAR*') { Assert ((Get-Value $row.Unit) -ceq '/lpf') 'Smear unit must be /lpf.' }
    }
    Focus-Control (Find-Id 'AddFecalSmearButton')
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
    Invoke-Control $first.Remove
    [void](Wait-For { @(Rows).Count -eq 6 } 'added row removed')
    Assert (@(Rows | Where-Object { (Get-Value $_.Test) -ceq 'Smoke ova' }).Count -eq 0) 'DataContext removal deleted the wrong row.'
    $draft = Snapshot
    Check-Lab 'LABURIA' $true; Wait-Lab 'LABURIA'
    Assert (@(Find-Ids 'TestInput' | Where-Object { (Get-Value $_) -like 'Smoke*' }).Count -eq 0) 'Fecalysis TEST names leaked into urinalysis.'
    Assert (@(Find-Ids 'ResultChoiceInput' | Where-Object { (Get-Value $_) -match 'finding' }).Count -eq 0) 'Fecalysis results leaked into urinalysis.'
    Set-Value (Find-Id 'ResultChoiceInput') 'Urine-only smoke finding'
    Edit-Lab 'FECALYSIS' 'LABSTOE'; Assert ((Snapshot) -ceq $draft) 'Edit radio lost Fecalysis draft.'
    Edit-Lab 'URINALYSIS' 'LABURIA'
    Assert ((Get-Value (Find-Id 'ResultChoiceInput')) -ceq 'Urine-only smoke finding') 'Edit radio lost the independent urinalysis draft.'
    Check-Lab 'LABSTOE' $false; Check-Lab 'LABSTOE' $true; Wait-Lab 'LABSTOE'
    Assert ((Snapshot) -ceq $draft) 'Uncheck/recheck lost Fecalysis draft.'
    Check-Lab 'LABURIA' $false
    Invoke-Control (Row 'Smoke optional renamed').Remove
    [void](Wait-For { @(Rows).Count -eq 5 } 'predefined optional row removed')
    Assert ((Get-Value (Row 'DIRECT FECAL SMEAR').Test) -ceq 'DIRECT FECAL SMEAR' -and (Get-Value (Row 'CELL STRUCTURE').Test) -ceq 'CELL STRUCTURE') 'Fixed rows were removed.'
    Invoke-Id 'ClearEntryButton'
    [void](Wait-For { (Get-Value (Find-Id 'PatientIdInput')) -eq '' } 'clear completed')
    foreach ($code in $codes) { Assert ((Find-Id "LaboratoryCode_$code").GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::Off) 'Clear did not reset the selectors.' }
    Check-Lab 'LABURIA' $true; Wait-Lab 'LABURIA'
    Assert ((Get-Value (Find-Id 'ResultChoiceInput')) -ceq '') 'Clear retained an unchecked laboratory draft.'
    Check-Lab 'LABURIA' $false; Check-Lab 'LABSTOE' $true; Wait-Lab 'LABSTOE'
    Assert ((Snapshot) -ceq $defaults) 'Clear did not restore five default rows and empty results.'
    Write-Output 'PASS Editable TEST rows, suggestions/custom typing, targeted removal, draft isolation and clear.'
    Set-Value (Find-Id 'PatientFirstNameInput') 'Synthetic'; Set-Value (Find-Id 'PatientLastNameInput') 'Fecalysis'
    Set-Value (Find-Id 'BarangayInput') 'Smoke Barangay'
    Assert ((Get-Value (Find-Id 'MunicipalityInput')) -ceq 'Malungon') 'Default municipality changed.'
    Focus-Control (Find-Id 'DateOfBirthInput'); Invoke-Id 'DateOfBirthInput'
    $calendar = Wait-For { Find-Id 'CalendarView' } 'DOB calendar'
    $day = [string][Math]::Min(6, [DateTime]::Today.Day)
    (Find-Name $day $calendar).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { !(Find-Id 'CalendarView') } 'DOB selected')
    Select-Combo 'SexInput' 'Female'; Select-Combo 'CivilStatusInput' 'Single'
    Set-Value (Find-Id 'PhysicianIdInput') 'SMOKE-MD'; Select-Combo 'SpecimenTypeInput' 'Stool'
    Focus-Control (Find-Id 'AddFecalSmearButton')
    $primary = Row 'DIRECT FECAL SMEAR'; Set-Value $primary.Unit '/hpf'; Set-Value $primary.Choice 'Primary saved finding'
    $optional = Row 'DIRECT FECAL SMEAR (additional)'; Set-Value $optional.Test 'Smoke optional saved'; Set-Value $optional.Choice 'Optional saved finding'; Set-Value $optional.Unit ''
    $blank = Add-Row; Invoke-Id 'SubmitEntryButton'
    [void](Wait-For { Find-Name 'Every row needs a test name.' } 'blank TEST validation dialog')
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE CreatedByUserId=@id;' @{id=$fixtureId}) -eq 0) 'Invalid TEST persisted a laboratory request.'
    Invoke-Name 'OK'; [void](Wait-For { (Find-Id 'SubmitEntryButton').Current.IsEnabled } 'validation dismissed')
    Set-Value $blank.Test 'Smoke golden smear'; Set-Value $blank.Choice 'Golden custom finding'
    $expected = ConvertFrom-Json (Snapshot)
    Invoke-Id 'SubmitEntryButton'; [void](Wait-For { Find-Name 'Entry Submitted' } 'native successful submission')
    Invoke-Name 'OK'; [void](Wait-For { (Get-Value (Find-Id 'PatientFirstNameInput')) -eq '' -and (Find-Id 'SubmitEntryButton').Current.IsEnabled } 'post-submit reset')
    Assert ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE CreatedByUserId=@id;' @{id=$fixtureId}) -eq 1) 'Expected exactly one fixture request.'
    $entryId = Invoke-SqliteScalar "SELECT EntryId FROM laboratoryrequest WHERE CreatedByUserId=@id AND LaboratoryCode='LABSTOE' AND Specimen='Stool' AND DateTimeReleased IS NULL;" @{id=$fixtureId}
    Assert ($entryId -gt 0) 'Saved request identity/specimen/release state is wrong.'
    $patientId = Invoke-SqliteScalar 'SELECT PatientId FROM laboratoryrequest WHERE EntryId=@entry AND CreatedByUserId=@id;' @{entry=$entryId;id=$fixtureId}
    $saved = ConvertFrom-Json (Invoke-SqliteScalar @'
SELECT json_group_array(json_object('RowNumber',RowNumber,'Test',Test,'Result',Result,'Section',Section,'Unit',Unit))
FROM (SELECT r.* FROM LaboratoryRequestResult r JOIN laboratoryrequest q ON q.EntryId=r.EntryId
      WHERE q.EntryId=@entry AND q.CreatedByUserId=@id ORDER BY r.RowNumber);
'@ @{entry=$entryId;id=$fixtureId})
    Assert ($saved.Count -eq $expected.Count -and $saved.Count -eq 6) "Saved row count $($saved.Count) differs from submitted count $($expected.Count)."
    for ($i = 0; $i -lt $saved.Count; $i++) {
        $section = if ($i -lt 2) { 'PHYSICAL EXAMINATION' } elseif ($expected[$i].Test -eq 'Smoke golden smear') { 'DIRECT FECAL SMEAR' } else { '' }
        Assert ($saved[$i].RowNumber -eq $i + 1 -and $saved[$i].Test -ceq $expected[$i].Test -and $saved[$i].Result -ceq $expected[$i].Result -and $saved[$i].Unit -ceq $expected[$i].Unit -and $saved[$i].Section -ceq $section) 'Saved TEST/result/section/unit/order mismatch.'
    }
    Check-Lab 'LABSTOE' $true; Wait-Lab 'LABSTOE'; Assert ((Snapshot) -ceq $defaults) 'Submission did not reset Fecalysis drafts.'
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
    [void](Wait-For { Find-Name 'Not yet released?' } 'release-before-preview prompt'); Invoke-Name 'Yes'
    Use-Window 'PrintReportButton'
    [void](Wait-For { Find-Name 'Available VALIDATOR?' } 'validator prompt' 60); Invoke-Name 'No'
    [void](Wait-For { (Find-Id 'PrintReportButton').Current.IsEnabled -and (Find-Id 'SavePdfButton').Current.IsEnabled } 'preview ready' 60)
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
        if ($ownsDirectory -and (Test-Path -LiteralPath $dataDirectory)) { Remove-Item -LiteralPath $dataDirectory -Recurse -Force }
    }
}
