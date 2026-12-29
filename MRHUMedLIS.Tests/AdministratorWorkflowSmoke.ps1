param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$AppPath = ''
)
# A mandatory parameter is bound before the script scope exists, so $PSScriptRoot is still empty inside a default.
if (!$AppPath) { $AppPath = Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe' }
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
if (!(Test-Path $OutputDirectory -PathType Container)) { throw 'Output directory must exist.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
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
Add-Type -TypeDefinition 'public static class AdminFrameSync { [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush(); [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr hWnd, uint Msg, System.IntPtr wParam, System.IntPtr lParam); }'
$fixture = 'adminui_' + [Guid]::NewGuid().ToString('N').Substring(0,16)
$password = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
$newPassword = 'New!26-' + [Guid]::NewGuid().ToString('N')
$hash = [BCrypt.Net.BCrypt]::HashPassword($password, 12)
$users = @{}
$entryId = $null
$process = $null
$fixturePdfs = [Collections.Generic.List[string]]::new()
$fixtureFolders = @()
$exitFailure = $null
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$dataDirectory = Join-Path ([IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')) ('MRHUAdminWorkflow_' + [Guid]::NewGuid().ToString('N'))
$ownsDirectory = $false
function Invoke-OwnedSql([string]$Sql, $parameters = @{}) {
    # Every row this run reads or writes, the vendor password hash included, belongs to its own database. The guard is
    # what keeps a run that lost its directory from changing the account the workstation signs in with.
    if (!$ownsDirectory -or $env:MRHUMEDLIS_DATA_DIRECTORY -cne $dataDirectory) {
        throw 'Refusing SQL outside this run''s disposable database.'
    }
    Invoke-SqliteScalar $Sql $parameters
}
function Wait-For([scriptblock]$condition, [string]$description = 'desktop state', [int]$seconds = 30) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Find-Id($id, $parent = $window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$id))
}
function Find-Name($name, $parent = $window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name))
}
function Find-IdRaw($id, $parent = $window) {
    # Content added after the window was opened can stay absent from the view FindFirst walks while it is already
    # painted, so walk the raw view for it the way the laboratory entry smoke reads a popup it just opened.
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $stack = New-Object System.Collections.Generic.Stack[Windows.Automation.AutomationElement]
    $push = { param($node) while ($node) { $stack.Push($node); $node = $walker.GetNextSibling($node) } }
    & $push $walker.GetFirstChild($parent)
    while ($stack.Count) {
        $node = $stack.Pop()
        if ($node.Current.AutomationId -ceq $id) { return $node }
        & $push $walker.GetFirstChild($node)
    }
    $null
}
function Use-Window($id, [int]$seconds = 30) {
    $script:window = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id))
        foreach ($candidate in $windows) { if (Find-Id $id $candidate) { return $candidate } }
    } "window containing $id" $seconds
}
function Show-ProcessWindows {
    # A stuck run is only debuggable from the log, so every window of the fixture process is named, with whether it is
    # enabled, and its visible text listed here. The handle the script last used can already be dead, which is why this
    # reads the roots anew, and the copy a message box adds sits past the page text, so the list stays long.
    $roots = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id))
    foreach ($root in $roots) {
        $texts = $root.FindAll([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
        Write-Output ('WINDOW[' + $root.Current.Name + '] enabled=' + $root.Current.IsEnabled + ' offscreen=' + $root.Current.IsOffscreen + ' ' + ((@($texts | ForEach-Object { $_.Current.Name }) | Select-Object -First 140) -join ' | '))
    }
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
function Invoke-Id($id) {
    $control = Wait-For { $c=Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id"
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Invoke-Name($name) {
    (Wait-For { Find-Name $name } $name).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text($id,$value) {
    $control=Wait-For { Find-Id $id } $id
    $pattern=$control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($value)
    if (!$control.Current.IsPassword) { [void](Wait-For { $pattern.Current.Value -ceq $value } "updated $id") }
}
function Get-Text($id) { (Find-Id $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Ready {
    [void](Wait-For { $s=Find-Id 'AdminStatusText'; $s -and $s.Current.Name -eq 'Ready' } 'administrator action completion')
}
function Tab($id) {
    # The administrator window opens on its dashboard, and a press that lands while that load still owns the window
    # is refused, so keep pressing until the tab takes and say what the tab looked like when the retries ran out:
    # a page held by an open report preview refuses a press the control itself reports as enabled.
    $state = 'not probed'
    $pressed = $false
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!$pressed -and $timer.Elapsed.TotalSeconds -lt 30) {
        $tab = Find-Id $id
        if (!$tab) { $state = 'the tab is not published' }
        elseif (!$tab.Current.IsEnabled) { $state = 'the tab is disabled' }
        else {
            try { $tab.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle(); $state = 'pressed'; $pressed = $true }
            catch { $state = 'the press was refused: ' + $_.Exception.Message }
        }
        if (!$pressed) { Start-Sleep -Milliseconds 400 }
    }
    if (!$pressed) { throw "Timeout: tab pressed: $id ($state)" }
    Ready
}
function Select-Row($listId,$text) {
    $item = Wait-For { Find-Name $text (Find-Id $listId) } "row $text"
    $pattern = $null
    while ($item -and !$item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)) {
        $item = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item)
    }
    if (!$pattern) { throw "No selectable row: $text" }
    $pattern.Select()
}
function Search-User($name) {
    Set-Text 'UserSearchInput' $name
    Invoke-Id 'RefreshUsersButton'
    Ready
    Select-Row 'UsersList' $name
    [void](Wait-For { (Get-Text 'AdminUsernameInput') -eq $name } 'selected user editor')
}
function Window-Gone($handle) {
    $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.Condition]::TrueCondition)
    @($windows | Where-Object { $_.Current.ProcessId -eq $process.Id -and [IntPtr]$_.Current.NativeWindowHandle -eq $handle }).Count -eq 0
}
function Get-PreviewWindows {
    # A report preview holds the page underneath it disabled, so a preview that stays open turns every later press into
    # a silent no-op. The handle recorded when the close was asked is not enough: the next preview carries its own, and
    # a window that is tearing down is still listed with none of its content published.
    $found = @()
    $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id))
    foreach ($candidate in $windows) {
        # A preview that is already tearing down stays listed for a while with no content and reports itself disabled
        # and off screen; only a live preview holds the page underneath it, so only one is counted here.
        if (!$candidate.Current.IsEnabled -or $candidate.Current.IsOffscreen) { continue }
        if ($candidate.Current.Name -like '*PDF Preview*' -or (Find-Id 'SavePdfButton' $candidate)) { $found += $candidate }
    }
    $found
}
function Send-PreviewClose($preview) {
    # A report preview is an auxiliary window, and those sometimes publish no WindowPattern at all, so the native
    # close message is the fallback. The handle is read from the window itself because the script's own handle can be stale.
    $pattern = $null
    if ($preview.TryGetCurrentPattern([Windows.Automation.WindowPattern]::Pattern, [ref]$pattern)) {
        try { $pattern.Close() } catch { }
    }
    else { [void][AdminFrameSync]::PostMessage([IntPtr]$preview.Current.NativeWindowHandle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero) }
}
function Wait-PreviewReady {
    # The preview is usable once the report has rendered and its controls unlock. A request saved without signatories
    # is asked about the VALIDATOR on the way, and that prompt is one-shot because closing a preview stores the
    # signatories, so it is answered inside the wait instead of assumed to be there.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 90) {
        if (Find-Name 'Available VALIDATOR?') {
            $decline = Find-Name 'No'
            if ($decline) { try { $decline.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { } }
        }
        $status = Find-Id 'ReportStatusText'
        if ($status -and $status.Current.Name.StartsWith('Review the report') -and (Find-Id 'SavePdfButton').Current.IsEnabled) { return }
        Start-Sleep -Milliseconds 400
    }
    throw 'Timeout: the report preview never became ready.'
}
function Close-PreviewSave($path) {
    # The dated-folder archive is the app's own close guard: a preview that has saved nothing asks whether to store a
    # PDF first, and answering Yes writes it. A left unanswered prompt keeps the parent page disabled, so every preview
    # of the process going away closes the step and the written file proves the archive.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 120) {
        foreach ($preview in @(Get-PreviewWindows)) {
            try {
                $script:window = $preview
                if (Find-Name 'Save PDF?') {
                    $accept = Find-Name 'Yes'
                    if ($accept) { $accept.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
                }
                else { Send-PreviewClose $preview }
            } catch { }
        }
        $left = @(Get-PreviewWindows)
        if ((Test-Path -LiteralPath $path) -and (Get-Item -LiteralPath $path).Length -gt 1000 -and $left.Count -eq 0) { return }
        Start-Sleep -Milliseconds 400
    }
    $names = (@(Get-PreviewWindows) | ForEach-Object { $_.Current.Name }) -join ' | '
    throw "Timeout: closing the preview wrote no PDF at $path (still open: $names)"
}
function Close-PreviewQuiet {
    # Once a PDF for the report is stored the close guard has nothing left to ask, so the preview simply goes. A preview
    # that is torn down can still be listed without publishing anything, so its close is asked for on every round.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $left = @()
    while ($timer.Elapsed.TotalSeconds -lt 60) {
        $left = @(Get-PreviewWindows)
        if ($left.Count -eq 0) { return }
        foreach ($preview in $left) { try { Send-PreviewClose $preview } catch { } }
        Start-Sleep -Milliseconds 300
    }
    throw ('Timeout: a report preview stayed open: ' + (($left | ForEach-Object { $_.Current.Name }) -join ' | '))
}
function Choose-Lab($code) {
    # A laboratory type is what gives the form its Patient ID preview, and choosing one opens the request details in a
    # window of its own, where the collected date and time live, so that window is dismissed before the form is read.
    $box = Wait-For { Find-Id ('LaboratoryCode_' + $code) } ('laboratory selector ' + $code)
    $toggle = $box.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
    [void](Wait-For { $ok = Find-Id 'ReceivedDetailsOkButton'; $ok -and $ok.Current.IsEnabled } 'request details window')
    Invoke-Id 'ReceivedDetailsOkButton'
    [void](Wait-For { !(Find-Id 'ReceivedDetailsDateInput') } 'request details window closed')
}
function Login($name,$secret) {
    Use-Window 'LoginButton'
    [void](Wait-For { $b=Find-Id 'LoginButton'; $b -and $b.Current.IsEnabled -and !(Find-Name 'OK') } 'login ready')
    Set-Text 'UsernameInput' $name
    $toggle=(Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
    Set-Text 'PasswordRevealInput' $secret
    $texts=$window.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
    $captcha=($texts | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Set-Text 'CaptchaInput' $captcha
    Invoke-Id 'LoginButton'
}
function Capture($name) {
    [void][AdminFrameSync]::DwmFlush()
    $r=$window.Current.BoundingRectangle
    $bitmap=[Drawing.Bitmap]::new([int]$r.Width,[int]$r.Height)
    $graphics=[Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen([int]$r.X,[int]$r.Y,0,0,$bitmap.Size); $bitmap.Save((Join-Path $OutputDirectory $name)) }
    finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function Get-RingCount([string]$id) {
    # The violet ring is the workstation's promise that a box takes text or a button acts, so the chrome has to follow
    # the rank in front of it. Count the ring pixels inside the control rectangle, sampled from the same screen origin
    # the screenshots use, and judge the control by that count rather than by one edge pixel a header can hide.
    [void][AdminFrameSync]::DwmFlush()
    $control = Wait-For { Find-Id $id } $id
    $frame = $window.Current.BoundingRectangle
    $box = $control.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$frame.Width, [int]$frame.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen([int]$frame.X, [int]$frame.Y, 0, 0, $bitmap.Size) }
    finally { $graphics.Dispose() }
    $left = [Math]::Max(0, [int]($box.X - $frame.X))
    $top = [Math]::Max(0, [int]($box.Y - $frame.Y))
    $width = [Math]::Min([int]$box.Width, $bitmap.Width - $left)
    $height = [Math]::Min([int]$box.Height, $bitmap.Height - $top)
    if ($width -lt 8 -or $height -lt 8) { $bitmap.Dispose(); throw "The ring of $id cannot be measured on screen." }
    $region = [Drawing.Rectangle]::FromLTRB($left, $top, $left + $width, $top + $height)
    $data = $bitmap.LockBits($region, [Drawing.Imaging.ImageLockMode]::ReadOnly, [Drawing.Imaging.PixelFormat]::Format24bppRgb)
    try {
        $bytes = [byte[]]::new($data.Stride * $data.Height)
        [Runtime.InteropServices.Marshal]::Copy($data.Scan0, $bytes, 0, $bytes.Length)
        $hits = 0
        for ($y = 0; $y -lt $data.Height; $y++) {
            $row = $y * $data.Stride
            for ($x = 0; $x -lt $width; $x++) {
                $i = $row + $x * 3
                # Format24bppRgb stores blue first. The ring is #6B5CA8, and neither the accent fill #493D85 nor the
                # inert ring #D3D6DE falls within this tolerance, so only a worn ring is counted.
                if ([Math]::Abs($bytes[$i] - 0xA8) -le 24 -and [Math]::Abs($bytes[$i + 1] - 0x5C) -le 24 -and [Math]::Abs($bytes[$i + 2] - 0x6B) -le 24) { $hits++ }
            }
        }
        $hits
    }
    finally { $bitmap.UnlockBits($data); $bitmap.Dispose() }
}
function Set-Time($id,$hour,$minute) {
    $picker = Find-Id $id
    (Find-Id 'FlyoutButton' $picker).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $hours=Wait-For { Find-Id 'HourLoopingSelector' }
    $minutes=Wait-For { Find-Id 'MinuteLoopingSelector' }
    (Find-Name $hour $hours).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    (Find-Name $minute $minutes).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Id 'AcceptButton'
    [void](Wait-For { !(Find-Id 'HourLoopingSelector') })
}
function Get-CalendarHost {
    # The calendar of an open release date picker has been painted on screen while its own element was still
    # unreachable to a control view search, so take the raw view next and then the weekday header row the flyout
    # always draws, which puts the day cells under this window. A round that finds nothing rests for a moment because
    # an unbroken query loop keeps the interface thread from finishing the flyout it is waiting for.
    $seen = Find-Id 'CalendarView'
    if ($seen) { return $seen }
    $raw = Find-IdRaw 'CalendarView'
    if ($raw) { return $raw }
    if (Find-Name 'Sunday') { return $window }
    Start-Sleep -Milliseconds 200
    $null
}
function Get-CalendarDay($scope) {
    # A date can be printed as plain six character text anywhere on a busy page, and the fallback scope above can be
    # the whole window, so only accept the day item that actually answers to selection.
    $cells = $scope.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'6'))
    foreach ($cell in $cells) {
        $pattern = $null
        if ($cell.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) { return $cell }
    }
    $null
}
function Select-Day6($id) {
    (Wait-For { Find-Id $id } $id).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $calendar = Wait-For { Get-CalendarHost } 'release calendar' 60
    (Wait-For { Get-CalendarDay $calendar } 'day 6' 60).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    # Only the open side reads the raw view: a dismissed flyout leaves its collapsed content there, so the close must
    # be decided by the control view that drops it.
    [void](Wait-For { !(Find-Id 'CalendarView') } 'release calendar closed' 60)
}
function Entries-Ready {
    [void](Wait-For { $s=Find-Id 'EntriesStatusText'; $s -and $s.Current.Name -eq 'Ready' } 'laboratory entries action completion')
}
function Get-Released($id) {
    Invoke-OwnedSql "SELECT COALESCE(strftime('%Y-%m-%dT%H:%M:%S',DateTimeReleased),'NULL') FROM laboratoryrequest WHERE EntryId=@id" @{id=$id}
}
function Get-PatientIdPattern($code) { "^MRHU-$code-[0-9A-Z]{6,}$" }
function Assert-PatientIdShape($patientId, $code) {
    if ($patientId -cnotmatch "^MRHU-$code-[0-9A-Z]{6,}$") { throw "Patient ID '$patientId' is not MRHU-$code-<scrambled Base36>." }
    if (@($patientId.Split('-')).Count -ne 3) { throw "Patient ID '$patientId' must carry exactly three dash-separated segments." }
}
try {
    # This run hands the vendor account a disposable password, approves accounts, edits and deletes them, and archives
    # PDFs, so it opens a database of its own and refuses to start while another instance holds the workstation lease.
    if (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($AppPath)) -ErrorAction SilentlyContinue) {
        throw 'Another MRHUMedLIS instance is running and holds the single-instance lease. Close it before this smoke.'
    }
    if (Test-Path -LiteralPath $dataDirectory) { throw 'Unique temporary directory already exists.' }
    [void][IO.Directory]::CreateDirectory($dataDirectory)
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $databasePath = [IO.Path]::GetFullPath((Invoke-OwnedSql "SELECT file FROM pragma_database_list WHERE name='main';"))
    if ([IO.Path]::GetDirectoryName($databasePath) -ine $dataDirectory) { throw 'Harness did not use the isolated database.' }
    $reportsRoot = Join-Path $dataDirectory 'reports'
    Set-SmokePdfDirectory $reportsRoot
    $runStarted = (Get-Date).ToUniversalTime()
    foreach ($label in @('admin','mls','super')) {
        $role = if ($label -eq 'admin') { 'Laboratory Administrator' } elseif ($label -eq 'super') { 'Superuser' } else { 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' }
        $status = if ($label -eq 'pending') { 'Pending' } else { 'Active' }
        $name=$fixture+'_'+$label
        $id=Invoke-OwnedSql 'INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus) SELECT @name,''Desktop'',''Verification'',@email,@hash,RoleId,@status FROM Roles WHERE RoleName=@role RETURNING Id;' @{name=$name;email=$name+'@example.invalid';hash=$hash;status=$status;role=$role}
        if (!$id) { throw "Missing migrated role: $role" }
        $users[$label]=@{Id=[int]$id;Name=$name}
    }
    function New-FixtureEntry($code, $userId, $section, $test, $result) {
        $submission = [Guid]::NewGuid().ToString()
        $id = Invoke-OwnedSql @'
BEGIN IMMEDIATE;
INSERT INTO laboratoryrequest
(PatientId,PatientName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,FirstName,MiddleName,LastName,Suffix,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
SELECT 'PENDING-' || @submission,'Desktop Middle Verification Jr.','Test address','1990-01-02','Female','Single','TEST-PHY',@received,NULL,'Serum',@user,'Desktop','Middle','Verification','Jr.',@code,
    COALESCE(MAX(SerialNumber),0)+1,@submission,@payload FROM laboratoryrequest WHERE LaboratoryCode=@code;
UPDATE laboratoryrequest SET PatientId = 'MRHU-' || LaboratoryCode || '-' || EntryId || '-' || printf('%05d',SerialNumber) WHERE SubmissionId=@submission;
INSERT INTO LaboratoryRequestResult (EntryId,RowNumber,Section,Test,Result,Unit,ReferenceRange,LowerLimit,UpperLimit,Description,AfbField)
SELECT EntryId,1,@section,@test,@result,'mmol/L','Entered range','3','6','','' FROM laboratoryrequest WHERE SubmissionId=@submission;
COMMIT;
SELECT EntryId FROM laboratoryrequest WHERE SubmissionId=@submission;
'@ @{code=$code;user=$userId;received=$fixtureReceived;section=$section;test=$test;result=$result;submission=$submission;payload=('A'*64)}
        $patient = Invoke-OwnedSql 'SELECT PatientId FROM laboratoryrequest WHERE EntryId=@id' @{id=$id}
        if ($patient -cnotmatch "^MRHU-$code-$id-\d{5}$") { throw "Fixture Patient ID does not use the laboratory request number: $patient" }
        @{Id=[int]$id;PatientId=$patient}
    }
    # Day 6 of the current month is selectable in the default CalendarView month and is never in the future here.
    $fixtureReceived = (Get-Date).Date.AddDays(6 - (Get-Date).Day).AddHours(9)
    if ($fixtureReceived -gt (Get-Date)) { throw 'Run this smoke test after the 6th day of the month.' }
    $adminEntry = New-FixtureEntry 'LABCLCH' $users.mls.Id 'Chemistry' 'Glucose <test>' '5.2'
    $entryId = $adminEntry.Id
    $patientId = $adminEntry.PatientId
    $mlsEntry = New-FixtureEntry 'LABIMSER' $users.super.Id 'Immunoserology' 'HBsAg' 'Nonreactive'
    $process=Start-Process $AppPath -PassThru
    Use-Window 'LoginButton'
    Capture 'administrator-login.png'
    Invoke-Id 'CreateAccountLink'
    Use-Window 'RegisterButton'
    Invoke-Id 'RegisterButton'
    [void](Wait-For { Find-Name 'Please fill in all required fields.' } 'registration required-field validation')
    Invoke-Name 'OK'
    [void](Wait-For { (Find-Id 'RegisterButton').Current.IsEnabled })
    $pendingName=$fixture+'_pending'
    Set-Text 'UsernameInput' $pendingName
    Set-Text 'FirstNameInput' 'Registered'
    Set-Text 'MiddleNameInput' 'Desktop'
    Set-Text 'LastNameInput' 'Verification'
    Set-Text 'EmailInput' ($pendingName+'@example.invalid')
    Set-Text 'PasswordInput' $password
    Set-Text 'ConfirmPasswordInput' $password
    (Find-Id 'RoleInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Wait-For { Find-Name 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' } 'public registration role').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Capture 'administrator-registration.png'
    Invoke-Id 'RegisterButton'
    $pendingId=Wait-For { Invoke-OwnedSql 'SELECT Id FROM Users WHERE Username=@name' @{name=$pendingName} } 'public registration committed'
    $users.pending=@{Id=[int]$pendingId;Name=$pendingName}
    [void](Wait-For { Find-Name 'Registration submitted. You can sign in after administrator approval.' } 'SMTP-free registration approval message')
    Capture 'administrator-registration-success.png'
    $registeredHash=Invoke-OwnedSql 'SELECT PasswordHash FROM Users WHERE Id=@id' @{id=$pendingId}
    if ($registeredHash -notmatch '^\$2[aby]\$12\$' -or ![BCrypt.Net.BCrypt]::Verify($password,$registeredHash)) { throw 'Registration did not preserve BCrypt cost-12 password hashing.' }
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$pendingId}) -ne 'Pending') { throw 'Public registration bypassed administrator approval.' }
    Invoke-Name 'OK'
    Use-Window 'LoginButton'
    Write-Output 'PASS actual registration works without SMTP, preserves validation and BCrypt, and requires approval.'
    Login $users.pending.Name $password
    [void](Wait-For { Find-Name 'Account approval' } 'pending account rejected')
    Invoke-Name 'OK'
    [void](Wait-For { !(Find-Name 'OK') })
    Write-Output 'PASS pending registration cannot sign in.'

    Login $users.admin.Name $password
    Use-Window 'UsersTab'
    # The administrator window opens on the dashboard, so the Users section must be selected before it can be searched.
    Tab 'UsersTab'
    Ready
    # The account number is an internal key, so the header names the clinic, the signed-in account and its role only,
    # and the card is padded past the 20px scrollbar rail, which is drawn over its right edge rather than reserved.
    $identity=(Wait-For { $t=Find-Id 'AdminIdentityText'; if ($t -and $t.Current.Name) { $t } } 'administrator identity header').Current.Name
    if ($identity -notlike ('*'+$users.admin.Name+'*')) { throw "Identity header lost the signed-in account: $identity" }
    if ($identity -match 'USER ID') { throw "Identity header still prints the internal account number: $identity" }
    # The section margin and the rail together start 44px inside the window edge, so a control clearing 52px is well
    # clear of the thumb instead of sitting under it.
    $edge=$window.Current.BoundingRectangle.Right
    foreach ($control in @('NewUserButton','AdminEmailInput','SaveUserButton')) {
        $gap=[int]($edge-(Find-Id $control).Current.BoundingRectangle.Right)
        if ($gap -lt 52) { throw "$control leaves only $gap px against the window edge, not clear of the scrollbar rail." }
    }
    Write-Output 'PASS accounts header hides the internal user id and the card controls clear the scrollbar rail.'
    Search-User $users.pending.Name
    # With an account open, the card names it instead of printing its internal account number.
    $title=(Find-Id 'UserEditorTitle').Current.Name
    if ($title -cne ('Edit the user '+$users.pending.Name)) { throw "Account card title is not the agreed wording: $title" }
    Write-Output 'PASS account card title names the user rather than the internal account number.'
    # A Laboratory Administrator only acts on other accounts once the account has held its privileges for two weeks,
    # and this fixture was made minutes ago, so the first duty is refused with a message box naming the vendor accounts.
    Invoke-Id 'ApproveUserButton'
    Invoke-Name 'Confirm'
    $waiting=Wait-For {
        $texts=$window.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
        # The status bar repeats the refusal too, so only the dialog copy counts as the message box appearing.
        @($texts | Where-Object { $_.Current.Name -match 'not permitted yet' -and $_.Current.AutomationId -ne 'AdminStatusText' })[0]
    } 'administrator tenure message box'
    if ($waiting.Current.Name -notmatch 'mshc\.superuser' -or $waiting.Current.Name -notmatch 'super\.admin') { throw 'The tenure message does not name the accounts that can approve the administrator.' }
    if ((Find-Id 'AdminStatusText').Current.Name -ne $waiting.Current.Name) { throw 'The status bar and the tenure message box disagree about the refusal.' }
    # The refused line stays in the status bar until the next action, so this waits for the dialog to close only.
    Invoke-Name 'OK'
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$users.pending.Id}) -ne 'Pending') { throw 'The approval refused for tenure activated the account.' }
    Write-Output 'PASS a Laboratory Administrator younger than two weeks is refused with a message box.'
    # The wait is counted from the account creation, so the fixture steps its own creation back instead of waiting.
    [void](Invoke-OwnedSql "UPDATE Users SET CreatedAt=strftime('%Y-%m-%d %H:%M:%f','now','-15 days') WHERE Id=@id; SELECT 1;" @{id=$users.admin.Id})
    Search-User $users.pending.Name
    Invoke-Id 'ApproveUserButton'
    Invoke-Name 'Confirm'
    Ready
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$users.pending.Id}) -ne 'Active') { throw 'Account approval was not persisted.' }
    Write-Output 'PASS administrator approves a pending MLS account.'

    Invoke-Id 'NewUserButton'
    $addedName=$fixture+'_added'
    Set-Text 'AdminUsernameInput' $addedName
    Set-Text 'AdminFirstNameInput' 'Created'
    Set-Text 'AdminLastNameInput' 'Desktop'
    Set-Text 'AdminEmailInput' ($addedName+'@example.invalid')
    Set-Text 'AdminInitialPasswordInput' $password
    Invoke-Id 'SaveUserButton'
    $addedId=Wait-For { Invoke-OwnedSql 'SELECT Id FROM Users WHERE Username=@name' @{name=$addedName} } 'administrator-created account'
    $users['added']=@{Id=[int]$addedId;Name=$addedName}
    Ready
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$addedId}) -ne 'Active') { throw 'Administrator-created account is not active.' }
    Write-Output 'PASS administrator adds an approved account.'

    Search-User $users.mls.Name
    # An administrator holds the standing of an MLS account, not its text: the saved details are read-only here and
    # Save stays closed, while Approve and Deactivate keep working. The Superuser edits the same account below.
    foreach ($field in @('AdminUsernameInput','AdminFirstNameInput','AdminLastNameInput','AdminEmailInput','AdminPrcLicenseNumberInput','AdminRoleInput','SaveUserButton')) {
        if ((Find-Id $field).Current.IsEnabled) { throw "$field is open to a Laboratory Administrator, who may only approve, deactivate and create." }
    }
    if ((Get-Text 'AdminFirstNameInput') -cne 'Desktop') { throw 'A locked account stopped showing the stored name.' }
    if (!(Find-Id 'DeactivateUserButton').Current.IsEnabled) { throw 'An administrator cannot reach the standing of its own MLS accounts.' }
    $locked=Wait-For { $t=Find-Id 'UserStateText'; if ($t -and $t.Current.Name -match 'read-only') { $t } } 'locked account note'
    if ($locked.Current.Name -notmatch 'mshc\.superuser' -or $locked.Current.Name -notmatch 'super\.admin') { throw 'The locked account note does not name the accounts that can edit it.' }
    # The card has to say two things at once: the text this rank may only read wears no ring, and the standing it does
    # hold keeps one, so a disabled primary action cannot borrow the weight of an open one.
    foreach ($inert in @('AdminFirstNameInput','AdminRoleInput','SaveUserButton')) {
        $flat = Get-RingCount $inert
        if ($flat -gt 20) { throw "$inert is ringed as editable for a Laboratory Administrator, who may only read it. Ring pixels: $flat." }
    }
    foreach ($standing in @('NewUserButton','DeactivateUserButton')) {
        $worn = Get-RingCount $standing
        if ($worn -lt 80) { throw "The standing action $standing is not ringed for a Laboratory Administrator. Ring pixels: $worn." }
    }
    Write-Output 'PASS the accounts card rings what an administrator may act on and leaves the locked text flat.'
    Search-User $users.mls.Name
    Invoke-Id 'DeactivateUserButton'; Invoke-Name 'Confirm'; Ready
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$users.mls.Id}) -eq 'Active') { throw 'Account was not deactivated.' }
    Search-User $users.mls.Name
    # The standing is a named pair now, so an inactive account offers only the way back and the ring follows that button.
    if ((Find-Id 'DeactivateUserButton').Current.IsEnabled) { throw 'Deactivate stays open on an inactive account.' }
    if (!(Find-Id 'ReactivateUserButton').Current.IsEnabled) { throw 'Reactivate is closed on an inactive account.' }
    if ((Get-RingCount 'ReactivateUserButton') -lt 80) { throw 'Reactivate is not ringed on an inactive account.' }
    Invoke-Id 'ReactivateUserButton'; Invoke-Name 'Confirm'; Ready
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$users.mls.Id}) -ne 'Active') { throw 'Reactivate did not bring the account back.' }
    Search-User $users.mls.Name
    if ((Find-Id 'ReactivateUserButton').Current.IsEnabled) { throw 'Reactivate stays open on an active account.' }
    if ((Get-RingCount 'ReactivateUserButton') -gt 20) { throw 'Reactivate wears the ring on an active account.' }
    if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@id' @{id=$entryId}) -ne 1) { throw 'Deactivation removed the medical record.' }
    Capture 'administrator-users.png'
    Write-Output 'PASS an administrator works an MLS account without editing it, and deactivation preserves laboratory records.'

    Search-User $users.super.Name
    if ((Find-Id 'SaveUserButton').Current.IsEnabled -or (Find-Id 'DeactivateUserButton').Current.IsEnabled -or (Find-Id 'ReactivateUserButton').Current.IsEnabled) { throw 'Administrator can modify Superuser in UI.' }
    Write-Output 'PASS ordinary administrator cannot manage Superuser.'

    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    Invoke-Id 'ForgotPasswordLink'
    Set-Text 'RecoveryUsernameInput' $users.mls.Name
    Set-Text 'RecoveryEmailInput' ($users.mls.Name+'@example.invalid')
    Invoke-Id 'RequestResetButton'
    Invoke-Name 'OK'
    [void](Wait-For { (Find-Id 'RecoveryStatusText').Current.Name -like 'If these details*' } 'reset request response')
    Invoke-Name 'Back to login'
    [void](Wait-For { !(Find-Id 'RecoveryUsernameInput') })
    Login $users.admin.Name $password
    Use-Window 'UsersTab'; Ready
    Tab 'PasswordRequestsTab'
    Select-Row 'PasswordRequestsList' $users.mls.Name
    Invoke-Id 'ApproveResetButton'
    [void](Wait-For { (Find-Id 'AdminStatusText').Current.Name -like 'Verify this person*' } 'identity verification required')
    (Find-Id 'IdentityVerifiedCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Invoke-Id 'ApproveResetButton'
    $resetCode=Wait-For { $c=Find-Id 'IssuedResetCode'; if($c){$c.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value} } 'issued code'
    Invoke-Name 'Done'; Ready
    Capture 'administrator-password-requests.png'
    Write-Output 'PASS administrator issues a reset code only after identity verification.'

    Tab 'LaboratoryEntriesTab'
    if ((Find-Id 'SaveReceivedButton') -or (Find-Id 'AdminReceivedTimeInput')) { throw 'Received date/time is still editable after submission.' }
    if ((Find-Id 'SaveReleasedButton').Current.Name -ne 'Save Edit Released Date/Time') { throw 'Release save button has the wrong label.' }
    Set-Text 'LabSearchInput' $patientId
    Invoke-Id 'RefreshEntriesButton'; Ready
    [void](Wait-For { Find-Name 'Not Yet Released' (Find-Id 'LaboratoryEntriesList') } 'unreleased entry shown as Not Yet Released in the list')
    Select-Row 'LaboratoryEntriesList' $patientId
    [void](Wait-For { (Find-Id 'SaveReleasedButton').Current.IsEnabled })
    $details=(Find-Id 'LabDetailsText').Current.Name
    foreach ($expected in @("Patient ID: $patientId", 'Patient Laboratory Request Type:', 'Specimen Type:')) {
        if (!$details.Contains($expected)) { throw "Laboratory entry details are missing '$expected': $details" }
    }
    # The row names the account that entered the request, and this fixture still carries the name it registered with:
    # an administrator reads it here but cannot rewrite it, so the edit happens in the Superuser phase below.
    if (!(Find-Name 'Desktop Verification' (Find-Id 'LaboratoryEntriesList'))) { throw 'The laboratory entry row does not name the person who entered the request.' }
    Invoke-Id 'SaveReleasedButton'
    [void](Wait-For { (Find-Id 'AdminStatusText').Current.Name -eq 'Select the release date and release time.' } 'missing release validation')
    Select-Day6 'ReleaseDateInput'
    Set-Time 'ReleaseTimeInput' '8' '30'
    Invoke-Id 'SaveReleasedButton'
    [void](Wait-For { (Find-Id 'AdminStatusText').Current.Name -like 'Released date and time must*earlier than the received*' } 'release-before-received validation')
    if ((Get-Released $entryId) -ne 'NULL') { throw 'An invalid release was persisted.' }
    Set-Time 'ReleaseTimeInput' '13' '45'
    Invoke-Id 'SaveReleasedButton'; Ready
    $adminReleased=$fixtureReceived.Date.AddHours(13).AddMinutes(45)
    if ((Get-Released $entryId) -ne $adminReleased.ToString('yyyy-MM-ddTHH:mm:ss')) { throw "Wrong saved release: $(Get-Released $entryId)" }
    if ((Invoke-OwnedSql "SELECT strftime('%Y-%m-%dT%H:%M:%S',DateTimeReceived) FROM laboratoryrequest WHERE EntryId=@id" @{id=$entryId}) -ne $fixtureReceived.ToString('yyyy-MM-ddTHH:mm:ss')) { throw 'Saving the release changed the received date/time.' }
    if ((Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@user AND EntryId=@entry AND Action='LaboratoryReleasedUpdated'" @{user=$users.admin.Id;entry=$entryId}) -ne 1) { throw 'Release edit was not audited exactly once.' }
    Select-Row 'LaboratoryEntriesList' $patientId
    [void](Wait-For { Find-Name $adminReleased.ToString('yyyy-MM-dd HH:mm') (Find-Id 'LaboratoryEntriesList') } 'released details')
    Write-Output 'PASS administrator Laboratory Entries shows the Patient ID and entered-by name, rejects missing or early releases, and saves an audited release.'
    Capture 'administrator-laboratory-entries.png'
    $exportDate=Get-Date
    # Answering the save prompt files the PDF under the folder this run redirected exports to, not the operator archive.
    $pdfRoot=$reportsRoot
    $dailyPath=Join-Path (Join-Path $pdfRoot $exportDate.ToString('MMMM yyyy',[Globalization.CultureInfo]::InvariantCulture)) $exportDate.ToString('MMddyyyy',[Globalization.CultureInfo]::InvariantCulture)
    $pdfPath=Join-Path $dailyPath ('Verification,Desktop,M._CLINICAL CHEMISTRY' + '.pdf')
    if (Test-Path -LiteralPath $pdfPath) { throw 'Unique fixture unexpectedly has an existing PDF; refusing to overwrite it.' }
    $fixtureFolders = @($dailyPath, (Split-Path $dailyPath) | Where-Object { !(Test-Path -LiteralPath $_) })
    $fixturePdfs.Add($pdfPath)
    Invoke-Id 'ReprintPdfButton'
    Use-Window 'SavePdfButton'
    Wait-PreviewReady
    Capture 'administrator-pdf-preview.png'
    $pdfAudit = "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@user AND EntryId=@entry AND Action='LaboratoryPdfReprinted'"
    Close-PreviewSave $pdfPath
    Use-Window 'UsersTab'; Ready
    if ((Get-Item -LiteralPath $pdfPath).Length -lt 1000) { throw "The archived PDF at $pdfPath is empty." }
    if ((Invoke-OwnedSql $pdfAudit @{user=$users.admin.Id;entry=$entryId}) -ne 1) { throw 'The PDF archived on close was not audited exactly once.' }
    $firstPdfHash=(Get-FileHash $pdfPath -Algorithm SHA256).Hash
    # The second preview of the same entry already has a stored PDF, so the close guard asks nothing and writes nothing:
    # the dated folder keeps one file and the original bytes stay untouched. Driving the Save PDF picker itself,
    # including the duplicate name it suggests, is covered by SessionDesktopSmoke.
    Invoke-Id 'ReprintPdfButton'
    Use-Window 'SavePdfButton'
    Wait-PreviewReady
    Close-PreviewQuiet
    Use-Window 'UsersTab'; Ready
    if ((Get-FileHash $pdfPath -Algorithm SHA256).Hash -ne $firstPdfHash) { throw 'Existing PDF was overwritten.' }
    $archived = @(Get-ChildItem -LiteralPath $dailyPath -File -Filter '*.pdf' |
        Where-Object { $_.Name.StartsWith('Verification,Desktop,M._CLINICAL CHEMISTRY', [StringComparison]::Ordinal) })
    if ($archived.Count -ne 1) { throw "A preview with a stored PDF left more than one archive: $($archived.Name -join ', ')" }
    if ((Invoke-OwnedSql $pdfAudit @{user=$users.admin.Id;entry=$entryId}) -ne 1) { throw 'A preview that saved nothing was audited as a PDF save.' }
    Write-Output "PDF_PATH=$pdfPath"
    Write-Output 'PASS closing the preview archives the entry in the dated folder once and a repeat preview leaves that PDF alone.'
    Use-Window 'UsersTab'; Ready
    Write-Output 'PASS released date/time edit and actual local PDF generation.'

    Tab 'ActivityLogTab'
    Set-Text 'ActivitySearchInput' $users.admin.Name
    Invoke-Id 'RefreshActivityButton'; Ready
    if ((Find-Id 'ActivityList').FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)).Count -eq 0) { throw 'Activity log is empty.' }
    Capture 'administrator-activity-log.png'
    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    Invoke-Id 'ForgotPasswordLink'
    Set-Text 'RecoveryUsernameInput' $users.mls.Name
    Set-Text 'RecoveryCodeInput' $resetCode
    Set-Text 'RecoveryPasswordInput' $newPassword
    Set-Text 'RecoveryConfirmInput' $newPassword
    Invoke-Id 'CompleteResetButton'
    [void](Wait-For { (Find-Id 'RecoveryStatusText').Current.Name -like 'Password updated.*' } 'reset completed')
    Invoke-Name 'Back to login'
    [void](Wait-For { !(Find-Id 'RecoveryUsernameInput') })
    Login $users.mls.Name $newPassword
    Use-Window 'RequestEntryTab'
    # The entry page opens on its Laboratory Dashboard now, so bring the request form forward for the fixture.
    Show-RequestForm 'SubmitEntryButton'
    Use-Window 'SubmitEntryButton'
    $serial = Invoke-OwnedSql @'
SELECT MAX(COALESCE((SELECT MAX(SerialNumber) FROM laboratoryrequest WHERE LaboratoryCode = 'LABCLCH'), 0),
           COALESCE((SELECT MAX(LastSerial) FROM LaboratoryRequestSerial WHERE LaboratoryCode = 'LABCLCH'), 0)) + 1;
'@
    # The MLS signs in to an untouched form, and the identifier preview is only issued once a laboratory type is
    # chosen, so the fixture picks the category whose counter it read above instead of asserting against a blank box.
    Choose-Lab 'LABCLCH'
    $preview=Wait-For { $text=Get-Text 'PatientIdInput'; if($text -cmatch (Get-PatientIdPattern 'LABCLCH')){$text} } 'MLS laboratory access with scrambled Base36 preview'
    Assert-PatientIdShape $preview 'LABCLCH'
    if ((Find-Id 'EnteredByText').Current.Name -notmatch 'Desktop Verification$') { throw 'MLS header does not show the complete name.' }
    if ((Find-Id 'ReleasedDateInput') -or (Find-Id 'ReleasedTimeInput')) { throw 'MLS entry form still accepts a release date/time.' }
    Write-Output 'PASS reset code changes the password and MLS opens the existing laboratory page with the new Patient ID preview.'

    (Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Entries-Ready
    if ((Find-Id 'FormScrollViewer') -and !(Find-Id 'FormScrollViewer').Current.IsOffscreen) { throw 'Entry form remains visible on the MLS Laboratory Entries tab.' }
    Set-Text 'LabSearchInput' $mlsEntry.PatientId
    Invoke-Id 'RefreshEntriesButton'; Entries-Ready
    Select-Row 'LaboratoryEntriesList' $mlsEntry.PatientId
    [void](Wait-For { (Find-Id 'SaveReleasedButton').Current.IsEnabled } 'MLS release editing')
    $details=(Find-Id 'LabDetailsText').Current.Name
    foreach ($expected in @("Patient ID: $($mlsEntry.PatientId)", 'Patient Laboratory Request Type:', 'Specimen Type:')) {
        if (!$details.Contains($expected)) { throw "MLS entry details are missing '$expected': $details" }
    }
    if (!(Find-Name 'Desktop Verification' (Find-Id 'LaboratoryEntriesList'))) { throw 'The MLS laboratory entry row does not name the person who entered the request.' }
    Select-Day6 'ReleaseDateInput'
    Set-Time 'ReleaseTimeInput' '14' '30'
    Invoke-Id 'SaveReleasedButton'; Entries-Ready
    $mlsReleased=$fixtureReceived.Date.AddHours(14).AddMinutes(30)
    if ((Get-Released $mlsEntry.Id) -ne $mlsReleased.ToString('yyyy-MM-ddTHH:mm:ss')) { throw "MLS release was not saved: $(Get-Released $mlsEntry.Id)" }
    if ((Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@user AND EntryId=@entry AND Action='LaboratoryReleasedUpdated'" @{user=$users.mls.Id;entry=$mlsEntry.Id}) -ne 1) { throw 'MLS release edit was not audited.' }
    Select-Row 'LaboratoryEntriesList' $mlsEntry.PatientId
    [void](Wait-For { (Find-Id 'ReprintPdfButton').Current.IsEnabled } 'MLS PDF preview')
    Capture 'mls-laboratory-entries.png'
    $mlsPdfPath=Join-Path $dailyPath ('Verification,Desktop,M._IMMUNOSEROLOGY' + '.pdf')
    if (Test-Path -LiteralPath $mlsPdfPath) { throw 'Unique MLS fixture unexpectedly has an existing PDF.' }
    $fixturePdfs.Add($mlsPdfPath)
    Invoke-Id 'ReprintPdfButton'
    Use-Window 'SavePdfButton'
    Wait-PreviewReady
    Capture 'mls-pdf-preview.png'
    Close-PreviewSave $mlsPdfPath
    Use-Window 'RequestEntryTab'; Entries-Ready
    if ((Invoke-OwnedSql "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@user AND EntryId=@entry AND Action='LaboratoryPdfReprinted'" @{user=$users.mls.Id;entry=$mlsEntry.Id}) -ne 1) { throw 'MLS PDF save was not audited.' }
    Show-RequestForm 'PatientIdInput'
    [void](Wait-For { (Get-Text 'PatientIdInput') -ceq $preview } 'MLS draft preview restored')
    Write-Output 'PASS MLS Laboratory Entries lists other staff entries, saves an audited release only on Save Edit Released Date/Time, and previews the PDF.'
    # Signing out is refused while the page still holds a report, so the page leaving is waited for instead of assumed:
    # typing into the login window underneath a live laboratory page looks exactly like a landing page that never opens.
    $mlsWindowHandle=[IntPtr]$window.Current.NativeWindowHandle
    Invoke-Id 'SignOutButton'
    [void](Wait-For { Window-Gone $mlsWindowHandle } 'laboratory page closed on sign-out' 60)
    Login $users.super.Name $password
    # Only an MLS is taken to the laboratory page on sign-in; every other staff role, a Superuser included, lands on
    # the Dashboard window where the accounts are managed. The laboratory page regression that DesktopSmoke drives
    # therefore belongs to an MLS sign-in and is not reachable from this session.
    Use-Window 'UsersTab' 90
    Write-Output 'PASS a Superuser lands on the Dashboard window that holds the accounts.'
    # The account card refuses a fourth active administrator, so fill the remaining seats by fixture and drive the card.
    Tab 'UsersTab'
    # A Superuser rewrites the text an administrator may only read. The stored password stays out of its reach, so an
    # ordinary account still changes its credentials through the approved reset-code workflow.
    Search-User $users.mls.Name
    if (!(Find-Id 'AdminFirstNameInput').Current.IsEnabled -or !(Find-Id 'SaveUserButton').Current.IsEnabled) { throw 'A Superuser cannot open the saved details of an MLS account.' }
    if (Find-Id 'AdminInitialPasswordInput') { throw 'A Superuser is offered the stored password field.' }
    # The same card on the rank that may rewrite it: every field it opens wears the ring, which is what separates this
    # sign in from the administrator one above rather than only the disabled flag behind it.
    foreach ($open in @('AdminFirstNameInput','AdminRoleInput','DeactivateUserButton')) {
        $worn = Get-RingCount $open
        if ($worn -lt 80) { throw "The editable control $open is not ringed for a Superuser. Ring pixels: $worn." }
    }
    Write-Output 'PASS the accounts card rings every control a Superuser may edit.'
    Set-Text 'AdminFirstNameInput' 'EditedDesktop'
    Invoke-Id 'SaveUserButton'
    Ready
    if ((Invoke-OwnedSql 'SELECT FirstName FROM Users WHERE Id=@id' @{id=$users.mls.Id}) -ne 'EditedDesktop') { throw 'Superuser account edit was not persisted.' }
    Write-Output 'PASS a Superuser edits the account text an administrator may only read, without a password field.'
    # A superuser rank the vendor issued is open to the superusers beside it, its text and its stored password, while
    # the rank itself and the rows that carry a vendor identity name stay the vendor's. Three active ranks is the
    # system limit, and only super.admin lifts it, so the workstation now holds four and the fifth is refused.
    $peerName=$fixture+'_peer'
    $peerId=[int](Invoke-OwnedSql 'INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus) SELECT @name,''Peer'',''Rank'',@email,@hash,RoleId,''Active'' FROM Roles WHERE RoleName=@role RETURNING Id;' @{name=$peerName;email=$peerName+'@example.invalid';hash=$hash;role='Superuser'})
    $users.peer=@{Id=$peerId;Name=$peerName}
    $dormantName=$fixture+'_dormant'
    $dormantId=[int](Invoke-OwnedSql 'INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus) SELECT @name,''Dormant'',''Rank'',@email,@hash,RoleId,''Inactive'' FROM Roles WHERE RoleName=@role RETURNING Id;' @{name=$dormantName;email=$dormantName+'@example.invalid';hash=$hash;role='Superuser'})
    $users.dormant=@{Id=$dormantId;Name=$dormantName}
    Search-User $peerName
    if (!(Find-Id 'AdminFirstNameInput').Current.IsEnabled -or !(Find-Id 'SaveUserButton').Current.IsEnabled) { throw 'A Superuser cannot open the saved details of another superuser account.' }
    if (!(Find-Id 'AdminInitialPasswordInput')) { throw 'A Superuser is not offered the stored password of a peer rank.' }
    if ((Find-Id 'AdminRoleInput').Current.IsEnabled) { throw 'A Superuser can move a peer account out of the superuser rank.' }
    if (!(Find-Id 'DeactivateUserButton').Current.IsEnabled) { throw 'A Superuser cannot switch off a peer rank it edits.' }
    Set-Text 'AdminFirstNameInput' 'PeerEdited'
    Set-Text 'AdminInitialPasswordInput' $newPassword
    Invoke-Id 'SaveUserButton'
    Ready
    if ((Invoke-OwnedSql 'SELECT FirstName FROM Users WHERE Id=@id' @{id=$peerId}) -ne 'PeerEdited') { throw 'A peer superuser text edit was not persisted.' }
    $peerHash=[string](Invoke-OwnedSql 'SELECT PasswordHash FROM Users WHERE Id=@id' @{id=$peerId})
    if (![BCrypt.Net.BCrypt]::Verify($newPassword,$peerHash)) { throw 'A peer superuser password was not stored.' }
    Search-User 'mrhu.superuser'
    if ((Find-Id 'AdminFirstNameInput').Current.IsEnabled -or (Find-Id 'SaveUserButton').Current.IsEnabled -or (Find-Id 'AdminInitialPasswordInput')) { throw 'A vendor identity row opens for an ordinary Superuser.' }
    Search-User 'super.admin'
    if ((Find-Id 'AdminFirstNameInput').Current.IsEnabled -or (Find-Id 'SaveUserButton').Current.IsEnabled -or (Find-Id 'DeactivateUserButton').Current.IsEnabled) { throw 'The vendor account row opens for an ordinary Superuser.' }
    Write-Output 'PASS a Superuser edits a peer rank and leaves the accounts carrying a vendor identity sealed.'
    Search-User $dormantName
    if (!(Find-Id 'ReactivateUserButton').Current.IsEnabled) { throw 'An ordinary Superuser is not offered the standing of a dormant peer rank.' }
    Invoke-Id 'ReactivateUserButton'
    Invoke-Name 'Confirm'
    $capped=Wait-For {
        $texts=$window.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
        # The status bar repeats the refusal too, so only the dialog copy counts as the message box appearing.
        @($texts | Where-Object { $_.Current.Name -match 'Superuser accounts is exceeded' -and $_.Current.AutomationId -ne 'AdminStatusText' })[0]
    } 'superuser limit message box'
    if ($capped.Current.Name -notmatch 'super\.admin') { throw 'The superuser limit message does not name the account that can add a rank.' }
    if ((Find-Id 'AdminStatusText').Current.Name -ne $capped.Current.Name) { throw 'The status bar and the superuser limit message box disagree about the refusal.' }
    Invoke-Name 'OK'
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id' @{id=$dormantId}) -ne 'Inactive') { throw 'The refused reactivation activated the peer rank.' }
    Write-Output 'PASS a superuser account past the three the system allows is refused with a message box naming super.admin.'
    $adminRole='Laboratory Administrator'
    $seats=[int](Invoke-OwnedSql "SELECT COUNT(*) FROM Users u JOIN Roles r ON r.RoleId=u.RoleId WHERE r.RoleName=@role AND u.AccountStatus='Active';" @{role=$adminRole})
    for ($seat=$seats; $seat -lt 3; $seat++) {
        $limitName=$fixture+'_limit'+$seat
        $limitId=Invoke-OwnedSql 'INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus) SELECT @name,''Seat'',''Fixture'',@email,@hash,RoleId,''Active'' FROM Roles WHERE RoleName=@role RETURNING Id;' @{name=$limitName;email=$limitName+'@example.invalid';hash=$hash;role=$adminRole}
        $users[('limit'+$seat)]=@{Id=[int]$limitId;Name=$limitName}
    }
    $refusedName=$fixture+'_overlimit'
    Invoke-Id 'NewUserButton'
    Set-Text 'AdminUsernameInput' $refusedName
    Set-Text 'AdminFirstNameInput' 'Over'
    Set-Text 'AdminLastNameInput' 'Limit'
    Set-Text 'AdminEmailInput' ($refusedName+'@example.invalid')
    Set-Text 'AdminInitialPasswordInput' $password
    (Find-Id 'AdminRoleInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $seatOption=Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$adminRole),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty,$true)))
    } 'administrator role option'
    $seatOption.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Id 'SaveUserButton'
    $notice=Wait-For {
        $texts=$window.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
        # The status bar repeats the refusal too, so only the dialog copy counts as the message box appearing.
        @($texts | Where-Object { $_.Current.Name -match 'privileges is exceeded' -and $_.Current.AutomationId -ne 'AdminStatusText' })[0]
    } 'administrator limit message box'
    [void](Wait-For { $texts=$window.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text)); @($texts | Where-Object { $_.Current.Name -eq 'Laboratory Administrator limit' }).Count -gt 0 } 'limit message box title')
    if ($notice.Current.Name -notmatch 'mshc\.superuser' -or $notice.Current.Name -notmatch 'super\.admin') { throw 'The limit message does not name the accounts that can add an administrator.' }
    if ((Find-Id 'AdminStatusText').Current.Name -ne $notice.Current.Name) { throw 'The status bar and the message box disagree about the refusal.' }
    Invoke-Name 'OK'
    if ([int](Invoke-OwnedSql 'SELECT COUNT(*) FROM Users WHERE Username=@name;' @{name=$refusedName}) -ne 0) { throw 'The refused administrator account was created anyway.' }
    $held=[int](Invoke-OwnedSql "SELECT COUNT(*) FROM Users u JOIN Roles r ON r.RoleId=u.RoleId WHERE r.RoleName=@role AND u.AccountStatus='Active';" @{role=$adminRole})
    if ($held -ne 3) { throw "Expected three active administrator accounts after the refusal, found $held." }
    Invoke-Id 'RefreshUsersButton'; Ready
    Write-Output 'PASS the fourth Laboratory Administrator is refused with a message box naming the vendor accounts.'
    # The vendor account is the one that owns the identity names, so it is the only sign in that may hand one out, type
    # over one another account holds, and switch the account behind it off. Its own row stays closed even to it.
    $vendorPassword='Vendor!26-'+[Guid]::NewGuid().ToString('N')
    $vendorHash=[BCrypt.Net.BCrypt]::HashPassword($vendorPassword,12)
    [void](Invoke-OwnedSql "UPDATE Users SET PasswordHash=@hash WHERE Username COLLATE BINARY='super.admin'; SELECT 1;" @{hash=$vendorHash})
    Invoke-Id 'AdminSignOutButton'
    Login 'super.admin' $vendorPassword
    Use-Window 'AdminSignOutButton'
    Tab 'UsersTab'
    $identityName='mshc.superuser'
    Invoke-Id 'NewUserButton'
    Set-Text 'AdminUsernameInput' $identityName
    Set-Text 'AdminFirstNameInput' 'Vendor'
    Set-Text 'AdminLastNameInput' 'Identity'
    Set-Text 'AdminEmailInput' ($identityName+'@example.invalid')
    Set-Text 'AdminInitialPasswordInput' $vendorPassword
    (Find-Id 'AdminRoleInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $identityOption=Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'Superuser'),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty,$true)))
    } 'superuser role option'
    $identityOption.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Id 'SaveUserButton'
    Ready
    $identityId=[int](Invoke-OwnedSql 'SELECT Id FROM Users WHERE Username COLLATE BINARY=@name;' @{name=$identityName})
    if ($identityId -le 0) { throw 'super.admin cannot create an account under a vendor identity name that no account holds.' }
    $users['identity']=@{Id=$identityId;Name=$identityName}
    Capture 'vendor-identity-created.png'
    Write-Output 'PASS super.admin creates an account under a vendor identity name that no account holds.'
    # A name that is held is still refused, and for the reason it is refused rather than as a blanket reservation.
    Invoke-Id 'NewUserButton'
    Set-Text 'AdminUsernameInput' 'mrhu.superuser'
    Set-Text 'AdminFirstNameInput' 'Cloned'
    Set-Text 'AdminLastNameInput' 'Identity'
    Set-Text 'AdminEmailInput' ('cloned_'+[Guid]::NewGuid().ToString('N')+'@example.invalid')
    Set-Text 'AdminInitialPasswordInput' $vendorPassword
    Invoke-Id 'SaveUserButton'
    # A name another account holds is an input refusal, so the status bar carries it alone; only the refusals that
    # name the accounts able to lift them arrive as a message box.
    $refused=Wait-For { $s=Find-Id 'AdminStatusText'; if ($s -and $s.Current.Name -match 'taken|held') { $s } } 'held identity refusal' 45
    if ($refused.Current.Name -match 'reserved') { throw "A held vendor identity is answered as a reservation: $($refused.Current.Name)" }
    if ([int](Invoke-OwnedSql "SELECT COUNT(*) FROM Users WHERE Username COLLATE NOCASE='mrhu.superuser';") -ne 1) { throw 'The refused identity clone added a second account.' }
    Write-Output 'PASS a vendor identity another account holds is refused with the reason it is refused.'
    Search-User 'mrhu.superuser'
    if (!(Find-Id 'AdminUsernameInput').Current.IsEnabled -or !(Find-Id 'SaveUserButton').Current.IsEnabled) { throw 'The vendor account cannot type over a username that carries a vendor identity.' }
    $seededId=[int](Invoke-OwnedSql 'SELECT Id FROM Users WHERE Username COLLATE BINARY=@name;' @{name='mrhu.superuser'})
    $movedName=$fixture+'_moved'
    Set-Text 'AdminUsernameInput' $movedName
    Invoke-Id 'SaveUserButton'
    Ready
    if ((Invoke-OwnedSql 'SELECT Username FROM Users WHERE Id=@id;' @{id=$seededId}) -cne $movedName) { throw 'The vendor rename of the account holding a vendor identity did not save.' }
    Search-User $movedName
    Set-Text 'AdminUsernameInput' 'mrhu.superuser'
    Invoke-Id 'SaveUserButton'
    Ready
    if ((Invoke-OwnedSql 'SELECT Username FROM Users WHERE Id=@id;' @{id=$seededId}) -cne 'mrhu.superuser') { throw 'The vendor identity did not return to the account it was moved off.' }
    Capture 'vendor-identity-renamed.png'
    Write-Output 'PASS super.admin renames the account that holds a vendor identity and puts the name back.'
    Search-User 'mrhu.superuser'
    if (!(Find-Id 'DeactivateUserButton').Current.IsEnabled) { throw 'super.admin cannot switch off the account holding a vendor identity.' }
    Invoke-Id 'DeactivateUserButton'; Invoke-Name 'Confirm'; Ready
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id;' @{id=$seededId}) -ne 'Inactive') { throw 'super.admin did not deactivate the account holding a vendor identity.' }
    Search-User 'mrhu.superuser'
    if ((Find-Id 'DeactivateUserButton').Current.IsEnabled -or !(Find-Id 'ReactivateUserButton').Current.IsEnabled) { throw 'The standing pair does not turn with the vendor identity it holds.' }
    Invoke-Id 'ReactivateUserButton'; Invoke-Name 'Confirm'; Ready
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id;' @{id=$seededId}) -ne 'Active') { throw 'super.admin did not bring the account holding a vendor identity back.' }
    Search-User $users.super.Name
    if (!(Find-Id 'DeactivateUserButton').Current.IsEnabled) { throw 'super.admin cannot switch off an ordinary superuser account.' }
    Invoke-Id 'DeactivateUserButton'; Invoke-Name 'Confirm'; Ready
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id;' @{id=$users.super.Id}) -ne 'Inactive') { throw 'super.admin did not deactivate another superuser account.' }
    Search-User $users.super.Name
    Invoke-Id 'ReactivateUserButton'; Invoke-Name 'Confirm'; Ready
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id;' @{id=$users.super.Id}) -ne 'Active') { throw 'super.admin did not reactivate another superuser account.' }
    Write-Output 'PASS super.admin deactivates and brings back the accounts that carry a superuser rank.'
    # The rank past the three the system allows is the vendor account's to bring back, which is exactly what the
    # ordinary refusal above named it for.
    Search-User $dormantName
    Invoke-Id 'ReactivateUserButton'; Invoke-Name 'Confirm'; Ready
    if ((Invoke-OwnedSql 'SELECT AccountStatus FROM Users WHERE Id=@id;' @{id=$dormantId}) -ne 'Active') { throw 'super.admin cannot reactivate a superuser account past the limit.' }
    Search-User 'super.admin'
    if ((Find-Id 'SaveUserButton').Current.IsEnabled -or (Find-Id 'DeactivateUserButton').Current.IsEnabled -or (Find-Id 'ReactivateUserButton').Current.IsEnabled) { throw 'The vendor account can edit or switch its own row.' }
    Capture 'vendor-own-row.png'
    Write-Output 'PASS the vendor account keeps its own row closed while it works the identities it issued.'
    # The rank super.admin hands out is also its to take back for good, from the Settings deletion section rather than
    # the card. Its own vendor row stays closed there even to itself, so an authority always remains.
    Tab 'SettingsTab'
    Set-Text 'DeleteUserSearchInput' $identityName
    Invoke-Id 'FindDeleteUserButton'; Ready
    (Find-Id 'DeleteUserInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $doomed=Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$identityName),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty,$true)))
    } 'issued identity choice'
    $doomed.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    # The account number is an internal key, so this line names the account, its rank and its standing, the way the
    # accounts card titles the row it has open.
    $details=(Find-Id 'DeleteUserDetailsText').Current.Name
    if ($details -match 'USER ID') { throw "Deletion details still print the internal account number: $details" }
    if ($details -notlike ('*'+$identityName+'*')) { throw "Deletion details lost the account name: $details" }
    if (!(Find-Id 'DeleteUserButton').Current.IsEnabled) { throw 'super.admin cannot delete the superuser account it issued.' }
    Capture 'vendor-delete-superuser.png'
    Invoke-Id 'DeleteUserButton'
    $confirm=Wait-For { Find-IdRaw 'DeletionConfirmInput' } 'typed deletion dialog'
    if ((Find-Name 'Delete Permanently').Current.IsEnabled) { throw 'Deletion opens before the typed confirmation.' }
    $confirm.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($identityName)
    Invoke-Name 'Delete Permanently'
    Ready
    if ([int](Invoke-OwnedSql 'SELECT COUNT(*) FROM Users WHERE Id=@id;' @{id=$identityId}) -ne 0) { throw 'The deleted superuser account stayed in the workstation.' }
    [void]$users.Remove('identity')
    Set-Text 'DeleteUserSearchInput' 'super.admin'
    Invoke-Id 'FindDeleteUserButton'; Ready
    (Find-Id 'DeleteUserInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $own=Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'super.admin'),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty,$true)))
    } 'vendor identity choice'
    $own.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ((Find-Id 'DeleteUserButton').Current.IsEnabled) { throw 'The vendor account can delete its own identity.' }
    Write-Output 'PASS super.admin deletes the superuser rank it issued and keeps its own identity undeletable.'
    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    Write-Output 'PASS complete administrator desktop workflow.'
} catch {
    # The cleanup below throws when the fixture app will not exit, and that would hide the real failure.
    Write-Output ("FAILURE=" + $_.Exception.Message)
    try { if ($window) { Capture 'administrator-failure.png' } } catch { Write-Output 'SCREENSHOT_SKIPPED=the last window handle is gone.' }
    # The last used window can belong to a page that has already closed, so the dump goes to the process roots.
    try { Show-ProcessWindows } catch { Write-Output ('WINDOW_DUMP_FAILED=' + $_.Exception.Message) }
    throw
} finally {
    if ($process) {
        for ($attempt=0; $attempt -lt 3 -and !$process.HasExited; $attempt++) {
            $windows=[Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id))
            foreach ($candidate in @($windows | Sort-Object { if ($_.Current.Name -like '*PDF Preview') { 0 } else { 1 } })) {
                try { $candidate.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close() } catch {}
            }
            [void]$process.WaitForExit(3000)
            $process.Refresh()
        }
        if (!$process.HasExited) {
            # Closing the last window only hides the workstation to the tray so the overdue monitoring keeps running,
            # which is what SessionDesktopSmoke asserts, so no close of the fixture can end it. Stop it the way the
            # other desktop smokes stop theirs and only then decide the teardown failed.
            try { $process.Kill() } catch { }
            if (!$process.WaitForExit(15000)) { $exitFailure = "Fixture process $($process.Id) did not exit." }
        }
    }
    foreach ($file in $fixturePdfs) { if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file } }
    foreach ($folder in $fixtureFolders) { if ((Test-Path -LiteralPath $folder) -and !(Get-ChildItem -LiteralPath $folder -Force)) { Remove-Item -LiteralPath $folder } }
    foreach ($user in $users.Values) {
        if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM Users WHERE Id=@id AND Username=@name;' @{id=$user.Id;name=$user.Name}) -ne 1) {
            throw 'Fixture identity changed; refusing cleanup.'
        }
        [void](Invoke-OwnedSql @'
BEGIN IMMEDIATE;
DELETE FROM PasswordResetRequests WHERE UserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM ActivityLog WHERE (ActorUserId=@id OR TargetUserId=@id) AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM laboratoryrequest WHERE CreatedByUserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM LaboratoryRequestSerial WHERE CreatedByUserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM Users WHERE Id=@id AND Username=@name;
COMMIT;
'@ @{id=$user.Id;name=$user.Name})
    }
    # The WinUI host can hand a window to a second process, so any instance of this exact build that started after this
    # run began is stopped as well. Nothing the operator had already opened is touched.
    if ($runStarted) {
        foreach ($orphan in (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($AppPath)) -ErrorAction SilentlyContinue)) {
            if ($orphan.StartTime -lt $runStarted) { continue }
            if ((Get-CimInstance Win32_Process -Filter "ProcessId=$($orphan.Id)").ExecutablePath -ne (Resolve-Path -LiteralPath $AppPath).Path) { continue }
            Stop-Process -Id $orphan.Id -ErrorAction SilentlyContinue
        }
    }
    if ($ownsDirectory -and (Test-Path -LiteralPath $dataDirectory)) {
        # The accounts, records, audits, exports and the changed vendor hash leave with the database file and its key.
        Remove-Item -LiteralPath $dataDirectory -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $dataDirectory) { Write-Output "CLEANUP_INCOMPLETE $dataDirectory" }
        else { Write-Output 'CLEANUP isolated database and its protected key removed' }
    }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
    if ($exitFailure) { throw $exitFailure }
}
