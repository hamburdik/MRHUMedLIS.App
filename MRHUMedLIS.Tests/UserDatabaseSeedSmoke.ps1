# Verify fresh SQLite schema/seeds, repeated initialization and SQLCipher
# encryption with the isolated harness suite, not a SQL Server source database.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
Write-Output (Invoke-SqliteSmokeHarness '--sqlite' -TimeoutMilliseconds 180000)
