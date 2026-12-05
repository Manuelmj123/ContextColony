<#
.SYNOPSIS
  ContextColony bootstrap for Windows (PowerShell 5.1+ or PowerShell 7).
.DESCRIPTION
  Checks Docker, creates .env from .env.example with a random Postgres password (if missing),
  builds and starts the stack and waits until /health/ready answers.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\bootstrap.ps1
.EXAMPLE
  scripts\bootstrap.ps1 -Profiles ollama
#>
[CmdletBinding()]
param(
    [switch]$NoBuild,
    [string[]]$Profiles = @()
)
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
Set-Location $Root

function Write-Step([string]$Message) { Write-Host "==> $Message" -ForegroundColor Cyan }
function Stop-WithError([string]$Message) { Write-Host "ERROR: $Message" -ForegroundColor Red; exit 1 }

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    Stop-WithError 'Docker is not installed. Install Docker Desktop: https://docs.docker.com/desktop/'
}
docker info *> $null
if ($LASTEXITCODE -ne 0) { Stop-WithError 'Docker is installed but not running. Start Docker Desktop and retry.' }
docker compose version *> $null
if ($LASTEXITCODE -ne 0) { Stop-WithError "Docker Compose v2 is required ('docker compose'). Update Docker Desktop." }

function New-RandomPassword([int]$Length = 32) {
    $chars = [char[]]'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'
    $bytes = New-Object byte[] $Length
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($bytes)
    $rng.Dispose()
    -join ($bytes | ForEach-Object { $chars[$_ % $chars.Length] })
}

$envFile = Join-Path $Root '.env'
if (-not (Test-Path $envFile)) {
    $example = Join-Path $Root '.env.example'
    if (-not (Test-Path $example)) { Stop-WithError ".env.example not found in $Root" }
    Write-Step 'Creating .env from .env.example with a random POSTGRES_PASSWORD'
    $password = New-RandomPassword
    $content = (Get-Content $example -Raw) -replace '(?m)^POSTGRES_PASSWORD=.*$', "POSTGRES_PASSWORD=$password"
    # UTF-8 without BOM and LF line endings so Docker Compose reads it cleanly.
    $content = $content -replace "`r`n", "`n"
    [System.IO.File]::WriteAllText($envFile, $content, (New-Object System.Text.UTF8Encoding($false)))
} else {
    Write-Step '.env already exists - keeping it'
}

function Get-EnvValue([string]$Name, [string]$Default) {
    $line = Get-Content $envFile | Where-Object { $_ -match "^$Name=" } | Select-Object -Last 1
    if ($line) {
        $value = $line.Substring($Name.Length + 1).Trim()
        if ($value) { return $value }
    }
    return $Default
}
$port = Get-EnvValue 'CONTEXTCOLONY_PORT' '8080'
$publicUrl = Get-EnvValue 'CONTEXTCOLONY_PUBLIC_URL' "http://localhost:$port"

$composeArgs = @('compose')
foreach ($p in $Profiles) { $composeArgs += @('--profile', $p) }
$composeArgs += @('up', '-d')
if (-not $NoBuild) { $composeArgs += '--build' }

Write-Step 'Starting ContextColony (first build can take several minutes)'
& docker @composeArgs
if ($LASTEXITCODE -ne 0) { Stop-WithError 'docker compose up failed.' }

Write-Step "Waiting for http://localhost:$port/health/ready"
$deadline = (Get-Date).AddMinutes(5)
$ready = $false
while ((Get-Date) -lt $deadline) {
    try {
        $r = Invoke-WebRequest -Uri "http://localhost:$port/health/ready" -UseBasicParsing -TimeoutSec 5
        if ($r.StatusCode -eq 200) { $ready = $true; break }
    } catch { Start-Sleep -Seconds 3 }
}
if (-not $ready) {
    Write-Host 'ContextColony did not become ready within 5 minutes. Recent logs:' -ForegroundColor Yellow
    docker compose logs --tail 50 contextcolony
    exit 1
}

Write-Host @"

  ContextColony is running.

  Dashboard:   $publicUrl
  MCP (HTTP):  $publicUrl/mcp

  Next steps
    1. Open the dashboard and complete onboarding (admin account + workspace).
    2. Register repositories. The bundled demo ecosystem is mounted at /repos:
         /repos/storefront-web  /repos/orders-api  /repos/catalog-service  /repos/billing-worker
    3. Create an agent key (Agents page) and connect Claude Code:
         claude mcp add --transport http contextcolony $publicUrl/mcp --header "Authorization: Bearer <YOUR_API_KEY>"
       More options: integrations\README.md
    4. Fully-local AI models (optional):  docker compose --profile ollama up -d

  Logs:  docker compose logs -f contextcolony
  Stop:  docker compose down        (data is kept in Docker volumes)

"@ -ForegroundColor Green
