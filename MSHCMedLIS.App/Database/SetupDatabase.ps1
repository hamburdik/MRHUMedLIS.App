param(
    [Security.SecureString]$Password,
    [string]$DataDirectory
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$config = Get-Content (Join-Path $PSScriptRoot '../appsettings.json') -Raw | ConvertFrom-Json
if (!$DataDirectory) {
    $DataDirectory = if ($env:MSHCMEDLIS_DATA_DIRECTORY) { $env:MSHCMEDLIS_DATA_DIRECTORY }
        else { [Environment]::ExpandEnvironmentVariables($config.Database.Directory) }
}
$DataDirectory = [IO.Path]::GetFullPath($DataDirectory)
$keyPath = Join-Path $DataDirectory $config.Database.KeyFile
if (Test-Path $keyPath) { throw 'A protected database key already exists. It was not overwritten.' }
if (!$Password) { $Password = Read-Host 'SQLCipher database password' -AsSecureString }
$pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Password)
try {
    $text = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
    if ([string]::IsNullOrWhiteSpace($text)) { throw 'A database encryption password is required.' }
    $bytes = [Text.Encoding]::UTF8.GetBytes($text)
    try {
        $protected = [Security.Cryptography.ProtectedData]::Protect($bytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        [IO.Directory]::CreateDirectory($DataDirectory) | Out-Null
        $stream = [IO.File]::Open($keyPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $stream.Write($protected, 0, $protected.Length) } finally { $stream.Dispose() }
    } finally { [Array]::Clear($bytes, 0, $bytes.Length); $text = $null }
} finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
Write-Output "Protected database key created for the current Windows account: $keyPath"
Write-Output 'Start MSHCMedLIS to initialize the encrypted database and seed accounts.'
Write-Output "Open $DataDirectory/MSHCMedLIS.db in DB Browser for SQLCipher, using SQLCipher 4 defaults and the same password. SQLite has no database username."
