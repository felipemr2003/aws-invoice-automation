param(
    [int]$Port = 4566
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$motoExe = Join-Path $repoRoot '.venv\Scripts\moto_server.exe'

if (-not (Test-Path $motoExe)) {
    Write-Host "Creating Python virtualenv on D:\ and installing moto[server]==5.2.7..." -ForegroundColor Cyan
    $env:PIP_CACHE_DIR = Join-Path $repoRoot '.cache\pip'
    $env:TEMP = Join-Path $repoRoot '.cache\tmp'
    $env:TMP = Join-Path $repoRoot '.cache\tmp'
    New-Item -ItemType Directory -Force $env:PIP_CACHE_DIR, $env:TEMP | Out-Null
    python -m venv (Join-Path $repoRoot '.venv')
    & (Join-Path $repoRoot '.venv\Scripts\pip.exe') install --no-input 'moto[server]==5.2.7'
}

Write-Host "Starting Moto AWS Emulator (S3, SQS, DynamoDB) at http://127.0.0.1:$Port ..." -ForegroundColor Green
& $motoExe -H 127.0.0.1 -p $Port
