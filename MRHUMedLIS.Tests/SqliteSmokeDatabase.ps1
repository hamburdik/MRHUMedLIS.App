# Windows PowerShell 5 cannot load the net10 SQLite provider. Use the prebuilt
# harness; AppConfig supplies SQLCipher/DPAPI and inherits MRHUMEDLIS_DATA_DIRECTORY.
$script:SqliteSmokeDotnetPath = 'C:\Program Files\dotnet\dotnet.exe'
$script:SqliteSmokeHarnessPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'bin/Debug/net10.0/MRHUMedLIS.Tests.dll'))
$script:SqliteSmokeWriteLocks = @{}

# The login page offers to take over the records the predecessor program left in %LOCALAPPDATA%\MSHCMedLIS, and the
# developer's machine may still hold them. A smoke is not a clinic desktop, and that offer shifts the lower half of the
# login page, so unless a run names a predecessor folder of its own the search is pointed at an empty one.
if (-not $env:MRHUMEDLIS_LEGACY_DATA_DIRECTORY) {
    $env:MRHUMEDLIS_LEGACY_DATA_DIRECTORY = Join-Path ([IO.Path]::GetTempPath()) 'MRHUNoPredecessor'
}

function New-SqliteSmokeProcess([string]$Mode) {
    if ($Mode -notin @('--sql', '--hold-write-lock', '--accounts', '--sqlite')) { throw 'Unsupported SQLite harness mode.' }
    if (!(Test-Path -LiteralPath $script:SqliteSmokeDotnetPath -PathType Leaf)) { throw 'The dotnet host is missing: C:\Program Files\dotnet\dotnet.exe' }
    if (!(Test-Path -LiteralPath $script:SqliteSmokeHarnessPath -PathType Leaf)) {
        throw "Build MRHUMedLIS.Tests.csproj before running smoke tests. Missing harness: $script:SqliteSmokeHarnessPath"
    }
    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $script:SqliteSmokeDotnetPath
    $startInfo.Arguments = '"' + $script:SqliteSmokeHarnessPath + '" ' + $Mode
    $startInfo.WorkingDirectory = $PSScriptRoot
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $startInfo.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
    $child = [Diagnostics.Process]::new()
    $child.StartInfo = $startInfo
    try {
        if (!$child.Start()) { throw 'Could not start the SQLite test harness.' }
        $child
    } catch { $child.Dispose(); throw }
}

function Invoke-SqliteSmokeHarness([string]$Mode, [string]$InputJson, [int]$TimeoutMilliseconds = 60000) {
    $child = New-SqliteSmokeProcess $Mode
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        if ($null -ne $InputJson) { $child.StandardInput.WriteLine($InputJson) }
        $child.StandardInput.Close()
        if (!$child.WaitForExit($TimeoutMilliseconds)) {
            # This is exclusively the child started above, never an existing app/process.
            $child.Kill()
            [void]$child.WaitForExit(5000)
            throw "SQLite test harness timed out in mode $Mode."
        }
        $output = $stdout.GetAwaiter().GetResult()
        $errorText = $stderr.GetAwaiter().GetResult()
        if ($child.ExitCode -ne 0) { throw "SQLite test harness failed ($Mode, exit $($child.ExitCode)): $errorText" }
        $output
    } finally {
        if (!$child.HasExited) { $child.Kill(); [void]$child.WaitForExit(5000) }
        $child.Dispose()
    }
}

function Invoke-SqliteScalar([string]$Sql, $Parameters = @{}) {
    if ([string]::IsNullOrWhiteSpace($Sql)) { throw 'SQL must not be empty.' }
    if ($Parameters -isnot [Collections.IDictionary]) { throw 'SQL parameters must be a dictionary.' }
    $bound = @{}
    foreach ($key in $Parameters.Keys) {
        $value = $Parameters[$key]
        if ($value -is [DateTime]) {
            $value = $value.ToString('yyyy-MM-dd HH:mm:ss.FFFFFFF', [Globalization.CultureInfo]::InvariantCulture)
        } elseif ($value -is [DBNull]) {
            $value = $null
        } elseif ($null -ne $value -and $value -isnot [string] -and $value -isnot [bool] -and
            $value -isnot [byte] -and $value -isnot [sbyte] -and $value -isnot [int16] -and $value -isnot [uint16] -and
            $value -isnot [int32] -and $value -isnot [uint32] -and $value -isnot [int64] -and $value -isnot [uint64] -and
            $value -isnot [single] -and $value -isnot [double] -and $value -isnot [decimal]) {
            throw "Unsupported SQL parameter type for $key. Supply a primitive or a date string."
        }
        $bound[[string]$key] = $value
    }
    $json = ConvertTo-Json -InputObject @{Sql=$Sql;Parameters=$bound} -Depth 4 -Compress
    $output = Invoke-SqliteSmokeHarness '--sql' $json
    if ([string]::IsNullOrWhiteSpace($output)) { throw 'SQLite scalar mode did not return JSON.' }
    ConvertFrom-Json -InputObject $output
}

function Start-SqliteWriteLock {
    $child = New-SqliteSmokeProcess '--hold-write-lock'
    $stderr = $child.StandardError.ReadToEndAsync()
    try {
        $ready = $child.StandardOutput.ReadLineAsync()
        if (!$ready.Wait(15000)) { throw 'Timed out waiting for SQLite writer READY.' }
        if ($ready.GetAwaiter().GetResult() -cne 'READY') {
            if ($child.WaitForExit(1000)) { throw "SQLite writer failed before READY: $($stderr.GetAwaiter().GetResult())" }
            throw 'SQLite writer did not emit exactly READY.'
        }
        if ($child.HasExited) { throw 'SQLite writer exited instead of holding its transaction.' }
        $script:SqliteSmokeWriteLocks[$child.Id] = @{Process=$child;Stderr=$stderr}
        $child
    } catch {
        try { $child.StandardInput.WriteLine(); $child.StandardInput.Close() } catch {}
        if (!$child.WaitForExit(5000)) { $child.Kill(); [void]$child.WaitForExit(5000) }
        $child.Dispose()
        throw
    }
}

function Stop-SqliteWriteLock([Diagnostics.Process]$Process) {
    if (!$Process) { return }
    $owned = $script:SqliteSmokeWriteLocks[$Process.Id]
    if (!$owned -or ![object]::ReferenceEquals($owned.Process, $Process)) {
        throw 'Refusing to release or terminate an unfamiliar process.'
    }
    try {
        if (!$Process.HasExited) {
            $Process.StandardInput.WriteLine()
            $Process.StandardInput.Flush()
            $Process.StandardInput.Close()
            if (!$Process.WaitForExit(15000)) {
                $Process.Kill()
                [void]$Process.WaitForExit(5000)
                throw 'SQLite writer did not roll back and exit after release.'
            }
        }
        $errorText = $owned.Stderr.GetAwaiter().GetResult()
        if ($Process.ExitCode -ne 0) { throw "SQLite writer failed (exit $($Process.ExitCode)): $errorText" }
    } finally {
        if (!$Process.HasExited) { $Process.Kill(); [void]$Process.WaitForExit(5000) }
        $script:SqliteSmokeWriteLocks.Remove($Process.Id)
        $Process.Dispose()
    }
}

# Reports file away under the operator's own Documents folder unless the workstation names a folder of its own, so a
# run that opens a preview leaves its synthetic PDFs in the live archive beside the real reports. The run names its own
# folder through the same setting the Settings page writes, so every export sits inside the directory the run deletes.
# The harness answers against whichever data directory the environment names, so the write is refused unless that
# directory is a disposable one under the temporary root.
function Set-SmokePdfDirectory([string]$directory) {
    if ([string]::IsNullOrWhiteSpace($directory)) { throw 'A PDF folder is required.' }
    $data = $env:MRHUMEDLIS_DATA_DIRECTORY
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
    if ([string]::IsNullOrWhiteSpace($data) -or !$data.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to name a PDF folder for a database this run does not own: $data"
    }
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
    Invoke-SqliteScalar @"
INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES ('PdfOutputDirectory', @directory)
ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
"@ @{directory=[IO.Path]::GetFullPath($directory)} | Out-Null
}
