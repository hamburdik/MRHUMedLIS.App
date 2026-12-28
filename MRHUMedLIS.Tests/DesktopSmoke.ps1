param(
    [Parameter(Mandatory)][int]$AppProcessId,
    [string]$ScreenshotDirectory,
    [switch]$CheckPendingSave
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
if ($ScreenshotDirectory) {
    Add-Type -TypeDefinition 'public static class DesktopFrameSync { [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush(); }'
}
$process = Get-Process -Id $AppProcessId
$window = [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
$expectedWindowTitle = 'Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' Laboratory Entry'
if ($window.Current.Name -ne $expectedWindowTitle) { throw 'Sign in as a temporary MLS/MT before running this test; no other rank opens the laboratory page.' }

function Find-Id($id, $parent = $window) {
    if ($parent -is [Collections.IDictionary]) { return $parent[$id] }
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Find-Name($name, $parent = $window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function Wait-For([scriptblock]$condition) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt 10)
    if (!$result) { throw 'Timed out waiting for a UI state change.' }
    $result
}
function Invoke-Control($control) { $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Set-Text($id, $value, $parent = $window) { (Wait-For { Find-Id $id $parent }).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value) }
function Get-Text($id, $parent = $window) {
    $control = Find-Id $id $parent
    if ($control) { $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
}
function Select-Combo($id, $value) {
    (Find-Id $id).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    # A category heading has the same Name as its dropdown item; select only selectable items.
    $item = Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.AndCondition]::new(
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $value),
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)))
    }
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For {
        $combo = Find-Id $id
        $combo -and $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed
    })
    [void](Wait-For { Find-Id 'ClearEntryButton' })
    Wait-ForRepaint
}
function Select-VisibleDate($id) {
    Invoke-Control (Find-Id $id)
    $calendar = Wait-For { Find-Id 'CalendarView' }
    $day = Wait-For { Find-Name '6' $calendar }
    $day.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-For { !(Find-Id 'CalendarView') })
}
function Set-Time($id, $hour, $minute) {
    $picker = Wait-For { Find-Id $id }
    $button = Wait-For { Find-Id 'FlyoutButton' $picker }
    Invoke-Control $button
    $hours = Wait-For { Find-Id 'HourLoopingSelector' }
    $minutes = Wait-For { Find-Id 'MinuteLoopingSelector' }
    (Find-Name $hour $hours).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    (Find-Name $minute $minutes).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Control (Find-Id 'AcceptButton')
    [void](Wait-For { !(Find-Id 'HourLoopingSelector') })
}
function Dismiss-Dialog($message) {
    [void](Wait-For { Find-Name $message })
    Invoke-Control (Find-Name 'OK')
    [void](Wait-For { !(Find-Name 'OK') })
}
function Capture($name) {
    if (!$ScreenshotDirectory) { return }
    if (!(Test-Path $ScreenshotDirectory -PathType Container)) { throw 'Screenshot directory must already exist.' }
    Wait-ForRepaint
    $frameResult = [DesktopFrameSync]::DwmFlush()
    if ($frameResult -ne 0) { throw "Desktop frame synchronization failed: $frameResult" }
    $r = $window.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$r.Width, [int]$r.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bitmap.Size)
        $bitmap.Save((Join-Path $ScreenshotDirectory $name))
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}

function Find-Ids($id, $parent = $window) {
    $parent.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Wait-ForRepaint {
    if (!$process.WaitForInputIdle(5000)) { throw 'The application did not become input-idle for repaint.' }
}
function Scroll-Form($percent) {
    $focusTarget = Wait-For { Find-Id 'SignOutButton' }
    $focusTarget.SetFocus()
    [void](Wait-For { $focusTarget.Current.HasKeyboardFocus })
    Wait-ForRepaint
    $scroll = (Find-Id 'FormScrollViewer').GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
    if ($scroll.Current.VerticallyScrollable) {
        [void](Wait-For {
            if ([Math]::Abs($scroll.Current.VerticalScrollPercent - $percent) -lt 1) { return $true }
            $scroll.SetScrollPercent(-1, $percent)
            return $false
        })
    }
    Wait-ForRepaint
}
function Get-SelectedCategory {
    $combo = Find-Id 'LaboratoryCodeInput'
    if (!$combo) { return $null }
    $selected = $combo.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
    if ($selected.Count -ne 1) { return $null }
    $selected[0].Current.Name
}
function Get-CategoryNames {
    $combo = Find-Id 'LaboratoryCodeInput'
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    try {
        $names = @(Wait-For {
            $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)
            $items = $combo.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
            if ($items.Count -eq 0) { $items = $window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition) }
            if ($items.Count -eq 8) { $items | ForEach-Object { $_.Current.Name } }
        })
        if (@($names | Select-Object -Unique).Count -ne 8) { throw 'Expected eight distinct named categories.' }
        foreach ($expected in $categoryCodes.Keys) {
            if ($names -cnotcontains $expected) { throw "LaboratoryCodeInput is missing category $expected." }
        }
        $names
    } finally {
        $expand.Collapse()
        [void](Wait-For { Find-Id 'SubmitEntryButton' })
        Wait-ForRepaint
    }
}
# The Patient ID segment is a Base36 scramble of the stored serial keyed by the database, so a script cannot predict
# its text. It can check the layout, that identifiers are never repeated, and that the form's high-water serial advances.
function Get-PatientIdPattern($code) { "^MRHU-$code-[0-9A-Z]{6,}$" }
function Get-PatientIdSegment($patientId) { @($patientId -split '-')[-1] }
function Get-AllocatedSerial($code) {
    # Mirrors the app: the highest serial ever issued for the form, live rows or counter table, plus one.
    Invoke-SqliteScalar @'
SELECT MAX(COALESCE((SELECT MAX(SerialNumber) FROM laboratoryrequest WHERE LaboratoryCode = @code), 0),
           COALESCE((SELECT MAX(LastSerial) FROM LaboratoryRequestSerial WHERE LaboratoryCode = @code), 0)) + 1;
'@ @{ code = $code }
}
function Assert-Preview($category) {
    if (!$categoryCodes.ContainsKey($category)) { throw "Unknown laboratory category: $category" }
    $input = Wait-For { Find-Id 'PatientIdInput' }
    if (!$input.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.IsReadOnly) {
        throw 'The generated Patient ID must be read-only.'
    }
    # Preview generation is asynchronous; do not require text immediately after selection/reset.
    [void](Wait-For { (Get-Text 'PatientIdInput') -cmatch (Get-PatientIdPattern $categoryCodes[$category]) })
}
function Assert-SingleCategory($category) {
    if (@(Find-Ids 'LaboratorySectionTitle').Count -ne 1) { throw "Expected one active laboratory section for $category." }
    $expectedTitle = "$category $([char]0x2022) $($categoryCodes[$category])"
    if ((Get-SelectedCategory) -ne $category -or (Find-Id 'LaboratorySectionTitle').Current.Name -ne $expectedTitle) {
        throw "Selected category and laboratory section title do not match $expectedTitle."
    }
    if (@(Find-Ids 'TestInput').Count -eq 0) {
        throw "The active laboratory has no result editors: $category"
    }
}
function Set-ResultsVisible([bool]$visible) {
    $toggle = (Wait-For { Find-Id 'ResultsToggle' }).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $state = if ($visible) { [Windows.Automation.ToggleState]::On } else { [Windows.Automation.ToggleState]::Off }
    if ($toggle.Current.ToggleState -ne $state) { $toggle.Toggle() }
    [void](Wait-For { $toggle.Current.ToggleState -eq $state })
    Scroll-Form 100
    [void](Wait-For {
        $editors = @(Find-Ids 'TestInput')
        if ($visible) { $editors.Count -gt 0 }
        else { @($editors | Where-Object { !$_.Current.IsOffscreen }).Count -eq 0 }
    })
    if (!$visible -and @(Find-Ids 'TestInput' | Where-Object { !$_.Current.IsOffscreen }).Count -ne 0) {
        throw 'Result editors remain visible while ResultsToggle is off.'
    }
}
function Select-Laboratory($category) {
    Scroll-Form 0
    Select-Combo 'LaboratoryCodeInput' $category
    [void](Wait-For { (Get-SelectedCategory) -eq $category })
    Assert-Preview $category
    Set-ResultsVisible $true
    [void](Wait-For { (Find-Id 'LaboratorySectionTitle').Current.Name -eq "$category $([char]0x2022) $($categoryCodes[$category])" })
    Assert-SingleCategory $category
}
function Get-ResultRows {
    $ids = @('TestInput','ResultInput','ReferenceRangeInput','LowerLimitInput','UpperLimitInput','ComparisonText','DeleteRowButton')
    $snapshot = Wait-For {
        $columns = @{}
        foreach ($id in $ids) { $columns[$id] = @(Find-Ids $id) }
        $count = $columns['TestInput'].Count
        foreach ($id in $ids) {
            if ($columns[$id].Count -ne $count) { return $null }
        }
        if (@(Find-Ids 'TestInput').Count -ne $count) { return $null }
        @{ Columns = $columns; Count = $count }
    }
    # WinUI layout panels have no UIA peers; each editor column follows the same template order.
    for ($index = 0; $index -lt $snapshot.Count; $index++) {
        $row = @{}
        foreach ($id in $ids) { $row[$id] = $snapshot.Columns[$id][$index] }
        $row
    }
}
function Get-RowsSnapshot {
    $values = @(foreach ($row in @(Get-ResultRows)) {
        [ordered]@{
            Test = Get-Text 'TestInput' $row
            Result = Get-Text 'ResultInput' $row
            Reference = Get-Text 'ReferenceRangeInput' $row
            Lower = Get-Text 'LowerLimitInput' $row
            Upper = Get-Text 'UpperLimitInput' $row
        }
    })
    ConvertTo-Json -InputObject $values -Depth 3 -Compress
}
function Add-BlankRow {
    $count = @(Get-ResultRows).Count
    Invoke-Control (Wait-For { Find-Id 'AddRowButton' })
    [void](Wait-For { @(Get-ResultRows).Count -eq $count + 1 })
    $row = @(Get-ResultRows)[-1]
    foreach ($id in 'TestInput', 'ResultInput', 'ReferenceRangeInput', 'LowerLimitInput', 'UpperLimitInput') {
        if ((Get-Text $id $row) -ne '') { throw "AddRowButton did not create a blank $id." }
    }
    $row
}
function Assert-Comparison($row, $expected) {
    [void](Wait-For { (Find-Id 'ComparisonText' $row).Current.Name -eq $expected })
    if ((Get-Text 'ReferenceRangeInput' $row) -ne 'UI numeric reference') {
        throw 'Numeric comparison changed the user-entered reference text.'
    }
}
function Assert-EmptyPatientFields {
    foreach ($id in $patientFields) {
        if ((Get-Text $id) -ne '') { throw "Patient/request field was not reset: $id" }
    }
    if ((Get-Text 'AgeInput') -ne ([string][char]0x2014)) { throw 'Calculated age was not reset.' }
}
function Assert-AllDraftsReset {
    Set-ResultsVisible $true
    foreach ($category in $categoryNames) {
        Select-Laboratory $category
        [void](Wait-For { (Get-RowsSnapshot) -eq $baselineRows[$category] })
    }
    Select-Laboratory 'CLINICAL CHEMISTRY'
    Assert-EmptyPatientFields
}

# The header names the person entering the request by complete name only, so the account is resolved back from the directory.
$headerText = (Wait-For { Find-Id 'EnteredByText' }).Current.Name
if ($headerText -notmatch ':\s*(\S.*?)\s*$') { throw "The person entering the request was not named: $headerText" }
$creatorName = $Matches[1]
$creatorRow = Invoke-SqliteScalar @'
SELECT Id || '|' || Username FROM Users
WHERE trim(trim(FirstName) || ' ' || CASE WHEN trim(COALESCE(MiddleName, '')) = '' THEN '' ELSE trim(MiddleName) || ' ' END || trim(LastName)) = @name;
'@ @{ name = $creatorName }
if (!$creatorRow) { throw "Signed-in name was not found in the directory: $creatorName" }
$creatorParts = "$creatorRow".Split('|')
$creatorId = [int]$creatorParts[0]
$creatorUsername = $creatorParts[1]
if ($window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, "USER ID: $creatorId"))) {
    throw 'The laboratory entry page still shows the numeric USER ID.'
}
$patientFields = @('PatientFirstNameInput', 'PatientMiddleNameInput', 'PatientLastNameInput', 'PatientSuffixInput', 'PatientAddressInput', 'PhysicianIdInput', 'SpecimenInput')
$categoryCodes = @{
    'CLINICAL CHEMISTRY' = 'LABCLCH'
    'RAPID SYPHILIS' = 'LABIMSER'
    'MATERNAL HEALTH PROGRAM' = 'LABMAHP'
    'COMMUNICABLE DISEASE PROGRAM' = 'LABCODP'
    'HEMATOLOGY' = 'LABHEMA'
    'ACID-FAST STAINING FOR SKIN SLIT SMEAR' = 'LABASSS'
    'STOOL EXAM' = 'LABSTOE'
    'URINALYSIS' = 'LABURIA'
}
$baselineRows = @{}

Scroll-Form 0
Select-Combo 'LaboratoryCodeInput' 'CLINICAL CHEMISTRY'
Invoke-Control (Wait-For { Find-Id 'ClearEntryButton' })
[void](Wait-For { (Get-Text 'PatientFirstNameInput') -eq '' })
Assert-EmptyPatientFields
Scroll-Form 0
if ((Get-SelectedCategory) -ne 'CLINICAL CHEMISTRY') { throw 'The default category is not CLINICAL CHEMISTRY.' }
Assert-Preview 'CLINICAL CHEMISTRY'
$left = (Find-Id 'PatientAddressInput').Current.BoundingRectangle
$right = (Find-Id 'SpecimenInput').Current.BoundingRectangle
if ($right.Left -lt $left.Right) { throw 'The patient and request columns overlap.' }
if (!(Find-Name 'MALUNGON RHU CLINICAL LABORATORY')) { throw 'Workbook header is missing.' }
$categoryNames = @(Get-CategoryNames)

Invoke-Control (Wait-For { Find-Id 'SubmitEntryButton' })
[void](Wait-For { Find-Name 'Check Entry' })
$validation = Wait-For {
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $texts | Where-Object { $_.Current.Name -match '(?i)please fill in' } | Select-Object -First 1
}
$message = $validation.Current.Name
if ($message -match '(?i)patient ID' -or $message -notmatch '(?i)name' -or $message -notmatch '(?i)address' -or $message -notmatch '(?i)physician' -or $message -notmatch '(?i)specimen') {
    throw "Unexpected required-field validation: $message"
}
Dismiss-Dialog $message
[void](Wait-For { (Find-Id 'SubmitEntryButton').Current.IsEnabled -and (Find-Id 'FormScrollViewer').Current.IsEnabled })
Write-Output 'PASS required-field validation without an editable patient ID'

# Verify every ItemsSource Name against its expected code, title, and independent tentative sequence.
foreach ($category in $categoryNames) {
    Select-Laboratory $category
    if (@(Get-ResultRows).Count -eq 0) { throw "Category has no editable starter rows: $category" }
    $baselineRows[$category] = Get-RowsSnapshot
    Set-ResultsVisible $false
    Set-ResultsVisible $true
    Assert-SingleCategory $category
    if ((Get-RowsSnapshot) -ne $baselineRows[$category]) { throw "Collapse/reopen changed the $category draft." }
    if ($category -ne 'CLINICAL CHEMISTRY') {
        $draft = Add-BlankRow
        Set-Text 'TestInput' "UI draft - $category" $draft
        Set-Text 'ResultInput' 'UNSAVED CATEGORY DRAFT' $draft
        Set-Text 'ReferenceRangeInput' 'UI other category reference' $draft
    }
    Write-Output "PASS category '$category', title, preview code '$($categoryCodes[$category])', and collapse/reopen"
}
Select-Laboratory 'CLINICAL CHEMISTRY'
if (!(@(Get-ResultRows) | Where-Object { (Get-Text 'TestInput' $_) -eq 'SGPT/ALT' })) { throw 'Chemistry starter table is missing SGPT/ALT.' }
Write-Output 'PASS workbook header, chemistry table, column separation, and all eight separate categories'

$chemistryRow = @(Get-ResultRows)[0]
Set-Text 'ReferenceRangeInput' 'UI numeric reference' $chemistryRow
Set-Text 'LowerLimitInput' '1' $chemistryRow
Set-Text 'UpperLimitInput' '10' $chemistryRow
Set-Text 'ResultInput' '5' $chemistryRow
Assert-Comparison $chemistryRow 'Within entered range'
Set-Text 'ResultInput' '11' $chemistryRow
Assert-Comparison $chemistryRow 'Above entered range'
$custom = Add-BlankRow
Set-Text 'TestInput' 'UI custom test' $custom
Set-Text 'ResultInput' 'Reactive' $custom
Set-Text 'ReferenceRangeInput' 'UI qualitative reference' $custom
$discard = Add-BlankRow
Set-Text 'TestInput' 'UI delete this row' $discard
$count = @(Get-ResultRows).Count
Invoke-Control (Find-Id 'DeleteRowButton' $discard)
[void](Wait-For { @(Get-ResultRows).Count -eq $count - 1 })
if (@(Get-ResultRows | Where-Object { (Get-Text 'TestInput' $_) -eq 'UI delete this row' }).Count -ne 0) { throw 'Deleted row is still present.' }
$chemistryDraft = Get-RowsSnapshot

Select-Laboratory 'URINALYSIS'
$urinalysisDraft = Get-RowsSnapshot
if (@(Get-ResultRows | Where-Object { (Get-Text 'TestInput' $_) -eq 'UI custom test' }).Count -ne 0) { throw 'Chemistry rows leaked into urinalysis.' }
if (@(Get-ResultRows | Where-Object { (Get-Text 'TestInput' $_) -eq 'UI draft - URINALYSIS' }).Count -ne 1) { throw 'The separate urinalysis draft was lost.' }
Select-Laboratory 'CLINICAL CHEMISTRY'
if ((Get-RowsSnapshot) -ne $chemistryDraft) { throw 'Switching categories lost chemistry edits.' }
$custom = @(Get-ResultRows | Where-Object { (Get-Text 'TestInput' $_) -eq 'UI custom test' })
if ($custom.Count -ne 1 -or (Get-Text 'ResultInput' $custom[0]) -ne 'Reactive' -or (Get-Text 'ReferenceRangeInput' $custom[0]) -ne 'UI qualitative reference' -or (Get-Text 'LowerLimitInput' $custom[0]) -ne '' -or (Get-Text 'UpperLimitInput' $custom[0]) -ne '') {
    throw 'The qualitative custom row or its blank numeric limits did not survive category switching.'
}
Set-ResultsVisible $false
Set-ResultsVisible $true
if ((Get-RowsSnapshot) -ne $chemistryDraft) { throw 'Collapse/reopen lost edited chemistry rows.' }
Select-Laboratory 'URINALYSIS'
if ((Get-RowsSnapshot) -ne $urinalysisDraft) { throw 'Switching back lost the separate urinalysis draft.' }
Select-Laboratory 'CLINICAL CHEMISTRY'
Write-Output 'PASS editable result/limits, comparisons, unchanged reference text, add/delete rows, and separate persistent drafts'

Scroll-Form 0
Set-Text 'PatientFirstNameInput' 'Sample'
Set-Text 'PatientMiddleNameInput' 'Middle'
Set-Text 'PatientLastNameInput' 'Patient'
Set-Text 'PatientSuffixInput' 'Jr.'
Set-Text 'PatientAddressInput' 'Test address, Malungon'
Set-Text 'PhysicianIdInput' 'TEST-MD-001'
Set-Text 'SpecimenInput' "Serum - UI verification sample`nFree-text specimen detail"
Select-VisibleDate 'DateOfBirthInput'
if ((Get-Text 'AgeInput') -eq ([string][char]0x2014)) { throw 'Selecting a date of birth should calculate age.' }
Select-Combo 'SexInput' 'Female'
Select-Combo 'CivilStatusInput' 'Single'
Select-VisibleDate 'ReceivedDateInput'
Set-Time 'ReceivedTimeInput' '9' '15'
if ((Find-Id 'ReleasedDateInput') -or (Find-Id 'ReleasedTimeInput')) { throw 'The entry form must not accept a release date/time before Save Edit Released Date/Time.' }
Write-Output 'PASS split names, date selection, age calculation, dropdowns, editable receipt date/time, and no release inputs on entry'
Scroll-Form 0
Capture 'lab-entry-filled.png'
Scroll-Form 100
Capture 'lab-entry-chemistry.png'
Assert-SingleCategory 'CLINICAL CHEMISTRY'
Assert-Preview 'CLINICAL CHEMISTRY'
$previewPatientId = Get-Text 'PatientIdInput'
$allocatedSerial = [long](Get-AllocatedSerial 'LABCLCH')
if ((Get-RowsSnapshot) -ne $chemistryDraft) { throw 'Chemistry draft changed before submission.' }
$submittedResultRowCount = @(Get-ResultRows).Count

$lockProcess = $null
try {
    if ($CheckPendingSave) {
        if ((Invoke-SqliteScalar 'SELECT Id FROM Users WHERE Id=@id AND Username=@name;' @{id=$creatorId;name=$creatorUsername}) -ne $creatorId) {
            throw 'The temporary creator account was not found.'
        }
        $lockProcess = Start-SqliteWriteLock
    }
    Invoke-Control (Wait-For { Find-Id 'SubmitEntryButton' })
    if ($CheckPendingSave) {
        [void](Wait-For { !(Find-Id 'SubmitEntryButton').Current.IsEnabled })
        if ((Find-Id 'FormScrollViewer').Current.IsEnabled) { throw 'The form remains editable during submission.' }
        if ((Find-Id 'ClearEntryButton').Current.IsEnabled) { throw 'Clear Entry remains enabled during submission.' }
        if ((Find-Name 'Sign out').Current.IsEnabled) { throw 'Sign out remains enabled during submission.' }
        [void]$process.CloseMainWindow()
        Wait-ForRepaint
        $process.Refresh()
        if ($process.MainWindowTitle -ne $expectedWindowTitle) { throw 'A pending submission window was allowed to close.' }
        Write-Output 'PASS pending save locks inputs/clear/sign-out and prevents window closure'
    }
} finally {
    if ($lockProcess) { Stop-SqliteWriteLock $lockProcess }
}
$confirmation = Wait-For {
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $texts | Where-Object { $_.Current.Name -like 'Laboratory Request Number:*was saved successfully*' } | Select-Object -First 1
}
$successText = $confirmation.Current.Name
Write-Output $successText
if ($successText -notmatch 'Laboratory Request Number:\s*(?<RequestId>\d+)\b') { throw 'Success confirmation did not contain the laboratory request number.' }
$savedRequestId = [long]$Matches['RequestId']
if ($successText -notmatch '(?i)Patient ID\s*:\s*(?<PatientId>MRHU-LABCLCH-[0-9A-Z]{6,})\b') { throw 'Success confirmation did not contain the finalized Patient ID.' }
$savedPatientId = $Matches['PatientId']
if ($successText -cnotmatch "Entered by:\s*$([regex]::Escape($creatorName))\b") { throw 'Success confirmation did not name the person who entered the request.' }
if (@($savedPatientId -split '-').Count -ne 3) { throw "Saved Patient ID is not one scrambled serial segment: $savedPatientId" }
$storedSerial = Invoke-SqliteScalar 'SELECT SerialNumber FROM laboratoryrequest WHERE EntryId = @id AND PatientId = @patient AND CreatedByUserId = @user AND DateTimeReleased IS NULL;' @{ id = $savedRequestId; patient = $savedPatientId; user = $creatorId }
if ([long]$storedSerial -ne $allocatedSerial) { throw "The saved request is missing, stored serial $storedSerial instead of the allocated $allocatedSerial, or was released at entry time." }
if ($savedPatientId -cne $previewPatientId) { throw "The saved Patient ID $savedPatientId does not match the previewed $previewPatientId." }
Write-Output "SAVED_REQUEST_ID=$savedRequestId"
Write-Output "SAVED_PATIENT_ID=$savedPatientId"
Write-Output "SAVED_USER_ID=$creatorId"
Write-Output 'SAVED_LABORATORY_CODE=LABCLCH'
Write-Output "SUBMITTED_RESULT_ROW_COUNT=$submittedResultRowCount"
Write-Output 'SQL check: only CLINICAL CHEMISTRY results, with result 11/limits 1 and 10/UI numeric reference plus UI custom test/Reactive/UI qualitative reference/empty limits; no UI draft - * or UI delete this row.'
Invoke-Control (Find-Name 'OK')
[void](Wait-For { !(Find-Name 'OK') })
[void](Wait-For { (Get-Text 'PatientFirstNameInput') -eq '' -and (Find-Id 'SubmitEntryButton').Current.IsEnabled })
Assert-EmptyPatientFields
if ((Get-SelectedCategory) -ne 'CLINICAL CHEMISTRY') { throw 'Submission did not reset the selected category.' }
Assert-Preview 'CLINICAL CHEMISTRY'
$nextPatientId = Get-Text 'PatientIdInput'
if ((Get-PatientIdSegment $nextPatientId) -ceq (Get-PatientIdSegment $savedPatientId)) { throw "The next preview repeated the issued segment: $nextPatientId" }
if ([long](Get-AllocatedSerial 'LABCLCH') -ne $allocatedSerial + 1) { throw "The next preview did not advance the form serial past $allocatedSerial." }
Assert-AllDraftsReset
Write-Output 'PASS real current-category submission, scrambled Base36 Patient ID, entered-by name, unreleased save, incremented preview, cleared split names, and reset of all eight drafts'

Scroll-Form 0
foreach ($id in $patientFields) { Set-Text $id 'CLEAR-ME' }
Set-ResultsVisible $true
$row = @(Get-ResultRows)[0]
Set-Text 'TestInput' 'CLEAR-ME chemistry' $row
Set-Text 'ResultInput' '99' $row
Set-Text 'ReferenceRangeInput' 'CLEAR-ME reference' $row
Set-Text 'LowerLimitInput' '100' $row
Set-Text 'UpperLimitInput' '200' $row
$row = Add-BlankRow
Set-Text 'TestInput' 'UI clear chemistry' $row
Select-Laboratory 'URINALYSIS'
$row = @(Get-ResultRows)[0]
Set-Text 'TestInput' 'CLEAR-ME urinalysis' $row
Set-Text 'ResultInput' 'CLEAR-ME result' $row
Set-ResultsVisible $false
Invoke-Control (Wait-For { Find-Id 'ClearEntryButton' })
[void](Wait-For { (Get-Text 'PatientFirstNameInput') -eq '' })
Assert-EmptyPatientFields
Assert-AllDraftsReset
Assert-Preview 'CLINICAL CHEMISTRY'
if ((Get-Text 'PatientIdInput') -cne $nextPatientId) { throw 'Clear Entry consumed a laboratory request number or serial.' }
Scroll-Form 0
Write-Output 'PASS Clear Entry resets split names/specimen and every row draft, including hidden/non-selected edits, without consuming an ID'
Write-Output "Remove only request #$savedRequestId with PatientId '$savedPatientId' and temporary USER ID $creatorId after inspecting stored values."
