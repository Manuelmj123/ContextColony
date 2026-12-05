<#
.SYNOPSIS
  Restore a backup created by backup.ps1 / backup.sh. REPLACES the current database contents.
.EXAMPLE
  scripts\restore.ps1 -File backups\contextcolony-20260101T030000Z.dump
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$File,
    [switch]$Yes,
    [string[]]$ComposeFiles = @()
)
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
Set-Location $Root

if (-not (Test-Path $File)) { throw "Backup file not found: $File" }
$File = (Resolve-Path $File).Path

$composeArgs = @('compose')
foreach ($f in $ComposeFiles) { $composeArgs += @('-f', $f) }

if (-not $Yes) {
    $answer = Read-Host "This will REPLACE all ContextColony data with '$File'. Type 'restore' to continue"
    if ($answer -ne 'restore') { Write-Host 'Aborted.'; exit 1 }
}

Write-Host '==> Stopping application containers'
& docker @composeArgs stop contextcolony worker 2>$null
if ($LASTEXITCODE -ne 0) { & docker @composeArgs stop contextcolony }

Write-Host '==> Ensuring postgres is running'
& docker @composeArgs up -d postgres
for ($i = 0; $i -lt 60; $i++) {
    & docker @composeArgs exec -T postgres sh -c 'pg_isready -U $POSTGRES_USER -d $POSTGRES_DB' *> $null
    if ($LASTEXITCODE -eq 0) { break }
    Start-Sleep -Seconds 2
}

Write-Host "==> Restoring $File"
$tmp = '/tmp/contextcolony-restore.dump'
$containerId = (& docker @composeArgs ps -q postgres).Trim()
& docker cp $File "${containerId}:$tmp"
if ($LASTEXITCODE -ne 0) { throw 'Copying the backup into the container failed.' }
& docker @composeArgs exec -T postgres sh -c "pg_restore -U `$POSTGRES_USER -d `$POSTGRES_DB --clean --if-exists --no-owner --no-privileges --exit-on-error $tmp; rc=`$?; rm -f $tmp; exit `$rc"
if ($LASTEXITCODE -ne 0) { throw 'pg_restore failed.' }

Write-Host '==> Starting ContextColony (pending migrations are applied automatically)'
& docker @composeArgs up -d contextcolony
Write-Host '==> Restore complete.'
