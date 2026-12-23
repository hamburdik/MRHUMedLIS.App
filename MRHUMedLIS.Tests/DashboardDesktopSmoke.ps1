param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$AppPath
)
$ErrorActionPreference = 'Stop'
if (!$AppPath) { $AppPath = Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe' }
if (!(Test-Path $OutputDirectory -PathType Container)) { throw 'Output directory must exist.' }
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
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
Add-Type -TypeDefinition @'
public static class DashboardDesktop {
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool MoveWindow(System.IntPtr hWnd, int x, int y, int width, int height, bool repaint);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);
}
'@
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$dataDirectory = Join-Path $OutputDirectory ('database-' + [Guid]::NewGuid().ToString('N'))
$process = $null
$window = $null
function Wait-For([scriptblock]$condition, [string]$description, [int]$seconds = 30) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Find-Id($id) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Find-Name($name) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function Controls($type) {
    $window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $type))
}
function Control-Names { ((Controls ([Windows.Automation.ControlType]::Text)) | ForEach-Object { $_.Current.Name }) }
function Use-Window($id) {
    $script:window = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))
        foreach ($candidate in $windows) {
            $script:window = $candidate
            if (Find-Id $id) { return $candidate }
        }
    } "window containing $id"
}
function Invoke-Id($id) {
    (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id").GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text($id, $value) {
    (Find-Id $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Ready {
    [void](Wait-For { $c = Find-Id 'AdminStatusText'; $c -and $c.Current.Name -eq 'Ready' } 'administrator ready' 60)
}
# The entry page reports its own status line, which the dashboard shares with the laboratory entries list.
function Ready-Entry {
    [void](Wait-For { $c = Find-Id 'EntriesStatusText'; $c -and $c.Current.Name -eq 'Ready' } 'entry page ready' 60)
}
function Text($id) { (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.Name) { $c } } "text $id").Current.Name }
function Assert([bool]$condition, [string]$message) { if (!$condition) { throw $message } }
function Rect($id) { (Wait-For { $c = Find-Id $id; if ($c -and !$c.Current.IsOffscreen) { $c } } "painted $id").Current.BoundingRectangle }
function Scroll-Host($element) {
    $walker = [Windows.Automation.TreeWalker]::ControlViewWalker
    $node = $element
    while ($node) {
        try {
            $scroll = [Windows.Automation.ScrollPattern]$node.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
            if ($scroll.Current.VerticallyScrollable) { return $scroll }
        } catch { }
        try { $node = $walker.GetParent($node) } catch { $node = $null }
    }
    $null
}
# WinUI gives folded-away cards an empty bounding rectangle, so a stacked card can only be measured once it is painted.
function Show-Element($id) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $scroll = $null
    while ($timer.Elapsed.TotalSeconds -lt 40) {
        $found = Find-Id $id
        if ($found -and !$found.Current.IsOffscreen) { return $found }
        if (!$found) { Start-Sleep -Milliseconds 250; continue }
        if (!$scroll) { $scroll = Scroll-Host $found }
        if (!$scroll) { throw "Nothing above $id can scroll." }
        # A vertical request must carry the pattern's own live horizontal percent or WinUI throws.
        $horizontal = $scroll.Current.HorizontalScrollPercent
        foreach ($step in @(0, 25, 50, 75, 100)) {
            try { $scroll.SetScrollPercent($horizontal, [double]$step) } catch { }
            Start-Sleep -Milliseconds 250
            $check = Find-Id $id
            if ($check -and !$check.Current.IsOffscreen) { return $check }
        }
    }
    throw "Timeout: $id never came into view."
}
function Expect-Value($id, $expected, [string]$label) {
    [void](Wait-For { (Text $id) -eq $expected } "$label reads $expected" 25)
    Write-Output "PASS $label reads $expected."
}
function Tab($id) {
    # A press that lands while the window is still loading is refused, so wait for the tab to accept input again.
    [void](Wait-For {
        $tab = Find-Id $id
        if (!$tab -or !$tab.Current.IsEnabled) { return $false }
        try { $tab.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() } catch { return $false }
        return $true
    } ('tab pressed: ' + $id))
    Ready
}
function Select-Combo($id, $name) {
    # A dropdown stays inert while the page that owns it is still loading, so wait for the control itself.
    $combo = Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled combo $id"
    $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    # WinUI popup choices can be siblings of the ComboBox rather than descendants of it.
    $finder = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true))
    $chosen = $false
    foreach ($attempt in 1..6) {
        if ($expand.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Expanded) { try { $expand.Expand() } catch { } }
        Start-Sleep -Milliseconds 300
        $item = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $finder)
        if ($item -and $item.Current.IsEnabled) {
            try { $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select(); $chosen = $true } catch { }
        }
        if ($chosen) { break }
        try { $expand.Collapse() } catch { }
        Start-Sleep -Milliseconds 400
    }
    if (!$chosen) {
        $rows = $window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
        $detail = @()
        foreach ($row in $rows) { $box = $row.Current.BoundingRectangle; $detail += "[$($box.X),$($box.Y) $($box.Width)x$($box.Height) enabled=$($row.Current.IsEnabled) offscreen=$($row.Current.IsOffscreen)]" }
        Write-Output "COMBO_DIAGNOSTIC=$id $name $($detail -join ' ')"
        throw "Timeout: could not select $name in $id."
    }
    [void](Wait-For { $expand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed } 'combo closed')
}
function Test-Entries($count, $label) {
    $c = Find-Id 'LabFilterText'
    $c -and $c.Current.Name.Contains("$count matching entries") -and $c.Current.Name.Contains($label)
}
function Expect-Entries($count, $label) {
    [void](Wait-For { Test-Entries $count $label } "filtered $label / $count entries" 40)
    if ((Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { throw 'Laboratory entries tab is not selected.' }
    Ready
}
function Back-To-Dashboard {
    # A drill-down leaves a filter behind, so the caption is reset first: a match afterwards can only come from this click.
    $clear = Find-Id 'ClearLabFilterButton'
    if ($clear) {
        try { $clear.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { }
        Ready
        [void](Wait-For { $c = Find-Id 'LabFilterText'; !$c -or !$c.Current.Name.Contains('matching entries') } 'entries filter reset')
    }
    $tab = Find-Id 'DashboardTab'
    if ($tab.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { Tab 'DashboardTab' } else { Ready }
    # Folding the window for the narrow test scrolls the dashboard, so the cards are brought back into view before aiming.
    Show-Element 'RequestsValue' | Out-Null
}
# Chart marks and ring legend rows are buttons named "<Heading>: <spoken figure>", the same contract the status pies use.
function Marks([string]$heading, [string]$fragment) {
    (Controls ([Windows.Automation.ControlType]::Button)) | Where-Object {
        $_.Current.Name.StartsWith($heading + ': ') -and $_.Current.Name.Contains($fragment)
    }
}
function Invoke-Peer($peer) {
    try { $peer.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); return }
    catch { }
    # A list row opened by item click can refuse InvokePattern, so the pointer does what an operator would do.
    $box = $peer.Current.BoundingRectangle
    if ($peer.Current.IsOffscreen -or $box.Width -lt 2 -or $box.Height -lt 2) { return }
    [void][DashboardDesktop]::SetForegroundWindow($process.MainWindowHandle)
    [void][DashboardDesktop]::SetCursorPos([int]($box.X + $box.Width / 2), [int]($box.Y + $box.Height / 2))
    Start-Sleep -Milliseconds 250
    [DashboardDesktop]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
    [DashboardDesktop]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
}
function Click-Mark([scriptblock]$candidates, [int]$count, [string]$label) {
    Back-To-Dashboard
    # Redrawing a card can leave its previous mark in the automation tree, and invoking that copy navigates nowhere,
    # so every candidate is tried until the entries list reports the records this mark counted.
    $tried = @()
    $outer = [Diagnostics.Stopwatch]::StartNew()
    while ($outer.Elapsed.TotalSeconds -lt 90) {
        foreach ($peer in (& $candidates)) {
            $key = ($peer.GetRuntimeId() -join '.')
            if ($tried -contains $key) { continue }
            $tried += $key
            Invoke-Peer $peer
            $inner = [Diagnostics.Stopwatch]::StartNew()
            do { $done = Test-Entries $count $label } while (!$done -and $inner.Elapsed.TotalSeconds -lt 8)
            if ($done) { Expect-Entries $count $label; return }
            Back-To-Dashboard
        }
        Start-Sleep -Milliseconds 400
    }
    $notes = @("wanted=$count/$label")
    foreach ($probe in @('RequestsValue', 'ReceivedChartSummary', 'LabFilterText', 'AdminStatusText')) {
        $c = Find-Id $probe
        if ($c) { $notes += "$probe=" + $c.Current.Name }
    }
    $notes += 'marks=' + (((& $candidates) | ForEach-Object { $_.Current.Name }) -join ' + ')
    throw ('Timeout: ' + ($notes -join ' | ') + ' did not navigate after ' + $tried.Count + ' marks')
}
function Recent-Rows {
    # The newest request sits under the charts, so the dashboard is scrolled to the table before its row is aimed at.
    try { Show-Element 'RecentEntriesList' | Out-Null } catch { }
    $list = Find-Id 'RecentEntriesList'
    if (!$list) { return @() }
    $list.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem)) | Select-Object -First 1
}
function Capture([string]$name) {
    [void][DashboardDesktop]::DwmFlush()
    $r = $window.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$r.Width, [int]$r.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bitmap.Size); $bitmap.Save((Join-Path $OutputDirectory $name)) }
    finally { $graphics.Dispose(); $bitmap.Dispose() }
}
try {
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $password = 'Ui!26-' + [Guid]::NewGuid().ToString('N')
    $hash = [BCrypt.Net.BCrypt]::HashPassword($password, 12)
    $users = @{}
    foreach ($name in @('dashadmin', 'dashmt', 'dashmt2')) {
        $role = if ($name -eq 'dashadmin') { 'Laboratory Administrator' } else { 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' }
        $users[$name] = [int](Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Ana','Tester',@email,@hash,RoleId,'Active' FROM Roles WHERE RoleName=@role RETURNING Id;
'@ @{name=$name;email="$name@example.invalid";hash=$hash;role=$role})
    }
    # Three requests: one released and printed, two awaiting release, across two days and two technologists.
    $entries = @()
    for ($i=0; $i -lt 3; $i++) {
        $entries += [int](Invoke-SqliteScalar @'
INSERT INTO laboratoryrequest(PatientId,PatientName,FirstName,LastName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
VALUES(@patientId,@name,'Alpha','Patient','Test address','1990-01-02','Female','Single','TEST-PHY',@received,@released,'Serum',@creator,@code,@serial,@submission,@hash) RETURNING EntryId;
'@ @{patientId="DASH-$i";name='Alpha Patient';received=$(if ($i -eq 2) {'2026-10-02 09:00:00'} else {'2026-10-01 09:00:00'});released=$(if ($i -eq 0) {'2026-10-01 12:00:00'} else {$null});creator=$(if ($i -eq 2) {$users.dashmt2} else {$users.dashmt});code=$(if ($i -eq 1) {'LABHEMA'} else {'LABCLCH'});serial=($i+1);submission=[Guid]::NewGuid().ToString();hash=('A'*64)})
    }
    [void](Invoke-SqliteScalar @'
INSERT INTO ActivityLog(ActorUserId,ActorUsername,Action,EntryId,Details) VALUES
(@mt,'dashmt','LaboratoryPdfReprinted',@entry,'');
SELECT 1;
'@ @{mt=$users.dashmt;entry=$entries[0]})
    $process = Start-Process $AppPath -PassThru
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'login ready')
    Set-Text 'UsernameInput' 'dashadmin'
    (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Set-Text 'PasswordRevealInput' $password
    $captcha = ((Control-Names) | Where-Object { $_ -match '^[A-Z2-9]$' }) -join ''
    Set-Text 'CaptchaInput' $captcha
    Invoke-Id 'LoginButton'
    Use-Window 'DashboardTab'
    Ready

    Assert ((Find-Id 'LaboratoryStatusTab') -eq $null) 'The retired Laboratory Status tab is still in the strip.'
    Assert ((Find-Id 'RefreshStatusButton') -eq $null) 'The retired status charts are still painted.'
    Assert ((Find-Id 'DashboardTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::On) 'The dashboard is not selected on startup.'
    Assert ((Find-Id 'UsersTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [Windows.Automation.ToggleState]::On) 'Users is selected while the dashboard is painted.'
    Assert ((Rect 'DashboardTab').X -lt (Rect 'UsersTab').X) 'The dashboard tab is not before Users.'
    Write-Output 'PASS the dashboard is the startup tab before Users and the status tab is gone.'

    Expect-Value 'RequestsValue' '3' 'Saved requests'
    Expect-Value 'RequestsSubValue' '1' 'Released inside the requests tile'
    Expect-Value 'ReleasedValue' '1' 'Released'
    Expect-Value 'ReleasedSubValue' '2' 'Awaiting release'
    Expect-Value 'PrintValue' '1' 'Done print'
    Expect-Value 'PrintSubValue' '2' 'PDF not generated'
    Expect-Value 'OverdueValue' '2' 'Overdue'
    Expect-Value 'OverdueSubValue' '0' 'Within one hour'
    Expect-Value 'EntriesCountText' '3 newest of 3 records' 'Recent request count'

    foreach ($heading in @('Requests Received per Day','Released Requests by Laboratory Request','Requests Released per Day','Records by Medical Technologist')) {
        Assert ((Find-Name $heading) -ne $null) "The dashboard is missing the $heading card."
    }
    Write-Output 'PASS all four dashboard chart cards are titled.'
    Assert ((Text 'ReceivedChartSummary') -eq '3 records across 2 days') ('Unexpected received series: ' + (Text 'ReceivedChartSummary'))
    Assert ((Text 'ReleasedChartSummary') -eq '1 record across 1 day') ('Unexpected released series: ' + (Text 'ReleasedChartSummary'))
    Assert ((Text 'TypeChartSummary') -eq '1 record across 1 category') ('Unexpected category series: ' + (Text 'TypeChartSummary'))
    # The ring separates its two counts with the same bullet the status charts already use.
    Assert ((Text 'TechnologistChartSummary') -like '3 records * 2 categories') ('Unexpected ring summary: ' + (Text 'TechnologistChartSummary'))
    Write-Output 'PASS each chart counts its own series the way the seeded records demand.'

    $wide = $window.Current.BoundingRectangle
    # The tile cards are Borders, which publish no automation peer, so the row is measured from the numbers they hold.
    $row = (Rect 'RequestsValue').Y
    foreach ($card in @('ReleasedValue','PrintValue','OverdueValue')) { Assert ([Math]::Abs((Rect $card).Y - $row) -lt 3) "$card did not join the first tile row while maximised." }
    Assert ((Rect 'ReleasedValue').X -gt (Rect 'RequestsValue').X) 'Tiles are not ordered left to right.'
    Assert ([Math]::Abs((Rect 'ReceivedChartSummary').Y - (Rect 'TypeChartSummary').Y) -lt 3) 'Chart cards did not share a row while maximised.'
    Assert ((Rect 'TechnologistChartSummary').X -gt (Rect 'EntriesCountText').X) 'The ring did not sit beside the recent table while maximised.'
    Capture 'dashboard-maximised.png'
    Write-Output 'PASS a wide window shows four tiles, three charts, and the ring beside the table.'

    [void][DashboardDesktop]::MoveWindow([IntPtr]$window.Current.NativeWindowHandle, 120, 80, 1080, 760, $true)
    # Folding pushes cards past the viewport. Column membership is read from X, which no vertical scroll offset can move.
    $first = (Show-Element 'RequestsValue').Current.BoundingRectangle
    $last = (Show-Element 'OverdueValue').Current.BoundingRectangle
    Assert ([Math]::Abs($last.X - $first.X) -lt 40) "Tiles did not fold: first tile at $($first.X), fourth at $($last.X)."
    $recv = (Show-Element 'ReceivedChartSummary').Current.BoundingRectangle
    $rel = (Show-Element 'ReleasedChartSummary').Current.BoundingRectangle
    Assert ([Math]::Abs($rel.X - $recv.X) -lt 40) "Charts did not wrap: received at $($recv.X), released at $($rel.X)."
    $table = (Show-Element 'RecentEntriesList').Current.BoundingRectangle
    $ring = (Show-Element 'TechnologistChartSummary').Current.BoundingRectangle
    Assert ([Math]::Abs($ring.X - $table.X) -lt 40) "Ring and table did not stack: table at $($table.X), ring at $($ring.X)."
    Capture 'dashboard-narrow.png'
    Write-Output 'PASS a narrow window stacks the tiles, the charts, and the ring under the table.'

    [void][DashboardDesktop]::MoveWindow([IntPtr]$window.Current.NativeWindowHandle, [int]$wide.X, [int]$wide.Y, [int]$wide.Width, [int]$wide.Height, $true)
    Invoke-Id 'DashboardRefreshButton'; Ready
    Expect-Value 'RequestsValue' '3' 'Saved requests after refresh'

    # Every figure, chart mark, ring segment and recent request opens the Laboratory Entries tab on exactly its own records.
    Click-Mark { Find-Id 'RequestsTile' } 3 'All saved laboratory requests'
    Click-Mark { Find-Id 'RequestsReleasedTile' } 1 'Released laboratory requests'
    Click-Mark { Find-Id 'ReleasedTile' } 1 'Released laboratory requests'
    Click-Mark { Find-Id 'AwaitingReleaseTile' } 2 'Awaiting release'
    Click-Mark { Find-Id 'PrintTile' } 1 'PDF generated'
    Click-Mark { Find-Id 'UnprintedTile' } 2 'PDF not generated'
    Click-Mark { Find-Id 'OverdueTile' } 2 'Overdue past one hour'
    Click-Mark { Find-Id 'WithinHourTile' } 0 'one hour'
    Write-Output 'PASS every tile figure opens the entries list on the records it counted.'

    Click-Mark { Marks 'Requests Received per Day' 'Oct 1' } 2 'Received Date and Time: Oct 1'
    Click-Mark { Marks 'Requests Received per Day' 'Oct 2' } 1 'Received Date and Time: Oct 2'
    Click-Mark { Marks 'Requests Released per Day' 'Oct 1' } 1 'Released Date and Time: Oct 1'
    Click-Mark { Marks 'Released Requests by Laboratory Request' 'CLINICAL CHEMISTRY' } 1 'Laboratory Type (released): CLINICAL CHEMISTRY'
    Click-Mark { Marks 'Records by Medical Technologist' "Ana Tester (USER ID $($users.dashmt))" } 2 'Medical Technologist Name: Ana Tester'
    Write-Output 'PASS each chart mark and ring row opens only its own records.'

    $newest = ($entries | Measure-Object -Maximum).Maximum
    Click-Mark { Recent-Rows } 1 "Laboratory Entry #$newest"
    Write-Output 'PASS a recent request row opens the entries list on that entry alone.'

    Tab 'ActivityLogTab'
    Assert ((Find-Id 'ActivityUserInput') -ne $null) 'The activity log account filter is missing.'
    Select-Combo 'ActivityUserInput' "dashmt (USER ID $($users.dashmt))"
    [void](Wait-For { $c = Find-Id 'ActivityFilterText'; $c -and $c.Current.Name.Contains('Users Activity: dashmt') } 'activity narrowed to one account' 40)
    Write-Output 'PASS the activity log narrows to one account from its own filter.'

    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    Write-Output 'PASS the dashboard refresh button reloads the same counts and sign-out still works.'

    Set-Text 'UsernameInput' 'dashmt'
    (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Set-Text 'PasswordRevealInput' $password
    $captcha = ((Control-Names) | Where-Object { $_ -match '^[A-Z2-9]$' }) -join ''
    Set-Text 'CaptchaInput' $captcha
    Invoke-Id 'LoginButton'
    Use-Window 'DashboardTab'
    Assert ((Rect 'DashboardTab').X -lt (Rect 'RequestEntryTab').X) 'The Laboratory Dashboard tab is not first on the entry page.'
    Assert ((Rect 'RequestEntryTab').X -lt (Rect 'LaboratoryEntriesTab').X) 'Patient Laboratory Request is not between the dashboard and Laboratory Entries.'
    Assert ((Find-Id 'DashboardTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [Windows.Automation.ToggleState]::On) 'The Laboratory Dashboard is not the landing page after login.'
    Assert ((Find-Id 'DashboardTab').Current.Name -ceq 'Laboratory Dashboard') 'The entry page dashboard tab is not named Laboratory Dashboard.'
    Write-Output 'PASS the technologist lands on the Laboratory Dashboard with Patient Laboratory Request beside it.'

    # The status line still carries Ready from the previous action, so the figures themselves prove the load finished.
    [void](Wait-For { $c = Find-Id 'RequestsValue'; $c -and $c.Current.Name -match '^[0-9]+$' } 'technologist dashboard painted' 40)
    Ready-Entry
    Capture 'staff-dashboard.png'
    Expect-Value 'RequestsValue' '3' 'Technologist dashboard counts every saved request'
    (Find-Id 'RequestsTile').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    [void](Wait-For { $c = Find-Id 'LabFilterText'; $c -and $c.Current.Name.Contains('3 matching entries') -and $c.Current.Name.Contains('All saved laboratory requests') } 'technologist dashboard drill-down' 40)
    if ((Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { throw 'The entries tab did not open for the technologist drill-down.' }
    Ready-Entry
    Capture 'staff-dashboard-entries.png'
    Write-Output 'PASS a technologist tile opens this page on the records it counted.'
    Invoke-Id 'SignOutButton'
    Use-Window 'LoginButton'
    Write-Output 'PASS the entry page dashboard signs out cleanly.'
    Write-Output "SCREENSHOTS=$OutputDirectory"
} catch {
    if ($window) {
        Capture 'dashboard-failure.png'
        Write-Output ('UI_DIAGNOSTIC=' + ((Control-Names) -join ' | '))
    }
    throw
} finally {
    if ($process -and !$process.HasExited) {
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) { $process.Kill(); [void]$process.WaitForExit(5000) }
    }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
}
