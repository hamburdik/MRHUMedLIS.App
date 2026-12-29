param(
    [Parameter(Mandatory)][string]$Username,
    [Parameter(Mandatory)][string]$Password,
    [switch]$SkipRegistration,
    [string]$AppPath = ''
)
# A mandatory parameter is bound before the script scope exists, so $PSScriptRoot is still empty inside a default.
if (!$AppPath) { $AppPath = Join-Path $PSScriptRoot '../MRHUMedLIS.App/bin/x64/Debug/net10.0-windows10.0.19041.0/win-x64/MRHUMedLIS.App.exe' }

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
# Same isolation as the shared helper gives the other runs: this script clicks the lower half of the login page, and
# the takeover offer moves it. A parent smoke that wants a predecessor folder sets the variable before starting this.
if (-not $env:MRHUMEDLIS_LEGACY_DATA_DIRECTORY) {
    $env:MRHUMEDLIS_LEGACY_DATA_DIRECTORY = Join-Path ([IO.Path]::GetTempPath()) 'MRHUNoPredecessor'
}
$process = Start-Process $AppPath -PassThru
$success = $false

function Wait-For([scriptblock]$condition) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do { $result = & $condition } while (!$result -and $timer.Elapsed.TotalSeconds -lt 20)
    if (!$result) { throw 'Timed out waiting for authentication UI state.' }
    $result
}
function Get-Window($title) {
    [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Children,
        [Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $title)))
}
function Test-LandingOpen {
    # Only an MLS is taken to the laboratory page, so a refused sign in must leave neither landing window standing.
    [bool](Get-Window ('Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' Laboratory Entry')) -or
        [bool](Get-Window ('Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' Dashboard'))
}
function Find-Id($id) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
}
function Find-Name($name) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function Invoke-Id($id) {
    (Wait-For { Find-Id $id }).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text($id, $value) {
    $pattern = (Wait-For { Find-Id $id }).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($value)
    [void](Wait-For { $pattern.Current.Value -ceq $value })
}
function Enter-Captcha {
    $texts = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $captcha = ($texts | Where-Object { $_.Current.Name -match '^[A-Z2-9]$' } | ForEach-Object { $_.Current.Name }) -join ''
    if (!$captcha) { throw 'Visible captcha was not found.' }
    Set-Text 'CaptchaInput' $captcha
}
function Dismiss-Message($message) {
    [void](Wait-For { Find-Name $message })
    (Wait-For { Find-Name 'OK' }).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    [void](Wait-For { !(Find-Name 'OK') })
    [void](Wait-For { $button = Find-Id 'LoginButton'; $button -and $button.Current.IsEnabled })
}

try {
    $window = Wait-For { Get-Window ('Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' Login') }
    [void](Wait-For { Find-Id 'UsernameInput' })
    if (!$SkipRegistration) {
        Invoke-Id 'CreateAccountLink'
        $window = Wait-For { Get-Window ('Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' Create Account') }
        $roles = Wait-For { Find-Id 'RoleInput' }
        $expand = $roles.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $expand.Expand()
        $items = @(Wait-For {
            $found = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true))
            if ($found.Count -gt 0) { $found }
        })
        # An expanded dropdown keeps the containers of its last appearance in the tree, so judge the ranks on offer from
        # the rows it draws on screen, and count each rank once.
        $names = @($items | Where-Object { !$_.Current.IsOffscreen } | ForEach-Object { $_.Current.Name } | Select-Object -Unique)
        $expected = @('Medical Laboratory Scientist(MLS)/Medical Technologist(MT)', 'Laboratory Administrator')
        if ($names.Count -ne 2 -or @($names | Where-Object { $_ -notin $expected }).Count -ne 0) {
            throw "Public registration exposes unexpected roles: $($names -join ', ')"
        }
        $expand.Collapse()
        Invoke-Id 'CancelButton'
        $window = Wait-For { Get-Window ('Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' Login') }
        [void](Wait-For { Find-Id 'UsernameInput' })
        Write-Output 'PASS public registration excludes Superuser and Cancel returns to login.'
    }

    Set-Text 'UsernameInput' $Username
    (Wait-For { Find-Id 'ShowPasswordCheck' }).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Set-Text 'PasswordRevealInput' $Password
    Set-Text 'CaptchaInput' 'INVALID'
    Invoke-Id 'LoginButton'
    Dismiss-Message 'The captcha code you entered is incorrect. Please try again.'
    if (Test-LandingOpen) { throw 'Invalid captcha opened a landing page.' }
    Write-Output 'PASS Superuser still requires a valid captcha.'

    Set-Text 'PasswordRevealInput' ($Password + '!wrong')
    Enter-Captcha
    Invoke-Id 'LoginButton'
    Dismiss-Message 'Invalid username or password.'
    if (Test-LandingOpen) { throw 'Invalid password opened a landing page.' }
    Write-Output 'PASS invalid Superuser password is rejected.'

    Set-Text 'PasswordRevealInput' $Password
    Enter-Captcha
    Invoke-Id 'LoginButton'
    $window = Wait-For { Get-Window ('Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' Dashboard') }
    # A Superuser is never taken to the laboratory page, so the landing window has to be the administration one, and it
    # has to name both the account signed in and the rank that gave it the accounts. The laboratory page itself, its
    # entered-by name and its Patient ID preview belong to an MLS sign in, which AdministratorWorkflowSmoke drives.
    $identity = (Wait-For { Find-Id 'AdminIdentityText' }).Current.Name
    if ($identity -notlike ('*' + $Username + '*')) { throw "The dashboard header does not name the signed in account: $identity" }
    if ($identity -notlike '*Superuser*') { throw "The dashboard header does not name the Superuser rank: $identity" }
    if (Get-Window ('Malungon RHU Clinical Laboratory ' + [char]0x2014 + ' Laboratory Entry')) { throw 'A Superuser was taken to the laboratory page.' }
    [void](Wait-For { $status = Find-Id 'AdminStatusText'; $status -and $status.Current.Name -eq 'Ready' })
    $success = $true
    Write-Output 'PASS seeded Superuser login lands on the dashboard that holds the accounts and opens no laboratory page.'
    Write-Output "TEST_PROCESS=$($process.Id) TEST_USERNAME=$Username"
} finally {
    if (!$success -and !$process.HasExited) { [void]$process.CloseMainWindow() }
}
