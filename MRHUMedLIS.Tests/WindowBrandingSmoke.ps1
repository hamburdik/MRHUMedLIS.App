param(
    [ValidateSet('All', 'LoginRegistration', 'LoginClose')][string]$Case = 'All',
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe')
)
# Tests real HWND titles, WM_GETICON and executable resources. Only this run's process and exact-ID fixtures are changed.
$ErrorActionPreference = 'Stop'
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
try {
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
        [void][BrandingNative]::SendMessage([IntPtr]$window.Current.NativeWindowHandle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
        Check ($process.WaitForExit(5000)) 'closing the login window exits the process instead of hiding it'
        if ($failures.Count) { throw "$($failures.Count) native branding assertion(s) failed." }
        return
    }
    Invoke-Id 'CreateAccountLink'
    Use-Window 'RegisterButton'; Check-Window 'Create Account'
    if ($Case -eq 'LoginRegistration') {
        [void](Wait-For { (Find-Id 'RoleInput').Current.IsEnabled } 'registration roles available')
        Invoke-Id 'CancelButton'; Use-Window 'LoginButton'
        [void][BrandingNative]::SendMessage([IntPtr]$window.Current.NativeWindowHandle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
        Check ($process.WaitForExit(5000)) 'closing login after registration navigation leaves no hidden windows'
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
        $userId = Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Branding','Fixture',@email,@hash,RoleId,'Active' FROM Roles
WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' RETURNING Id;
'@ @{name=$fixture;email=$fixture+'@example.invalid';hash=[BCrypt.Net.BCrypt]::HashPassword($password,12)}
        if (!$userId) { throw 'Medical laboratory role is not installed.' }
        Login-Fixture
        Use-Window 'SignOutButton'; Check-Window 'Laboratory Entry'
        Invoke-Id 'SignOutButton'
        Use-Window 'LoginButton'
        $updated = Invoke-SqliteScalar @'
UPDATE Users SET RoleId=(SELECT RoleId FROM Roles WHERE RoleName='Superuser')
WHERE Id=@id AND Username=@name RETURNING Id;
'@ @{id=$userId;name=$fixture}
        if ($updated -ne $userId) { throw 'Fixture role could not be updated.' }
        Login-Fixture
        Use-Window 'AdminSignOutButton'; Ready; Check-Window 'Dashboard'
        $submission = [Guid]::NewGuid().ToString()
        $entryId = Invoke-SqliteScalar @'
BEGIN IMMEDIATE;
INSERT INTO laboratoryrequest
(PatientId,PatientName,PatientAddress,DateOfBirth,Sex,CivilStatus,PhysicianId,DateTimeReceived,DateTimeReleased,Specimen,CreatedByUserId,FirstName,MiddleName,LastName,Suffix,LaboratoryCode,SerialNumber,SubmissionId,PayloadHash)
SELECT 'PENDING-' || @submission,'Branding Fixture','Test address','1990-01-02','Female','Single','TEST','2026-01-06 09:00:00','2026-01-06 13:45:00','Serum',@id,'Branding','','Fixture','','LABCLCH',COALESCE(MAX(SerialNumber),0)+1,@submission,@payload
FROM laboratoryrequest WHERE LaboratoryCode='LABCLCH';
UPDATE laboratoryrequest SET PatientId='MRHU-' || LaboratoryCode || '-' || EntryId || '-' || printf('%05d',SerialNumber) WHERE SubmissionId=@submission;
COMMIT;
SELECT EntryId FROM laboratoryrequest WHERE SubmissionId=@submission;
'@ @{id=$userId;submission=$submission;payload=('A'*64)}
        $patient = Invoke-SqliteScalar 'SELECT PatientId FROM laboratoryrequest WHERE EntryId=@entry AND CreatedByUserId=@id;' @{entry=$entryId;id=$userId}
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
    if ($userId) {
        if ((Invoke-SqliteScalar 'SELECT COUNT(*) FROM Users WHERE Id=@id AND Username=@name;' @{id=$userId;name=$fixture}) -ne 1) {
            throw 'Fixture identity changed; refusing cleanup.'
        }
        if ($entryId -and (Invoke-SqliteScalar 'SELECT COUNT(*) FROM laboratoryrequest WHERE EntryId=@entry AND CreatedByUserId=@id AND SubmissionId=@submission;' @{entry=$entryId;id=$userId;submission=$submission}) -ne 1) {
            throw 'Fixture entry identity changed; refusing cleanup.'
        }
        [void](Invoke-SqliteScalar @'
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
}
if ($failures.Count) { throw "$($failures.Count) native branding assertion(s) failed." }
Write-Output "PASS native branding smoke ($Case)"
