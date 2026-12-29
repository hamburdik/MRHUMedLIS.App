param(
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe')
)
# Overdue tray smoke. Creates one fixture account and two fixture requests on a disposable database of its own, and
# stops only the process it starts. The workstation keeps its records; the fixture password is never printed.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
# BCrypt 4.2.0 ships its net48 assembly as BCrypt-Net-Next.dll, and that build is .NET Standard, so
# PowerShell 5.1 needs the facade DLLs from the cache before it will hash a fixture password.
foreach ($facade in @('System.Runtime.CompilerServices.Unsafe','System.Memory')) {
    $dependency = Get-ChildItem -Path (Join-Path $env:USERPROFILE ".nuget/packages/$($facade.ToLower())") -Recurse -Filter "$facade.dll" -ErrorAction SilentlyContinue | Where-Object FullName -match 'lib.net4' | Sort-Object FullName -Descending | Select-Object -First 1
    if (!$dependency) { throw "$facade is not restored in the NuGet cache." }
    Add-Type -Path $dependency.FullName
}
$bcryptDll = Get-ChildItem -Path (Join-Path $env:USERPROFILE '.nuget/packages/bcrypt.net-next') -Recurse -Include 'BCrypt.Net-Next.dll','BCrypt-Net-Next.dll' |
    Where-Object FullName -match 'bcrypt.net-next.+.lib.net48.' | Sort-Object FullName -Descending | Select-Object -First 1
if (!$bcryptDll) { throw 'BCrypt.Net-Next is not restored in the NuGet cache.' }
# Windows PowerShell binds by exact assembly version, so serve the BCrypt dependencies from the NuGet cache.
$packageRoot = Join-Path $env:USERPROFILE '.nuget/packages'
$resolve = [ResolveEventHandler] {
    param($sender, $event)
    $name = ($event.Name -split ',')[0].Trim()
    $candidate = Get-ChildItem -Path $packageRoot -Recurse -Filter "$name.dll" -ErrorAction SilentlyContinue |
        Where-Object FullName -match 'lib.(net461|net462|netstandard2.0).' | Select-Object -First 1
    if ($candidate) { [Reflection.Assembly]::LoadFrom($candidate.FullName) }
}
[AppDomain]::CurrentDomain.add_AssemblyResolve($resolve)
Add-Type -Path $bcryptDll.FullName
Add-Type -TypeDefinition @'
public static class TrayNative {
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr SendMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsIconic(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr h, int nCmdShow);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern System.IntPtr FindWindow(string className, string title);
    public struct POINT { public int X; public int Y; }
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr WindowFromPoint(POINT point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint processId);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder className, int maxCount);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT rect);
}
'@
if (!(Test-Path -LiteralPath $AppPath -PathType Leaf)) { throw "Build the app before running this smoke. Missing: $AppPath" }
if (Get-Process -Name 'MRHUMedLIS.App' -ErrorAction SilentlyContinue) { throw 'Close the running MRHUMedLIS window first; two trays would fight over the alerts.' }

$fixture = 'tray_' + [Guid]::NewGuid().ToString('N').Substring(0, 16)
$password = 'Tray!26-' + [Guid]::NewGuid().ToString('N')
$hash = [BCrypt.Net.BCrypt]::HashPassword($password, 12, $false)
if ($hash -notmatch '^\$2[aby]\$12\$') { throw 'Fixture password hash is not a bcrypt cost-12 hash.' }
$users = @{}
$entries = @()
$startedAt = Get-Date
$process = $null
$failures = [Collections.Generic.List[string]]::new()
$script:bannerNotes = [Collections.Generic.List[string]]::new()
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$dataDirectory = Join-Path ([IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')) ('MRHUTray_' + [Guid]::NewGuid().ToString('N'))
$ownsDirectory = $false
$script:window = $null
$script:windowHandle = [IntPtr]::Zero

function Wait-For([scriptblock]$condition, [string]$description = 'desktop state', [int]$seconds = 20) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Try-Wait([scriptblock]$condition, [int]$seconds = 20) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    $result
}
function Check([bool]$condition, [string]$description) {
    if ($condition) { Write-Output "PASS $description" }
    else { $failures.Add($description); Write-Output "FAIL $description" }
}
function Find-Id($id, $parent = $null) {
    if (!$parent) { $parent = [Windows.Automation.AutomationElement]::FromHandle($script:windowHandle) }
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function App-Windows {
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))
}
function Use-Window($id) {
    $script:window = Wait-For {
        foreach ($candidate in (App-Windows)) { $found = Find-Id $id $candidate; if ($found) { return $candidate } }
    } "window containing $id"
    $script:windowHandle = [IntPtr]$window.Current.NativeWindowHandle
}
function Set-Text($id, $value) {
    (Wait-For { Find-Id $id } $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Invoke-Id($id) {
    (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id").GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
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
function Tray-Dump {
    $names = @()
    foreach ($button in (Tray-Buttons)) { $names += ($button.Current.Name -replace '\s+', ' ') }
    Write-Output "TRAYSCAN $($names.Count): $($names -join ' | ')"
}
# Windows 11 parks freshly added icons in the overflow flyout, which is only realized once it is open. The
# chevron toggles on invoke, so expand it through its pattern and leave it alone when it is already open.
function Open-Overflow {
    foreach ($button in (Tray-Buttons)) {
        if ($button.Current.Name -notmatch 'Show Hidden Icons') { continue }
        try {
            $expand = $button.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
            if ($expand.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Collapsed) { return $true }
            $expand.Expand()
        } catch { $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
        Start-Sleep -Milliseconds 900
        return $true
    }
    $false
}
# A killed process leaves its icon in the overflow island, so match the live tooltip phrase rather than the
# brand alone; the app-list button is named "MRHUMedLIS.App - 1 running window".
function Tray-Icon {
    foreach ($button in (Tray-Buttons)) {
        if ($button.Current.Name -like '*Remarks: OVERDUE*') { return $button }
    }
    $null
}
function Wait-TrayIcon([int]$seconds = 60) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $seconds) {
        $current = Tray-Icon
        if ($current) { return $current }
        [void](Open-Overflow)
        $current = Tray-Icon
        if ($current) { return $current }
        Start-Sleep -Milliseconds 1000
    }
    $null
}
function Try-Invoke($element) {
    if (!$element) { return $false }
    try { $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); $true }
    catch { Write-Output "INVOKE skipped: $($_.Exception.Message)"; $false }
}
function Add-OverdueEntry($label) {
    $received = (Get-Date).AddHours(-2).ToString('yyyy-MM-dd HH:mm')
    $id = Invoke-SqliteScalar @'
INSERT INTO laboratoryrequest
    (PatientId, PatientName, FirstName, MiddleName, LastName, LaboratoryCode, SerialNumber, PatientAddress,
     DateOfBirth, Sex, CivilStatus, PhysicianId, DateTimeReceived, Specimen, CreatedByUserId, SubmissionId, PayloadHash)
VALUES (@patient, @label, 'Tray', 'Smoke', 'Fixture', 'LABCLCH', @serial, 'Fixture address',
    '1990-01-02', 'Female', 'Single', 'Fixture physician', @received, 'Smoke specimen', @creator, @submission, @hash)
RETURNING EntryId;
'@ @{patient=$fixture+$label; label='Tray Smoke Fixture'; serial=(Get-Random -Minimum 900000 -Maximum 999999);
    received=$received; creator=$users.super.Id; submission=[Guid]::NewGuid().ToString(); hash=('A' * 64)}
    if (!$id) { throw "Could not create the $label overdue fixture." }
    $script:entries += [int]$id
    [int]$id
}
# A request is bannered once and then written off in the alerted ledger, so the click step re-arms its own fixture
# rather than racing the alert that fired while the operator was still signing in. The ledger goes back to the rows
# that were overdue before the run, which leaves the fixtures fresh for the next cycle of the monitor. Only this
# run's disposable database is touched.
function Re-ArmFixtureAlerts {
    [void](Invoke-SqliteScalar @'
UPDATE ApplicationSettings SET SettingValue =
    (SELECT IFNULL(GROUP_CONCAT(EntryId), '') FROM laboratoryrequest
     WHERE DateTimeReleased IS NULL AND DateTimeReceived < datetime('now','localtime','-60 minutes')
       AND PatientId NOT LIKE @fixture)
WHERE SettingKey = 'LaboratoryOverdueAlertedEntries';
'@ @{fixture=$fixture + '%'})
    Write-Output 'LEDGER fixture alerts re-armed for the next monitor cycle'
}
# The shell paints an alert into a window that UI Automation does not list among the desktop's root children and
# that EnumWindows skips as well, so the banner is found by asking the desktop who owns the pixels of the
# notification corner. Every window already standing there is recorded first and a banner is the window whose
# coverage of the corner grows, which leaves the taskbar, the desktop and the operator's own windows unclickable.
function Banner-Owners {
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $owners = @{}
    for ($y = $screen.Bottom - 300; $y -lt $screen.Bottom - 56; $y += 16) {
        for ($x = $screen.Right - 560; $x -lt $screen.Right - 4; $x += 16) {
            $point = New-Object TrayNative+POINT
            $point.X = $x; $point.Y = $y
            $hwnd = [TrayNative]::WindowFromPoint($point)
            if ($hwnd -eq [IntPtr]::Zero) { continue }
            $key = [int]$hwnd
            if ($owners.ContainsKey($key)) { $owners[$key] = $owners[$key] + 1 } else { $owners[$key] = 1 }
        }
    }
    $owners
}
function Describe-Window($hwnd) {
    $class = New-Object System.Text.StringBuilder 256
    [void][TrayNative]::GetClassName($hwnd, $class, 256)
    $owner = [uint32]0
    [void][TrayNative]::GetWindowThreadProcessId($hwnd, [ref]$owner)
    $box = New-Object TrayNative+RECT
    [void][TrayNative]::GetWindowRect($hwnd, [ref]$box)
    @{ Class = $class.ToString(); Pid = [int]$owner; Box = $box }
}
# The notification-area island, the overflow flyout it opens and the tray band itself all answer for points in the
# corner without being an alert. The icon lives inside the shell's island, so treating that as a banner meant clicking
# the slot the flyout hands to whatever icon happens to live there.
function Test-TrayHost([string]$class) {
    ($class -match 'TopLevelWindowForOverflowXamlIsland|XamlExplorerHostIslandWindow|TrayNotifyWnd|Shell_TrayWnd')
}
# A banner is roughly a hand wide and a few lines tall, so a corner window of any other shape is a flyout or a
# panel the operator has open rather than the alert this step means to click.
function Test-BannerShape($box) {
    $width = $box.Right - $box.Left
    $height = $box.Bottom - $box.Top
    ($width -ge 200 -and $width -le 900 -and $height -ge 60 -and $height -le 500)
}
function Wait-OverdueBanner($before, [int]$seconds, [string]$tag = 'wait') {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $frame = 0
    $reported = @{}
    while ($timer.Elapsed.TotalSeconds -lt $seconds) {
        foreach ($pair in (Banner-Owners).GetEnumerator()) {
            $growth = $pair.Value
            if ($before.ContainsKey($pair.Key)) { $growth = $pair.Value - $before[$pair.Key] }
            if ($growth -lt 40) { continue }
            $hwnd = [IntPtr]$pair.Key
            $seen = Describe-Window $hwnd
            # An alert belongs to the shell's notification host, never to the app being watched, so the operator's own
            # windows growing into the corner cannot be taken for one.
            if ((Test-TrayHost $seen.Class) -or ($seen.Pid -eq [int]$process.Id) -or !(Test-BannerShape $seen.Box)) {
                if (!$reported.ContainsKey($pair.Key)) {
                    $reported[$pair.Key] = $true
                    $script:bannerNotes += ('BANNER ' + $tag + ' corner window skipped class=' + $seen.Class +
                        ' pid=' + $seen.Pid + ' box=' + $seen.Box.Left + ',' + $seen.Box.Top + ' ' +
                        ($seen.Box.Right - $seen.Box.Left) + 'x' + ($seen.Box.Bottom - $seen.Box.Top))
                }
                continue
            }
            $script:bannerNotes += ('BANNER ' + $tag + ' owner grew hwnd=' + $pair.Key + ' pid=' + $seen.Pid + ' class=' + $seen.Class +
                ' hits=' + $pair.Value + ' after=' + [int]$timer.Elapsed.TotalSeconds + 's box=' + $seen.Box.Left + ',' +
                $seen.Box.Top + ' ' + ($seen.Box.Right - $seen.Box.Left) + 'x' + ($seen.Box.Bottom - $seen.Box.Top))
            return @{ Handle = $hwnd; Class = $seen.Class; Box = $seen.Box }
        }
        if ($frame -lt 6 -and $timer.Elapsed.TotalSeconds -ge ($frame * 10)) {
            $frame++
            $path = Join-Path $env:TEMP ('mrhu-banner-' + $tag + '-' + $frame + '.png')
            Capture-Desktop $path
            # Held aside rather than written here: anything this function sends to the pipeline would be taken as the
            # banner it is reporting, so the caller empties the notes once the wait is over.
            $script:bannerNotes += 'BANNERFRAME ' + $tag + ' ' + $frame + ' at ' + [int]$timer.Elapsed.TotalSeconds + 's saved ' + $path
        }
        Start-Sleep -Milliseconds 300
    }
    $null
}
function Flush-BannerNotes {
    foreach ($note in $script:bannerNotes) { Write-Output $note }
    $script:bannerNotes.Clear()
}
function Trace-CornerOwners {
    foreach ($pair in (Banner-Owners).GetEnumerator()) {
        $seen = Describe-Window ([IntPtr]$pair.Key)
        Write-Output ('CORNER hwnd=' + $pair.Key + ' pid=' + $seen.Pid + ' class=' + $seen.Class + ' hits=' + $pair.Value +
            ' box=' + $seen.Box.Left + ',' + $seen.Box.Top + ' ' + ($seen.Box.Right - $seen.Box.Left) + 'x' + ($seen.Box.Bottom - $seen.Box.Top))
    }
}
# Windows files an unpackaged app's alerts under a notification identity derived from the executable path, and that
# identity can be switched off per build in the notification settings. A disabled identity accepts the alert into the
# inbox and renders nothing, so a run that finds no banner has to say whether the desktop was ever going to show one.
function Trace-NotificationState {
    $aumid = ((Get-Item -LiteralPath $AppPath).FullName -replace '\\', '.')
    $guid = (Get-ItemProperty ('HKCU:\Software\Classes\AppUserModelId\' + $aumid) -ErrorAction SilentlyContinue).NotificationGUID
    if (!$guid) { Write-Output ('NOTIFY no notification identity registered for ' + $aumid); return }
    $settings = Get-Item ('HKCU:\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\' + $guid) -ErrorAction SilentlyContinue
    if (!$settings) { Write-Output ('NOTIFY no notification settings for ' + $guid); return }
    $enabled = $settings.GetValue('Enabled')
    $added = $settings.GetValue('LastNotificationAddedTime')
    $when = 'never'
    if ($null -ne $added) { try { $when = ([DateTime]::FromFileTime([int64]$added)).ToString('yyyy-MM-dd HH:mm:ss') } catch { } }
    Write-Output ('NOTIFY guid=' + $guid + ' enabled=' + $enabled + ' lastAdded=' + $when +
        ' count=' + $settings.GetValue('PeriodicNotificationCount'))
}
# A banner parked over the notification area takes the tray right click for itself and answers with its own menu,
# and the shell holds it up past its display duration while an automation client is attached. The banner's text is
# not reliably reachable through UI Automation, so read the window that owns the icon point instead and dismiss
# that window: its close slot is its own top-right corner, which no toast height or stack moves. Each pass reports
# what owned the point, so a run shows whether a banner stood there at all rather than only that the menu opened.
function Clear-TrayBanner($icon) {
    if (!$icon) { return }
    $rect = $icon.Current.BoundingRectangle
    $iconHost = [IntPtr]::Zero
    $node = $icon
    for ($depth = 0; $depth -lt 8 -and $node; $depth++) {
        try { if ($node.Current.NativeWindowHandle -ne 0) { $iconHost = [IntPtr][int]$node.Current.NativeWindowHandle; break } } catch { break }
        try { $node = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($node) } catch { break }
    }
    $point = New-Object TrayNative+POINT
    $point.X = [int]($rect.X + $rect.Width / 2)
    $point.Y = [int]($rect.Y + $rect.Height / 2)
    for ($pass = 1; $pass -le 4; $pass++) {
        $cover = [TrayNative]::WindowFromPoint($point)
        $owner = [uint32]0
        if ($cover -ne [IntPtr]::Zero) { [void][TrayNative]::GetWindowThreadProcessId($cover, [ref]$owner) }
        $class = ''
        if ($cover -ne [IntPtr]::Zero) {
            $builder = New-Object System.Text.StringBuilder 256
            [void][TrayNative]::GetClassName($cover, $builder, 256)
            $class = $builder.ToString()
        }
        $ownerName = if ($owner) { (Get-Process -Id ([int]$owner) -ErrorAction SilentlyContinue).ProcessName } else { 'none' }
        # The icon sits inside the shell's own notification-area island, so in a clean run that window answers for the
        # point rather than anything standing over it. Only a window outside the tray's plumbing is dismissed; the
        # app's own island is the icon's host by way of the process.
        if ($cover -eq [IntPtr]::Zero -or $cover -eq $iconHost -or [int]$owner -eq [int]$process.Id -or (Test-TrayHost $class)) {
            Write-Output "BANNER pass=$pass icon clear proc=$ownerName class=$class"
            return
        }
        $box = New-Object TrayNative+RECT
        [void][TrayNative]::GetWindowRect($cover, [ref]$box)
        Write-Output "BANNER pass=$pass covered by hwnd=$cover proc=$ownerName class=$class box=$($box.Left),$($box.Top),$($box.Right),$($box.Bottom)"
        $close = $null
        try {
            $host = [Windows.Automation.AutomationElement]::FromHandle($cover)
            foreach ($candidate in $host.FindAll([Windows.Automation.TreeScope]::Descendants,
                    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button))) {
                if ("$($candidate.Current.Name)" -match 'Close') { $close = $candidate; break }
            }
        } catch { }
        if (!(Try-Invoke $close)) {
            [void][TrayNative]::SetCursorPos($box.Right - 30, $box.Top + 22)
            Start-Sleep -Milliseconds 250
            [TrayNative]::mouse_event(0x2, 0, 0, 0, [UIntPtr]::Zero)
            [TrayNative]::mouse_event(0x4, 0, 0, 0, [UIntPtr]::Zero)
        }
        Start-Sleep -Milliseconds 700
    }
    Write-Output 'BANNER the icon point stays covered'
}
# One overdue request keeps the labelled balloon line; several are listed one name-and-clock line each with a
# single remarks line, and "(+N more)" counts whatever the 127-character shell tip cannot hold.
function Overdue-Tip([int]$total) {
    if ($total -gt 1) { return "*Remarks: OVERDUE*" }
    "*Patient Name:* Elapsed:* Remarks: OVERDUE*"
}
function Tip-RequestCount([string]$tip) {
    $listed = [regex]::Matches($tip, '\d{2,}:\d{2}:\d{2}').Count
    $more = [regex]::Match($tip, '\(\+(\d+) more\)')
    if ($more.Success) { return $listed + [int]$more.Groups[1].Value }
    $listed
}
function Capture-NotificationArea([string]$path) {
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $width = [Math]::Min(760, $bounds.Width)
    $height = [Math]::Min(430, $bounds.Height)
    $bitmap = New-Object System.Drawing.Bitmap $width, $height
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($bounds.Right - $width, $bounds.Bottom - $height, 0, 0, $bitmap.Size)
    $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $graphics.Dispose()
    $bitmap.Dispose()
}
# A banner the shell renders somewhere other than the notification corner is invisible to the enumeration above, so
# the wait leaves whole-desktop frames behind and the run can be read with eyes rather than inferred from a miss.
function Capture-Desktop([string]$path) {
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bitmap = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($bounds.X, $bounds.Y, 0, 0, $bitmap.Size)
    $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $graphics.Dispose()
    $bitmap.Dispose()
}

try {
    # The monitor this smoke watches counts the requests of whichever database the workstation opens, so the run keeps
    # its own: the fixture accounts, their overdue entries, the alert banners and the alerted-entry ledger all sit in a
    # throwaway database that leaves with the run instead of settling in the clinic records.
    if (Test-Path -LiteralPath $dataDirectory) { throw 'Unique temporary directory already exists.' }
    [void][IO.Directory]::CreateDirectory($dataDirectory)
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $databasePath = [IO.Path]::GetFullPath((Invoke-SqliteScalar "SELECT file FROM pragma_database_list WHERE name='main';"))
    if ([IO.Path]::GetDirectoryName($databasePath) -ine $dataDirectory) { throw 'Harness did not use the isolated database.' }
    $ledgerBefore = Invoke-SqliteScalar "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey='LaboratoryOverdueAlertedEntries';"
    $id = Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Tray','Fixture',@email,@hash,RoleId,'Active' FROM Roles WHERE RoleName='Superuser' RETURNING Id;
'@ @{name=$fixture+'_super'; email=$fixture+'@example.invalid'; hash=$hash}
    if (!$id) { throw 'Superuser role is not installed.' }
    $users.super = @{Id=[int]$id; Name=$fixture+'_super'}
    $baseline = [int](Invoke-SqliteScalar "SELECT COUNT(*) FROM laboratoryrequest WHERE DateTimeReleased IS NULL AND DateTimeReceived < datetime('now','localtime','-60 minutes');")
    # Pre-existing overdue rows would raise their own banners and make the click target ambiguous, so mark
    # them as already alerted for this run only; the original ledger is restored in the finally block.
    [void](Invoke-SqliteScalar @'
INSERT INTO ApplicationSettings (SettingKey, SettingValue)
VALUES ('LaboratoryOverdueAlertedEntries',
    (SELECT IFNULL(GROUP_CONCAT(EntryId), '') FROM laboratoryrequest
     WHERE DateTimeReleased IS NULL AND DateTimeReceived < datetime('now','localtime','-60 minutes')))
ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
'@)
    $first = Add-OverdueEntry 'a'

    $process = Start-Process -FilePath $AppPath -PassThru
    Use-Window 'LoginButton'
    Set-Text 'UsernameInput' $users.super.Name
    (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Set-Text 'PasswordRevealInput' $password
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $captcha = ($texts | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Set-Text 'CaptchaInput' $captcha
    # The monitor raises its first alert the moment the entry window opens and that banner lives only a few seconds, so
    # the corner is recorded before the sign-in click and read again as soon as the dashboard answers.
    $corner = Banner-Owners
    Invoke-Id 'LoginButton'
    Use-Window 'AdminStatusText'
    [void](Wait-For { $s = Find-Id 'AdminStatusText'; $s -and $s.Current.Name -eq 'Ready' } 'administrator ready')
    $mainHandle = $script:windowHandle

    # The alert arrives when the shell gets to it, so the run waits for a banner to stand in the notification corner
    # instead of firing at a fixed offset a run or two either side of it. The click lands on the body of the window
    # that owns the corner: a third across and halfway down keeps clear of the close slot at the top-right of a banner
    # and of the action row along its bottom, which is what the shell activates.
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    Trace-NotificationState
    $banner = Wait-OverdueBanner $corner 20 'startup'
    if (!$banner) {
        Capture-NotificationArea "C:\Users\micha\AppData\Local\Temp\mrhu-smoke-toast-1.png"
        Write-Output "TOASTCAPTURES saved notification-area screenshot for $first"
        # A banner the run missed is raised again by releasing the fixture from the alerted ledger and waiting a full
        # monitor cycle. The corner recorded before the sign-in still answers for the baseline, so an alert that comes
        # and goes and is raised again counts as growth either way.
        Write-Output 'BANNER no startup alert in the corner, re-arming the fixture for the next monitor cycle'
        Re-ArmFixtureAlerts
        $banner = Wait-OverdueBanner $corner 90 'rearmed'
    }
    Flush-BannerNotes
    $openedFirst = $false
    for ($attempt = 1; $attempt -le 2 -and !$openedFirst; $attempt++) {
        if (!$banner) { break }
        $box = $banner.Box
        $x = [int]($box.Left + ($box.Right - $box.Left) / 3)
        $y = [int]($box.Top + ($box.Bottom - $box.Top) / 2)
        Write-Output ('BANNER click class=' + $banner.Class + ' box=' + $box.Left + ',' + $box.Top + ' ' +
            ($box.Right - $box.Left) + 'x' + ($box.Bottom - $box.Top) + ' at=' + $x + ',' + $y + " attempt=$attempt")
        Capture-NotificationArea 'C:\Users\micha\AppData\Local\Temp\mrhu-click-before.png'
        [void][TrayNative]::SetCursorPos($x, $y)
        Start-Sleep -Milliseconds 250
        [TrayNative]::mouse_event(0x2, 0, 0, 0, [UIntPtr]::Zero)
        [TrayNative]::mouse_event(0x4, 0, 0, 0, [UIntPtr]::Zero)
        Capture-NotificationArea 'C:\Users\micha\AppData\Local\Temp\mrhu-click-after.png'
        [void][TrayNative]::SetCursorPos([int]($screen.Width / 2), [int]($screen.Height / 2))
        $openedFirst = Try-Wait {
            $details = Find-Id 'LabDetailsText'
            [TrayNative]::IsWindowVisible($mainHandle) -and $details -and
                (($details.Current.Name -replace '\s+', ' ') -like "*$fixture" + 'a*')
        } 20
        if (!$openedFirst -and $attempt -lt 2) {
            # The ledger remembers a request once it has alerted, so a second banner only arrives when the fixture is
            # released from it again and the monitor runs its next cycle. The corner is recorded before that so the
            # wait can tell a fresh banner from whatever the operator already has standing there.
            $corner = Banner-Owners
            Re-ArmFixtureAlerts
            $banner = Wait-OverdueBanner $corner 90 'retry'
            Flush-BannerNotes
        }
    }
    if (!$openedFirst) {
        Flush-BannerNotes
        if (!$banner) { Write-Output 'BANNER no overdue alert stood in the notification corner' }
        Trace-CornerOwners
        $details = Find-Id 'LabDetailsText'
        Write-Output "CLICKDIAG details=$(if ($details) { $details.Current.Name -replace '\s+', ' ' } else { 'none' })"
    }
    Check $openedFirst "clicking the overdue toast opens the matching laboratory request ($first)"

    $icon = Wait-TrayIcon 90
    Check ($null -ne $icon) 'signed-in window adds a notification-area icon'
    if (!$icon) { Tray-Dump }
    $tip = if ($icon) { $icon.Current.Name } else { 'none' }
    Check ($tip -like (Overdue-Tip ($baseline + 1)) -and (Tip-RequestCount $tip) -eq ($baseline + 1)) "tray hover reports the overdue request ($tip)"
    Check ($tip -notlike '*monitoring in the background*') 'the hover tip drops the background-monitoring phrase'
    # Hover the icon so the shell renders the tip into a capture, which is the only way to see it. The pointer
    # has to arrive from elsewhere, and the once-a-second tip refresh can restart the shell's hover timer, so
    # keep several frames: one holds the rendered tip even when another catches the gap between refreshes.
    [void](Open-Overflow)
    $hover = Wait-TrayIcon 20
    if ($hover) {
        $hoverRect = $hover.Current.BoundingRectangle
        $x = [int]($hoverRect.X + $hoverRect.Width / 2); $y = [int]($hoverRect.Y + $hoverRect.Height / 2)
        [void][TrayNative]::SetCursorPos(30, 30)
        Start-Sleep -Milliseconds 500
        [void][TrayNative]::SetCursorPos($x, $y)
        # SetCursorPos alone does not make Explorer's flyout treat the pointer as hovering; nudge it with real
        # move events so the shell starts its hover timer and shows the tip.
        foreach ($nudge in 0, 2, 0) {
            [void][TrayNative]::SetCursorPos($x + $nudge, $y)
            [TrayNative]::mouse_event(0x1, 0, 0, 0, [UIntPtr]::Zero)
            Start-Sleep -Milliseconds 120
        }
        $point = New-Object TrayNative+POINT
        [void][TrayNative]::GetCursorPos([ref]$point)
        Write-Output "HOVERDIAG icon=$x,$y cursor=$($point.X),$($point.Y) rect=$($hoverRect.X),$($hoverRect.Y) $($hoverRect.Width)x$($hoverRect.Height)"
        for ($frame = 1; $frame -le 6; $frame++) {
            Start-Sleep -Milliseconds 700
            Capture-NotificationArea "C:\Users\micha\AppData\Local\Temp\mrhu-hover-$frame.png"
        }
        Write-Output "HOVERCAPTURE saved 6 frames with tip: $($hover.Current.Name -replace '\s+', ' ')"
    }

    [void][TrayNative]::SendMessage($mainHandle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
    [void]$process.WaitForInputIdle(5000)
    $hidden = Try-Wait { ![TrayNative]::IsWindowVisible($mainHandle) } 15
    Check ($hidden -and !$process.HasExited) 'closing the window keeps monitoring alive in the tray'
    $fellBack = $false
    foreach ($candidate in (App-Windows)) { if (Find-Id 'LoginButton' $candidate) { $fellBack = $true } }
    Check (!$fellBack) 'closing the window hides it instead of signing the operator out'
    $kept = Wait-TrayIcon 30
    Check ($null -ne $kept) 'the hidden app still owns its tray icon'
    if (!$kept) { Tray-Dump }

    $second = Add-OverdueEntry 'b'
    $tracked = Try-Wait {
        $ledger = Invoke-SqliteScalar "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey='LaboratoryOverdueAlertedEntries';"
        if ($ledger -and ($ledger.Split(',') -contains "$first") -and ($ledger.Split(',') -contains "$second")) { return $ledger }
    } 150
    Check ($null -ne $tracked) 'background monitoring keeps alerting while the window is closed'

    $counted = Try-Wait {
        $current = Wait-TrayIcon 20
        if ($current -and $current.Current.Name -like (Overdue-Tip ($baseline + 2)) -and
            (Tip-RequestCount $current.Current.Name) -eq ($baseline + 2)) { return $current }
    } 120
    Check ($null -ne $counted) 'the tray hover follows the live overdue count'
    if (!$counted) { Tray-Dump }

    [void](Open-Overflow)
    $icon = Wait-TrayIcon 20
    if (!(Try-Invoke $icon)) { [void](Open-Overflow); [void](Try-Invoke (Wait-TrayIcon 10)) }
    $restored = Try-Wait { [TrayNative]::IsWindowVisible($mainHandle) } 20
    Check ($restored -and $null -ne (Find-Id 'AdminStatusText')) 'tray click opens the laboratory window again'

    # Minimizing leaves the window alive, so the monitor must keep running under it.
    [void][TrayNative]::ShowWindow($mainHandle, 6)
    $minimized = Try-Wait { [TrayNative]::IsIconic($mainHandle) } 15
    Check ($minimized -and !$process.HasExited -and $null -ne (Wait-TrayIcon 20)) 'minimizing keeps the tray monitor running'
    [void][TrayNative]::ShowWindow($mainHandle, 9)
    [void](Try-Wait { [TrayNative]::IsWindowVisible($mainHandle) } 15)

    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'
    $loginHandle = $script:windowHandle
    Check ($loginHandle -ne [IntPtr]::Zero -and $loginHandle -ne $mainHandle) 'signing out returns the operator to the login page'

    [void][TrayNative]::SendMessage($loginHandle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
    $loginHidden = Try-Wait {
        !$process.HasExited -and [TrayNative]::IsWindow($loginHandle) -and ![TrayNative]::IsWindowVisible($loginHandle)
    } 15
    Check $loginHidden 'closing the login page hides it instead of ending the process'
    Check ($null -ne (Wait-TrayIcon 30)) 'the tray icon survives signing out and closing the login page'

    $third = Add-OverdueEntry 'c'
    $stillWatching = Try-Wait {
        $ledger = Invoke-SqliteScalar "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey='LaboratoryOverdueAlertedEntries';"
        if ($ledger -and ($ledger.Split(',') -contains "$third")) { return $ledger }
    } 150
    Check ($null -ne $stillWatching) 'monitoring keeps alerting after sign-out with every window closed'
    $thirdCounted = Try-Wait {
        $current = Wait-TrayIcon 20
        if ($current -and $current.Current.Name -like (Overdue-Tip ($baseline + 3)) -and
            (Tip-RequestCount $current.Current.Name) -eq ($baseline + 3)) { return $current }
    } 120
    Check ($null -ne $thirdCounted) 'the tray hover keeps counting the overdue requests while signed out'

    # A banner parked over the notification area swallows the right click and outlasts the accessibility
    # display duration, so clear whatever covers the icon before clicking it and retry.
    $exit = $null
    for ($attempt = 1; $attempt -le 4 -and !$exit; $attempt++) {
        [void][TrayNative]::SetCursorPos([int]($screen.Width / 2), [int]($screen.Height / 2))
        # Restoring the window takes the foreground and dismisses the flyout, so reopen it before the right click.
        [void](Open-Overflow)
        $icon = Wait-TrayIcon 20
        if ($icon) {
            Clear-TrayBanner $icon
            # The banner holds the island down, so its dismissal can leave the flyout closed.
            $icon = Wait-TrayIcon 10
        }
        if ($icon) {
            $rect = $icon.Current.BoundingRectangle
            Write-Output "ICONRECT attempt $attempt $([int]$rect.X),$([int]$rect.Y) $([int]$rect.Width)x$([int]$rect.Height) name=$($icon.Current.Name -replace '\s+', ' ')"
            [void][TrayNative]::SetCursorPos([int]($rect.X + $rect.Width / 2), [int]($rect.Y + $rect.Height / 2))
            Start-Sleep -Milliseconds 300
            [TrayNative]::mouse_event(0x8, 0, 0, 0, [UIntPtr]::Zero)
            [TrayNative]::mouse_event(0x10, 0, 0, 0, [UIntPtr]::Zero)
        } else { Write-Output 'MENUDIAG no tray icon found for the right click' }
        $exit = Try-Wait {
            foreach ($menu in [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
                    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Menu))) {
                $item = $menu.FindFirst([Windows.Automation.TreeScope]::Descendants,
                    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Exit MRHUMedLIS'))
                if ($item) { return $item }
            }
        } 6
    }
    Capture-NotificationArea 'C:\Users\micha\AppData\Local\Temp\mrhu-menu-after.png'
    Check ($null -ne $exit) 'the tray context menu offers Exit'
    if ($exit) { [void](Try-Invoke $exit) }
    [void]$process.WaitForExit(20000)
    $process.Refresh()
    Check $process.HasExited 'Exit from the tray stops the background monitor and the process'
    # The manual sign out above already wrote the one logout for this account, and the window that carried it is
    # retired, so an exit from the login page has no session left to record.
    Check ((Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE ActorUserId=@id AND Action='Logout';" @{id=$users.super.Id}) -eq 1) `
        'exiting at the login page records no second logout for the signed out account'
    $script:process = $null
}
finally {
    if ($process -and !$process.HasExited) { Stop-Process -Id $process.Id; [void]$process.WaitForExit() }
    # The WinUI host can hand the window to a second process, so also stop any child of this exact build
    # that started after this script began. Nothing else is touched.
    foreach ($orphan in (Get-Process -Name 'MRHUMedLIS.App' -ErrorAction SilentlyContinue)) {
        if ($orphan.StartTime -lt $startedAt) { continue }
        if ((Get-CimInstance Win32_Process -Filter "ProcessId=$($orphan.Id)").ExecutablePath -ne (Resolve-Path -LiteralPath $AppPath).Path) { continue }
        Stop-Process -Id $orphan.Id -ErrorAction SilentlyContinue
    }
    if ($entries.Count) {
        foreach ($entry in $entries) {
            [void](Invoke-SqliteScalar 'DELETE FROM ActivityLog WHERE EntryId=@id; DELETE FROM laboratoryrequest WHERE EntryId=@id;' @{id=$entry})
        }
    }
    if ($null -eq $ledgerBefore) {
        [void](Invoke-SqliteScalar "DELETE FROM ApplicationSettings WHERE SettingKey='LaboratoryOverdueAlertedEntries';")
    } else {
        [void](Invoke-SqliteScalar "INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES ('LaboratoryOverdueAlertedEntries', @value)
            ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;" @{value=$ledgerBefore})
    }
    foreach ($user in $users.Values) {
        if ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM Users WHERE Id=@id AND Username=@name;' @{id=$user.Id; name=$user.Name}) -ne 1) {
            throw 'Fixture identity changed; refusing cleanup.'
        }
        [void](Invoke-SqliteScalar @'
BEGIN IMMEDIATE;
DELETE FROM PasswordResetRequests WHERE UserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM ActivityLog WHERE (ActorUserId=@id OR TargetUserId=@id) AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM laboratoryrequest WHERE CreatedByUserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM LaboratoryRequestSerial WHERE CreatedByUserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM Users WHERE Id=@id AND Username=@name;
COMMIT;
'@ @{id=$user.Id; name=$user.Name})
    }
    if ($ownsDirectory -and (Test-Path -LiteralPath $dataDirectory)) {
        # The accounts, requests, audit rows and the alerted-entry ledger leave with the database file and its key.
        Remove-Item -LiteralPath $dataDirectory -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $dataDirectory) { Write-Output "CLEANUP_INCOMPLETE $dataDirectory" }
        else { Write-Output 'CLEANUP isolated database and its protected key removed' }
    }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
}
if ($failures.Count) { throw "$($failures.Count) overdue tray assertion(s) failed: $($failures -join '; ')" }
Write-Output 'PASS overdue tray desktop smoke; fixture account, requests and ledger left with the run database.'
