param(
    [ValidateSet('All', 'LoginRegistration', 'LoginClose')][string]$Case = 'All',
    [string]$AppPath
)
# Tests real HWND titles, WM_GETICON and executable resources. Only this run's process and exact-ID fixtures are changed.
# The titles are the ones the application was built with, so the run opens a disposable database of its own instead of
# the workstation's: a clinic that renamed its own name on the vendor card would otherwise fail every title assertion,
# and no row of the workstation database is read or written by this script. The cases that close the login page expect
# what the workstation does with it today: the page hides while the process keeps its monitor alive, and a relaunch
# finds that same page again instead of opening a second session.
$ErrorActionPreference = 'Stop'
if (!$AppPath) { $AppPath = Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe' }
$AppPath = [IO.Path]::GetFullPath($AppPath)
if (!(Test-Path -LiteralPath $AppPath -PathType Leaf)) { throw "Build the app before running this smoke. Missing: $AppPath" }
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
public static class BrandingNative {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder text, int count);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr instance, string path, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr icon);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern uint ExtractIconEx(string path, int index, out IntPtr large, out IntPtr small, uint count);
    private static string Pixels(IntPtr icon, int width, int height) {
        using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb)) {
            using (var graphics = Graphics.FromImage(bitmap)) {
                graphics.Clear(Color.White);
                var dc = graphics.GetHdc();
                try { if (!DrawIconEx(dc, 0, 0, icon, width, height, 0, IntPtr.Zero, 3)) throw new InvalidOperationException("Cannot render native icon."); }
                finally { graphics.ReleaseHdc(dc); }
            }
            using (var stream = new MemoryStream()) {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
                    for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) writer.Write(bitmap.GetPixel(x, y).ToArgb());
                }
                using (var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(stream.ToArray()));
            }
        }
    }
    public static bool MatchesFile(IntPtr icon, string path) {
        using (var borrowed = Icon.FromHandle(icon)) {
            int width = borrowed.Width, height = borrowed.Height;
            var expected = LoadImage(IntPtr.Zero, path, 1, width, height, 0x10);
            if (expected == IntPtr.Zero) throw new InvalidOperationException("Cannot load expected official ICO.");
            try { return Pixels(icon, width, height) == Pixels(expected, width, height); }
            finally { DestroyIcon(expected); }
        }
    }
}
'@
$process = $null
$userId = $null
$entryId = $null
$fixture = 'branding_' + [Guid]::NewGuid().ToString('N').Substring(0, 16)
$failures = [Collections.Generic.List[string]]::new()
$iconPath = [IO.Path]::GetFullPath((Join-Path (Split-Path $AppPath) 'Assets/MALUNGON.ico'))
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$runId = [Guid]::NewGuid().ToString('N')
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
$dataDirectory = Join-Path $tempRoot ('MRHUBranding_' + $runId)
$ownsDirectory = $false
$runStarted = $null
$registerHandle = [IntPtr]::Zero
function Invoke-OwnedSql([string]$Sql, $parameters = @{}) {
    # Every row this run reads or writes belongs to its own database; the workstation's must stay untouched.
    if (!$ownsDirectory -or $env:MRHUMEDLIS_DATA_DIRECTORY -cne $dataDirectory) {
        throw 'Refusing SQL outside this run''s disposable database.'
    }
    Invoke-SqliteScalar $Sql $parameters
}
function Wait-For([scriptblock]$condition, [string]$description, [int]$seconds = 20) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt $seconds)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Check([bool]$condition, [string]$description) {
    if ($condition) { Write-Output "PASS $description" }
    else { $failures.Add($description); Write-Output "FAIL $description" }
}
function Find-Id($id, $parent = $script:window) {
    $parent.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Use-Window($id) {
    $script:window = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))
        foreach ($candidate in $windows) {
            # UIA can expose the window before its native HWND is visible; title/icon reads would see a dead handle.
            if ((Find-Id $id $candidate) -and [BrandingNative]::IsWindowVisible([IntPtr]$candidate.Current.NativeWindowHandle)) { return $candidate }
        }
    } "window containing $id"
}
function Invoke-Id($id) {
    $control = Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id"
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text($id, $value) {
    (Find-Id $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Login-Fixture {
    Set-Text 'UsernameInput' $fixture
    (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Set-Text 'PasswordRevealInput' $password
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $captcha = ($texts | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Set-Text 'CaptchaInput' $captcha
    Invoke-Id 'LoginButton'
}
function Ready {
    [void](Wait-For { (Find-Id 'AdminStatusText').Current.Name -eq 'Ready' } 'dashboard ready')
}
function Check-Window($module) {
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    $title = [Text.StringBuilder]::new(256)
    [void][BrandingNative]::GetWindowText($handle, $title, $title.Capacity)
    # This run's database holds no rename, so every bar prints the name the application was built with.
    $expected = 'Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' ' + $module
    Check ($title.ToString() -ceq $expected) "$module native title: '$title'"
    $style = [BrandingNative]::GetWindowLong($handle, -16)
    Check (($style -band 0xC80000) -eq 0xC80000) "$module retains native caption and system menu"
    # ICON_SMALL, ICON_BIG and ICON_SMALL2 must carry the supplied municipal icon, not a generic executable fallback.
    foreach ($kind in 0, 1, 2) {
        $icon = [BrandingNative]::SendMessage($handle, 0x7F, [IntPtr]$kind, [IntPtr]::Zero)
        Check ($icon -ne [IntPtr]::Zero) "$module WM_GETICON($kind) is nonzero"
        if ($icon -ne [IntPtr]::Zero) {
            Check ((Test-Path $iconPath) -and [BrandingNative]::MatchesFile($icon, $iconPath)) "$module WM_GETICON($kind) pixels match official ICO"
        }
    }
}
function Try-Wait([scriptblock]$condition, [int]$seconds = 15) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (& $condition) { return $true }
        if ($timer.Elapsed.TotalSeconds -lt $seconds) { Start-Sleep -Milliseconds 200 }
    } while ($timer.Elapsed.TotalSeconds -lt $seconds)
    $false
}
# Closing the login page hides it, because the overdue monitor of a workstation keeps running with no window open, so
# the way back is the relaunch an operator reaches for: it finds the window that is already there instead of signing
# in a second time. The bar of the woken page is checked again, because a page that stayed in memory has to print the
# name of this workstation as freshly as one that was opened anew.
function Close-Login-And-Wake([IntPtr]$handle) {
    [void][BrandingNative]::SendMessage($handle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
    $hid = Try-Wait { !$process.HasExited -and [BrandingNative]::IsWindow($handle) -and ![BrandingNative]::IsWindowVisible($handle) } 20
    Check $hid 'closing the login window hides it with the process alive'
    if (!$hid) { return }
    $second = Start-Process -FilePath $AppPath -PassThru
    try {
        [void](Try-Wait { $second.HasExited } 30)
        Use-Window 'LoginButton'; Check-Window 'Login'
    } finally {
        # Only the instance this function started, and only while it is still holding the lease it never won.
        if (!$second.HasExited) { Stop-Process -Id $second.Id; $second.WaitForExit() }
        Write-Output "CLEANUP wake instance $($second.Id) exited"
    }
}
try {
    $appName = [IO.Path]::GetFileNameWithoutExtension($AppPath)
    if (Get-Process -Name $appName -ErrorAction SilentlyContinue) {
        throw "Another $appName instance is running and already holds the single-instance lease. Close it before running this smoke."
    }
    if (Test-Path -LiteralPath $dataDirectory) { throw 'Unique temporary directory already exists.' }
    [void][IO.Directory]::CreateDirectory($dataDirectory)
    $ownsDirectory = $true
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMEDLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $databasePath = [IO.Path]::GetFullPath((Invoke-OwnedSql "SELECT file FROM pragma_database_list WHERE name='main';"))
    if ([IO.Path]::GetDirectoryName($databasePath) -ine $dataDirectory) { throw 'Harness did not use the isolated database.' }
    Set-SmokePdfDirectory (Join-Path $dataDirectory 'reports')
    $large = $small = [IntPtr]::Zero
    try {
        $count = [BrandingNative]::ExtractIconEx($AppPath, 0, [ref]$large, [ref]$small, 1)
        Check ($count -gt 0) 'executable embeds an icon resource'
        foreach ($icon in $large, $small) {
            Check ($icon -ne [IntPtr]::Zero -and (Test-Path $iconPath) -and [BrandingNative]::MatchesFile($icon, $iconPath)) 'executable icon pixels match official ICO'
        }
    } finally {
        if ($large -ne [IntPtr]::Zero) { [void][BrandingNative]::DestroyIcon($large) }
        if ($small -ne [IntPtr]::Zero) { [void][BrandingNative]::DestroyIcon($small) }
    }
    # The launched application inherits MRHUMEDLIS_DATA_DIRECTORY, so it opens this run's database rather than the one
    # the workstation keeps for its own records.
    $runStarted = (Get-Date).ToUniversalTime()
    $process = Start-Process -FilePath $AppPath -PassThru
    Use-Window 'LoginButton'; Check-Window 'Login'
    $logos = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Image))
    Check ($logos.Count -eq 2) 'login displays both logos'
    if ($logos.Count -eq 2) {
        $left = $logos[0].Current.BoundingRectangle
        $right = $logos[1].Current.BoundingRectangle
        Check ($left.Height -gt 0 -and [Math]::Abs($left.Height - $right.Height) -le 1 -and [Math]::Abs($left.Y - $right.Y) -le 1) 'rendered login logos have equal heights and vertical alignment'
    }
    if ($Case -eq 'LoginClose') {
        Close-Login-And-Wake ([IntPtr]$window.Current.NativeWindowHandle)
        if ($failures.Count) { throw "$($failures.Count) native branding assertion(s) failed." }
        return
    }
    Invoke-Id 'CreateAccountLink'
    Use-Window 'RegisterButton'; $registerHandle = [IntPtr]$window.Current.NativeWindowHandle; Check-Window 'Create Account'
    if ($Case -eq 'LoginRegistration') {
        [void](Wait-For { (Find-Id 'RoleInput').Current.IsEnabled } 'registration roles available')
        Invoke-Id 'CancelButton'; Use-Window 'LoginButton'
        Check (Try-Wait { ![BrandingNative]::IsWindow($registerHandle) } 20) 'the cancelled registration window is destroyed, not parked'
        Close-Login-And-Wake ([IntPtr]$window.Current.NativeWindowHandle)
    }
    if ($Case -eq 'All') {
        $roles = (Find-Id 'RoleInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $roles.Expand()
        [void](Wait-For {
            # The open dropdown publishes each role twice, once in the combo's own item host and once in the popup,
            # so the distinct names are what the registration page actually offers.
            $names = @($window.FindAll([Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)) |
                ForEach-Object { $_.Current.Name }) | Select-Object -Unique
            $names.Count -eq 2 -and ($names -contains 'Medical Laboratory Scientist(MLS)/Medical Technologist(MT)') -and ($names -contains 'Laboratory Administrator')
        } 'registration roles loaded' 60)
        $roles.Collapse()
        Invoke-Id 'CancelButton'; Use-Window 'LoginButton'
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
        $password = 'Brand!26-' + [Guid]::NewGuid().ToString('N')
        $userId = Invoke-OwnedSql @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Branding','Fixture',@email,@hash,RoleId,'Active' FROM Roles
WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' RETURNING Id;
'@ @{name=$fixture;email=$fixture+'@example.invalid';hash=[BCrypt.Net.BCrypt]::HashPassword($password,12)}
        if (!$userId) { throw 'Medical laboratory role is not installed.' }
        Login-Fixture
        Use-Window 'SignOutButton'; Check-Window 'Laboratory Entry'
        Invoke-Id 'SignOutButton'
        Use-Window 'LoginButton'
        $updated = Invoke-OwnedSql @'
UPDATE Users SET RoleId=(SELECT RoleId FROM Roles WHERE RoleName='Superuser')
WHERE Id=@id AND Username=@name RETURNING Id;
'@ @{id=$userId;name=$fixture}
        if ($updated -ne $userId) { throw 'Fixture role could not be updated.' }
        Login-Fixture
        Use-Window 'AdminSignOutButton'; Ready; Check-Window 'Dashboard'
        $submission = [Guid]::NewGuid().ToString()
        # The next serial comes from a subquery rather than from the aggregate rows of a laboratory, because a fresh
        # database holds no entry of that laboratory yet and the insert has to happen either way.
        $entryId = Invoke-OwnedSql @'
BEGIN IMMEDIATE;
INSERT INTO laboratoryrequest
(PatientId,PatientName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,FirstName,MiddleName,LastName,Suffix,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
SELECT 'PENDING-' || @submission,'Branding Fixture','Test address','1990-01-02','Female','Single','TEST','2026-01-06 09:00:00','2026-01-06 13:45:00','Serum',@id,'Branding','','Fixture','','LABCLCH',(SELECT COALESCE(MAX(SerialNumber),0)+1 FROM laboratoryrequest WHERE LaboratoryCode='LABCLCH'),@submission,@payload;
UPDATE laboratoryrequest SET PatientId='MRHU-' || LaboratoryCode || '-' || EntryId || '-' || printf('%05d',SerialNumber) WHERE SubmissionId=@submission;
COMMIT;
SELECT EntryId FROM laboratoryrequest WHERE SubmissionId=@submission;
'@ @{id=$userId;submission=$submission;payload=('A'*64)}
        if (!$entryId) { throw 'The fixture laboratory entry was not seeded.' }
        $patient = Invoke-OwnedSql 'SELECT PatientId FROM laboratoryrequest WHERE EntryId=@entry AND CreatedByUserId=@id;' @{entry=$entryId;id=$userId}
        (Find-Id 'LaboratoryEntriesTab').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle(); Ready
        Set-Text 'LabSearchInput' $patient
        Invoke-Id 'RefreshEntriesButton'; Ready
        $row = Wait-For {
            (Find-Id 'LaboratoryEntriesList').FindFirst([Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $patient))
        } 'fixture laboratory entry'
        $pattern = $null
        while ($row -and !$row.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
            $row = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($row)
        }
        if (!$pattern) { throw 'Fixture entry has no selection pattern.' }
        $pattern.Select()
        Invoke-Id 'ReprintPdfButton'
        Use-Window 'PrintReportButton'; Check-Window 'PDF Preview'
        $noVerifier = Wait-For {
            $window.FindFirst([Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'No'))
        } 'verifier choice' 60
        $noVerifier.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        [void](Wait-For { (Find-Id 'PrintReportButton').Current.IsEnabled } 'PDF preview ready' 60)
        Check ((Find-Id 'SavePdfButton').Current.IsEnabled) 'report preview is ready to save or print'
    }
} finally {
    if ($process) {
        $process.Refresh()
        # Never close another instance, including pre-existing app windows.
        if (!$process.HasExited) { Stop-Process -Id $process.Id; $process.WaitForExit() }
        Write-Output "CLEANUP own process $($process.Id) exited"
    }
    # The WinUI host can hand the window to a second process, so also stop any instance of this exact build that
    # started after this run began. Nothing older than the run, and nothing before the app was launched, is touched.
    if ($runStarted) {
        foreach ($orphan in (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($AppPath)) -ErrorAction SilentlyContinue)) {
            if ($orphan.StartTime -lt $runStarted) { continue }
            if ((Get-CimInstance Win32_Process -Filter "ProcessId=$($orphan.Id)").ExecutablePath -ne $AppPath) { continue }
            Stop-Process -Id $orphan.Id -ErrorAction SilentlyContinue
        }
    }
    try {
        if ($userId) {
            if ((Invoke-OwnedSql 'SELECT COUNT(*) FROM Users WHERE Id=@id AND Username=@name;' @{id=$userId;name=$fixture}) -ne 1) {
                throw 'Fixture identity changed; refusing cleanup.'
            }
            if ($entryId -and (Invoke-OwnedSql 'SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@entry AND CreatedByUserId=@id AND SubmissionId=@submission;' @{entry=$entryId;id=$userId;submission=$submission}) -ne 1) {
                throw 'Fixture entry identity changed; refusing cleanup.'
            }
            [void](Invoke-OwnedSql @'
BEGIN IMMEDIATE;
DELETE FROM PasswordResetRequests WHERE UserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM ActivityLog WHERE (ActorUserId=@id OR TargetUserId=@id) AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM laboratoryrequest WHERE EntryId=@entry AND CreatedByUserId=@id AND SubmissionId=@submission AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM LaboratoryRequestSerial WHERE CreatedByUserId=@id AND EXISTS(SELECT 1 FROM Users WHERE Id=@id AND Username=@name);
DELETE FROM Users WHERE Id=@id AND Username=@name;
COMMIT;
'@ @{id=$userId;name=$fixture;entry=$(if ($entryId) { $entryId } else { -1 });submission=$submission})
            Write-Output 'CLEANUP exact-ID branding fixtures removed'
        }
    } finally {
        # The fixture account, its entry and its audit rows leave with the database file and the key beside it.
        if ($ownsDirectory -and (Test-Path -LiteralPath $dataDirectory)) {
            Remove-Item -LiteralPath $dataDirectory -Recurse -Force -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $dataDirectory) { Write-Output "CLEANUP_INCOMPLETE $dataDirectory" }
            else { Write-Output 'CLEANUP isolated database and its protected key removed' }
        }
        $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
    }
}
if ($failures.Count) { throw "$($failures.Count) native branding assertion(s) failed." }
Write-Output "PASS native branding smoke ($Case)"
