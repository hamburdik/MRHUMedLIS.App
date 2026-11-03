param(
    [string]$Username = 'mshc.superuser',
    [string]$DatabasePath,
    [Security.SecureString]$NewPassword
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security

$config = Get-Content (Join-Path $PSScriptRoot '../appsettings.json') -Raw | ConvertFrom-Json
if (!$DatabasePath) {
    $dataDirectory = if ($env:MSHCMEDLIS_DATA_DIRECTORY) { $env:MSHCMEDLIS_DATA_DIRECTORY }
        else { [Environment]::ExpandEnvironmentVariables($config.Database.Directory) }
    $DatabasePath = Join-Path ([IO.Path]::GetFullPath($dataDirectory)) 'MSHCMedLIS.db'
}
$DatabasePath = [IO.Path]::GetFullPath($DatabasePath)
if (!(Test-Path $DatabasePath)) { throw "Database not found: $DatabasePath" }

$keyPath = Join-Path (Split-Path $DatabasePath -Parent) $config.Database.KeyFile
if (!(Test-Path $keyPath)) { throw "Encryption key not found: $keyPath. Run Database/SetupDatabase.ps1 first." }

$requiredAssemblies = 'SQLitePCLRaw.core', 'SQLitePCLRaw.provider.e_sqlcipher', 'SQLitePCLRaw.batteries_v2', 'Microsoft.Data.Sqlite', 'BCrypt.Net-Next'
$buildDirectory = Get-ChildItem -Path (Join-Path $PSScriptRoot '../bin') -Recurse -Filter 'Microsoft.Data.Sqlite.dll' -ErrorAction Stop |
    ForEach-Object DirectoryName |
    Where-Object { $directory = $_; ($requiredAssemblies | Where-Object { !(Test-Path (Join-Path $directory "$_.dll")) }).Count -eq 0 } |
    Select-Object -First 1
if (!$buildDirectory) { throw 'Build the app for x64 or x86 first so the SQLite and BCrypt assemblies are available under bin.' }
foreach ($name in $requiredAssemblies) {
    Add-Type -Path (Join-Path $buildDirectory "$name.dll")
}
$env:PATH = "$buildDirectory;$env:PATH"
[SQLitePCL.Batteries_V2]::Init() | Out-Null

function Get-PlainText([Security.SecureString]$Secure) {
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secure)
    try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

function Add-TextParameter($Command, [string]$Name, $Value) {
    $parameter = $Command.Parameters.Add($Name, [Microsoft.Data.Sqlite.SqliteType]::Text)
    $parameter.Value = $Value
}

function Add-IntegerParameter($Command, [string]$Name, $Value) {
    $parameter = $Command.Parameters.Add($Name, [Microsoft.Data.Sqlite.SqliteType]::Integer)
    $parameter.Value = $Value
}

$databaseKey = [Security.Cryptography.ProtectedData]::Unprotect(
    [IO.File]::ReadAllBytes($keyPath), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
try {
    $builder = New-Object Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
    $builder.DataSource = $DatabasePath
    $builder.Password = [Text.Encoding]::UTF8.GetString($databaseKey)
    $connectionString = $builder.ToString()
} finally {
    [Array]::Clear($databaseKey, 0, $databaseKey.Length)
}

$connection = New-Object Microsoft.Data.Sqlite.SqliteConnection($connectionString)
try {
    $connection.Open()

    $lookup = $connection.CreateCommand()
    $lookup.CommandText = 'SELECT Id, PasswordHash FROM Users WHERE Username = @username;'
    Add-TextParameter $lookup '@username' $Username
    $reader = $lookup.ExecuteReader()
    if (!$reader.Read()) { $reader.Dispose(); throw "No account named $Username exists in $DatabasePath" }
    $userId = $reader.GetInt32(0)
    $currentHash = $reader.GetString(1)
    $reader.Dispose()

    $seedHashes = @(
        '$2a$12$IGR4bamPbo.fL5BQsrdmYuX9q0rPbO2v1x8MCBsZFyMBH79puolO.',
        '$2a$12$0TiByqhLMQM22f.PqZrjP.rN/TZoxAVuHgLvn4dF0hpGav0DgW/M.')
    $wasSeedPassword = $seedHashes -contains $currentHash

    if (!$NewPassword) {
        Write-Output "Setting a new password for $Username."
        $first = Read-Host 'New password' -AsSecureString
        $second = Read-Host 'Confirm new password' -AsSecureString
        if ((Get-PlainText $first) -ne (Get-PlainText $second)) { throw 'The two entries do not match.' }
        $NewPassword = $first
    }
    $plain = Get-PlainText $NewPassword
    try {
        if ($plain.Length -lt 8 -or [Text.Encoding]::UTF8.GetByteCount($plain) -gt 72) {
            throw 'Password must contain at least 8 characters and at most 72 UTF-8 bytes.'
        }
        if ([BCrypt.Net.BCrypt]::Verify($plain, $currentHash)) {
            throw 'Choose a password different from the one the account currently uses.'
        }

        $hash = [BCrypt.Net.BCrypt]::HashPassword($plain, 12)
        $transaction = $connection.BeginTransaction()
        try {
            $update = $connection.CreateCommand()
            $update.Transaction = $transaction
            $update.CommandText = "UPDATE Users SET PasswordHash = @hash, UpdatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now') WHERE Id = @id;"
            Add-TextParameter $update '@hash' $hash
            Add-IntegerParameter $update '@id' $userId
            if ($update.ExecuteNonQuery() -ne 1) { throw 'The update did not affect the account.' }

            $audit = $connection.CreateCommand()
            $audit.Transaction = $transaction
            $audit.CommandText = @'
INSERT INTO ActivityLog (ActorUserId, ActorUsername, Action, TargetUserId, EntryId, Details)
VALUES (NULL, '', @action, @targetUserId, NULL, 'Set-UserPassword.ps1');
'@
            $actionName = if ($wasSeedPassword) { 'InitialPasswordChanged' } else { 'PasswordChanged' }
            Add-TextParameter $audit '@action' $actionName
            Add-IntegerParameter $audit '@targetUserId' $userId
            $audit.ExecuteNonQuery() | Out-Null
            $transaction.Commit()
        } catch { $transaction.Rollback(); throw }

        $verify = $connection.CreateCommand()
        $verify.CommandText = 'SELECT PasswordHash FROM Users WHERE Id = @id;'
        Add-IntegerParameter $verify '@id' $userId
        $storedHash = $verify.ExecuteScalar()
        if (-not [BCrypt.Net.BCrypt]::Verify($plain, $storedHash)) { throw 'The stored hash does not accept the new password.' }

        Write-Output "Password updated for $Username."
        if ($wasSeedPassword) {
            Write-Output 'The initial-password prompt will no longer appear for this account.'
        }
    } finally {
        $plain = $null
    }
} finally {
    $connection.Dispose()
}
