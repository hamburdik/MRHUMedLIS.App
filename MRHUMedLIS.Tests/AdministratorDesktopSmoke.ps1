param(
    [string]$AppPath = (Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe'),
    [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
if ($OutputDirectory -and !(Test-Path -LiteralPath $OutputDirectory -PathType Container)) { throw 'Output directory must exist.' }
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
Add-Type -TypeDefinition @'
public static class RecoveryDesktop {
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr window);
}
'@
$originalDirectory = $env:MRHUMEDLIS_DATA_DIRECTORY
$dataDirectory = Join-Path ([IO.Path]::GetTempPath()) ('MRHURecovery_' + [Guid]::NewGuid().ToString('N'))
$process = $null
$secret = $null
$window = $null
function Wait-For([scriptblock]$condition, [string]$description) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt 30)
    if (!$result) { throw "Timeout: $description" }
    $result
}
function Find-Id($id) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Find-Name($name) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function Use-Window($id) {
    $script:window = Wait-For {
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id))
        foreach ($candidate in $windows) {
            $script:window = $candidate
            if (Find-Id $id) { return $candidate }
        }
    } "window containing $id"
}
function Ready {
    [void](Wait-For { $c = Find-Id 'AdminStatusText'; $c -and $c.Current.Name -eq 'Ready' } 'administrator ready')
}
function Tab($id) {
    (Find-Id $id).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Ready
}
function Login($name, $password) {
    Use-Window 'LoginButton'
    [void](Wait-For { (Find-Id 'LoginButton').Current.IsEnabled } 'login ready')
    Set-Text 'UsernameInput' $name
    $toggle = (Find-Id 'ShowPasswordCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
    Set-Text 'PasswordRevealInput' $password
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $captcha = ($texts | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    Set-Text 'CaptchaInput' $captcha
    Invoke-Id 'LoginButton'
}
function Select-Request($username) {
    $list = Find-Id 'PasswordRequestsList'
    $item = Wait-For {
        $list.FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $username))
    } 'requested account row'
    $pattern = $null
    while ($item -and !$item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
        $item = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item)
    }
    if (!$pattern) { throw 'Password request row is not selectable.' }
    $pattern.Select()
}
function Invoke-Id($id) {
    (Wait-For { $c = Find-Id $id; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $id").GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Invoke-Name($name) {
    (Wait-For { $c = Find-Name $name; if ($c -and $c.Current.IsEnabled) { $c } } "enabled $name").GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text($id, $value) {
    (Find-Id $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Wait-Form {
    [void](Wait-For { $c = Find-Id 'RequestResetButton'; $c -and $c.Current.IsEnabled -and !$c.Current.IsOffscreen } 'recovery form ready')
}
function Confirm-Request {
    Invoke-Id 'RequestResetButton'
    [void](Wait-For { Find-Name 'Reset Password?' } 'Reset Password? confirmation')
    [void](Wait-For { Find-Name 'OK' } 'OK confirmation button')
    [void](Wait-For { Find-Name 'Cancel' } 'Cancel confirmation button')
}
function Wait-Submitted {
    [void](Wait-For { $c = Find-Id 'RecoveryStatusText'; $c -and $c.Current.Name -eq $genericMessage } 'generic submission response')
    Wait-Form
}
function Expect-RequestCount($count) {
    $actual = Invoke-SqliteScalar 'SELECT COUNT(*) FROM PasswordResetRequests WHERE UserId=@id;' @{id=$fixtureId}
    if ($actual -ne $count) { throw "Expected $count reset requests; got $actual." }
}
function Capture($name) {
    if (!$OutputDirectory) { return }
    [void][RecoveryDesktop]::SetForegroundWindow($process.MainWindowHandle)
    $button = Find-Name 'OK'
    if (!$button) { $button = Find-Id 'RequestResetButton' }
    # A disabled button, or one whose peer cannot take focus, refuses SetFocus. The picture is of that very state, so
    # the refusal is recorded and the capture goes on instead of ending a run whose assertions all passed.
    $focused = $false
    if ($button) { try { $button.SetFocus(); $focused = $true } catch [Exception] { Write-Output "INFO screenshot focus skipped: $($_.Exception.Message)" } }
    if (!$focused) { [void][RecoveryDesktop]::SetForegroundWindow($process.MainWindowHandle) }
    [void][RecoveryDesktop]::DwmFlush()
    $r = $window.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$r.Width, [int]$r.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try { $graphics.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bitmap.Size); $bitmap.Save((Join-Path $OutputDirectory $name)) }
    finally { $graphics.Dispose(); $bitmap.Dispose() }
}
$genericMessage = 'If these details match an active account, the request is available for administrator review. Contact the Laboratory Administrator.'
try {
    $env:MRHUMEDLIS_DATA_DIRECTORY = $dataDirectory
    $secret = ConvertTo-SecureString ([Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    & (Join-Path $PSScriptRoot '../MRHUMedLIS.App/Database/SetupDatabase.ps1') -Password $secret -DataDirectory $dataDirectory | Out-Null
    $fixture = 'recovery_' + [Guid]::NewGuid().ToString('N')
    $email = $fixture + '@example.invalid'
    $hash = [BCrypt.Net.BCrypt]::HashPassword(('Ui!26-' + [Guid]::NewGuid().ToString('N')), 12)
    $fixtureId = [int](Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Recovery','Tester',@email,@hash,RoleId,'Active' FROM Roles
WHERE RoleName='Medical Laboratory Scientist(MLS)/Medical Technologist(MT)' RETURNING Id;
'@ @{name=$fixture;email=$email;hash=$hash})
    $process = Start-Process $AppPath -PassThru
    $window = Wait-For {
        $process.Refresh()
        if ($process.MainWindowHandle -ne 0) { [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle) }
    } 'login window'
    [void](Wait-For { Find-Id 'UsernameInput' } 'login username')
    Invoke-Id 'ForgotPasswordLink'
    Wait-Form
    [void](Wait-For { Find-Name 'Registered Email Address (optional)' } 'optional email label')
    Invoke-Id 'RequestResetButton'
    [void](Wait-For { $c = Find-Id 'RecoveryStatusText'; $c -and $c.Current.Name -eq 'Enter your username.' } 'required username validation')
    if (Find-Name 'Reset Password?') { throw 'Blank username opened confirmation.' }
    Expect-RequestCount 0
    Write-Output 'PASS Username is required; registered email is labeled optional.'

    Set-Text 'RecoveryUsernameInput' $fixture
    Confirm-Request
    Capture 'reset-confirmation.png'
    Expect-RequestCount 0
    Invoke-Name 'Cancel'
    Wait-Form
    Expect-RequestCount 0
    if ((Find-Id 'RecoveryUsernameInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ne $fixture) { throw 'Cancel lost the entered username.' }
    Confirm-Request
    [void][RecoveryDesktop]::SetForegroundWindow($process.MainWindowHandle)
    (Find-Name 'Cancel').SetFocus()
    [Windows.Forms.SendKeys]::SendWait('{ESC}')
    Wait-Form
    Expect-RequestCount 0
    Write-Output 'PASS Cancel and Escape dismiss confirmation without submitting or losing the form.'

    Confirm-Request
    Expect-RequestCount 0
    Invoke-Name 'OK'
    Wait-Submitted
    Expect-RequestCount 1
    $pending = Invoke-SqliteScalar "SELECT COUNT(*) FROM PasswordResetRequests WHERE UserId=@id AND Status='Pending' AND CodeHash IS NULL;" @{id=$fixtureId}
    if ($pending -ne 1) { throw 'Username-only request did not await administrator approval.' }
    Capture 'reset-requested.png'
    Write-Output 'PASS Username-only request is submitted only after OK and remains pending approval.'

    Set-Text 'RecoveryEmailInput' $email
    Confirm-Request
    Invoke-Name 'OK'
    Wait-Submitted
    Expect-RequestCount 1
    $unchanged = Invoke-SqliteScalar "SELECT COUNT(*) FROM Users WHERE Id=@id AND PasswordHash=@hash AND AccountStatus='Active';" @{id=$fixtureId;hash=$hash}
    if ($unchanged -ne 1) { throw 'Request changed credentials or account status.' }
    $audits = Invoke-SqliteScalar "SELECT COUNT(*) FROM ActivityLog WHERE TargetUserId=@id AND Action='PasswordResetRequested';" @{id=$fixtureId}
    if ($audits -ne 1) { throw 'Duplicate request created duplicate audit entries.' }
    Write-Output 'PASS Matching email remains supported; duplicates do not change the password or duplicate requests.'

    [void](Invoke-SqliteScalar "UPDATE PasswordResetRequests SET Status='Rejected' WHERE UserId=@id;" @{id=$fixtureId})
    Set-Text 'RecoveryEmailInput' 'wrong@example.invalid'
    Confirm-Request
    Invoke-Name 'OK'
    Wait-Submitted
    Expect-RequestCount 1
    Set-Text 'RecoveryUsernameInput' ('missing_' + [Guid]::NewGuid().ToString('N'))
    Set-Text 'RecoveryEmailInput' ''
    Confirm-Request
    Invoke-Name 'OK'
    Wait-Submitted
    Expect-RequestCount 1
    Write-Output 'PASS Incorrect email and unknown username return the same generic response without creating requests.'

    [void](Wait-For { Find-Id 'RecoveryCodeInput' } 'reset code input retained')
    [void](Wait-For { Find-Id 'RecoveryPasswordInput' } 'new password input retained')
    [void](Wait-For { Find-Id 'CompleteResetButton' } 'complete reset button retained')
    Invoke-Name 'Back to login'
    [void](Wait-For { $c = Find-Id 'ForgotPasswordLink'; $c -and $c.Current.IsEnabled -and !(Find-Id 'RecoveryUsernameInput') } 'return to login')
    Invoke-Id 'ForgotPasswordLink'
    Wait-Form
    Invoke-Name 'Back to login'
    Write-Output 'PASS Reset completion controls remain available, and Forgot Password can be reopened.'

    $adminPassword = 'Admin!26-' + [Guid]::NewGuid().ToString('N')
    $adminHash = [BCrypt.Net.BCrypt]::HashPassword($adminPassword, 12)
    $superName = 'super_' + [Guid]::NewGuid().ToString('N')
    $adminName = 'admin_' + [Guid]::NewGuid().ToString('N')
    [void](Invoke-SqliteScalar @'
INSERT INTO Users(Username,FirstName,LastName,EmailAddress,PasswordHash,RoleId,AccountStatus)
SELECT @name,'Recovery','Superuser',@email,@hash,RoleId,'Active' FROM Roles WHERE RoleName='Superuser';
'@ @{name=$superName;email=($superName+'@example.invalid');hash=$adminHash})
    Login $superName $adminPassword
    Use-Window 'UsersTab'
    Ready
    Tab 'UsersTab'
    Invoke-Id 'NewUserButton'
    Set-Text 'AdminUsernameInput' $adminName
    Set-Text 'AdminFirstNameInput' 'Recovery'
    Set-Text 'AdminLastNameInput' 'Administrator'
    Set-Text 'AdminEmailInput' ($adminName+'@example.invalid')
    Set-Text 'AdminInitialPasswordInput' $adminPassword
    (Find-Id 'AdminRoleInput').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $roleOption = Wait-For {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Laboratory Administrator'),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)))
    } 'administrator role option'
    $roleOption.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Id 'SaveUserButton'
    Ready
    $created = Invoke-SqliteScalar "SELECT COUNT(*) FROM Users u JOIN Roles r ON r.RoleId=u.RoleId WHERE u.Username=@name AND u.AccountStatus='Active' AND r.RoleName='Laboratory Administrator';" @{name=$adminName}
    if ($created -ne 1) { throw 'New administrator was not created through the dashboard.' }
    # The recovery approval below runs as this administrator, and a fresh account waits out the tenure period first.
    [void](Invoke-SqliteScalar "UPDATE Users SET CreatedAt=strftime('%Y-%m-%d %H:%M:%f','now','-15 days') WHERE Username=@name; SELECT 1;" @{name=$adminName})
    Invoke-Id 'AdminSignOutButton'
    Use-Window 'LoginButton'

    foreach ($actor in @($adminName, $superName)) {
        Invoke-Id 'ForgotPasswordLink'
        Wait-Form
        Set-Text 'RecoveryUsernameInput' $fixture
        Confirm-Request
        Invoke-Name 'OK'
        Wait-Submitted
        Invoke-Name 'Back to login'
        [void](Wait-For { !(Find-Id 'RecoveryUsernameInput') } 'recovery closed')
        Login $actor $adminPassword
        Use-Window 'PasswordRequestsTab'
        Ready
        Tab 'PasswordRequestsTab'
        Select-Request $fixture
        Invoke-Id 'ApproveResetButton'
        [void](Wait-For { $c = Find-Id 'AdminStatusText'; $c -and $c.Current.Name -like 'Verify this person*' } 'identity verification required')
        (Find-Id 'IdentityVerifiedCheck').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Invoke-Id 'ApproveResetButton'
        $resetCode = Wait-For {
            $c = Find-Id 'IssuedResetCode'
            if ($c) { $c.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
        } 'administrator-issued code'
        if ($resetCode -cnotmatch '^[A-F0-9]{32}$') { throw 'Issued code was truncated or malformed.' }
        Invoke-Name 'Done'
        Ready
        Invoke-Id 'AdminSignOutButton'
        Use-Window 'LoginButton'
        Invoke-Id 'ForgotPasswordLink'
        Wait-Form
        $newPassword = 'Reset!26-' + [Guid]::NewGuid().ToString('N')
        Set-Text 'RecoveryCodeInput' $resetCode
        Set-Text 'RecoveryPasswordInput' $newPassword
        Set-Text 'RecoveryConfirmInput' $newPassword
        Invoke-Id 'CompleteResetButton'
        [void](Wait-For { $c = Find-Id 'RecoveryStatusText'; $c -and $c.Current.Name -eq 'Enter the username of the account being recovered. Use the same username as your reset request.' -and !$c.Current.IsOffscreen } 'visible recovery username validation')
        $untouched = Invoke-SqliteScalar "SELECT COUNT(*) FROM PasswordResetRequests WHERE UserId=@id AND Status='Approved' AND FailedAttempts=0;" @{id=$fixtureId}
        if ($untouched -ne 1) { throw 'Missing username consumed a valid code.' }
        Capture 'reset-username-required.png'
        Set-Text 'RecoveryUsernameInput' $fixture
        Set-Text 'RecoveryCodeInput' ''
        Invoke-Id 'CompleteResetButton'
        [void](Wait-For { $c = Find-Id 'RecoveryStatusText'; $c -and $c.Current.Name -eq 'Enter the administrator-issued reset code for this username.' } 'missing code validation')
        Set-Text 'RecoveryCodeInput' $resetCode
        Set-Text 'RecoveryConfirmInput' 'Does-not-match1!'
        Invoke-Id 'CompleteResetButton'
        [void](Wait-For { $c = Find-Id 'RecoveryStatusText'; $c -and $c.Current.Name -eq 'The New Passwords Do Not Match.' } 'password confirmation validation')
        Set-Text 'RecoveryConfirmInput' $newPassword
        $untouched = Invoke-SqliteScalar "SELECT COUNT(*) FROM PasswordResetRequests WHERE UserId=@id AND Status='Approved' AND FailedAttempts=0;" @{id=$fixtureId}
        if ($untouched -ne 1) { throw 'Form validation consumed a valid code or attempt.' }
        Write-Output 'PASS Missing username/code and mismatched passwords show specific errors without consuming the code.'
        Invoke-Id 'CompleteResetButton'
        [void](Wait-For { $c = Find-Id 'RecoveryStatusText'; $c -and $c.Current.Name -eq 'Password Updated. The reset code was verified and the new password is now active. Return to Login and use your New Password.' -and !$c.Current.IsOffscreen } 'visible approved reset completion')
        Capture 'reset-completed.png'
        $savedHash = Invoke-SqliteScalar 'SELECT PasswordHash FROM Users WHERE Id=@id;' @{id=$fixtureId}
        if (![BCrypt.Net.BCrypt]::Verify($newPassword, $savedHash)) { throw 'Completed reset did not save the new password.' }
        Invoke-Name 'Back to login'
        [void](Wait-For { !(Find-Id 'RecoveryUsernameInput') } 'recovery closed')
        Login $fixture $newPassword
        Use-Window 'SignOutButton'
        Invoke-Id 'SignOutButton'
        Use-Window 'LoginButton'
        Write-Output 'PASS Approved code from a newly created administrator or Superuser completes recovery and permits login.'
    }
} finally {
    if ($process) {
        $process.Refresh()
        if (!$process.HasExited) {
            [void]$process.CloseMainWindow()
            if (!$process.WaitForExit(5000)) { $process.Kill(); [void]$process.WaitForExit(5000) }
        }
        $process.Dispose()
    }
    if ($secret) { $secret.Dispose() }
    $env:MRHUMEDLIS_DATA_DIRECTORY = $originalDirectory
    if (Test-Path -LiteralPath $dataDirectory) { Remove-Item -LiteralPath $dataDirectory -Recurse -Force }
}
