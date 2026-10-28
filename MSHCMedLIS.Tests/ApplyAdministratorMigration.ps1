# Historical entrypoint: verify fresh SQLite account schema/seeds and repeat
# behavior in the harness's isolated database. No SQL Server data is migrated.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SqliteSmokeDatabase.ps1')
Write-Output (Invoke-SqliteSmokeHarness '--accounts' -TimeoutMilliseconds 180000)
