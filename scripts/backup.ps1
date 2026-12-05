<#
.SYNOPSIS
  Create a PostgreSQL backup (pg_dump custom format) in .\backups.
.EXAMPLE
  scripts\backup.ps1
.EXAMPLE
  scripts\backup.ps1 -OutFile D:\backups\colony.dump -ComposeFiles docker-compose.yml,docker-compose.prod.yml
#>
[CmdletBinding()]
param(
    [string]$OutFile,
    [string[]]$ComposeFiles = @()
)
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
Set-Location $Root

$composeArgs = @('compose')
foreach ($f in $ComposeFiles) { $composeArgs += @('-f', $f) }

New-Item -ItemType Directory -Force -Path (Join-Path $Root 'backups') | Out-Null
if (-not $OutFile) {
    $stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
    $OutFile = Join-Path $Root "backups\contextcolony-$stamp.dump"
}

Write-Host "==> Writing backup to $OutFile"
# Dump to a file inside the container and copy it out: PowerShell pipelines would corrupt binary output.
$tmp = '/tmp/contextcolony-backup.dump'
& docker @composeArgs exec -T postgres sh -c "pg_dump -U `$POSTGRES_USER -d `$POSTGRES_DB -Fc --no-owner --no-privileges -f $tmp"
if ($LASTEXITCODE -ne 0) { throw 'pg_dump failed.' }
$containerId = (& docker @composeArgs ps -q postgres).Trim()
& docker cp "${containerId}:$tmp" $OutFile
if ($LASTEXITCODE -ne 0) { throw 'Copying the backup out of the container failed.' }
& docker @composeArgs exec -T postgres rm -f $tmp | Out-Null

$size = [math]::Round((Get-Item $OutFile).Length / 1MB, 2)
Write-Host "==> Backup complete: $OutFile ($size MB)"
