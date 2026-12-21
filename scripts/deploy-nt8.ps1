<#
.SYNOPSIS
  Copia nt8/Strategies al directorio Custom de NinjaTrader 8 para compilar y probar.
.DESCRIPTION
  Uso (PowerShell, desde la raíz del repo):
    powershell -ExecutionPolicy Bypass -File scripts/deploy-nt8.ps1
  Después: NinjaScript Editor -> F5 (compilar) -> probar en Playback.
  Compatible con Windows PowerShell 5.1.
#>
[CmdletBinding()]
param(
  [string]$Source,
  [string]$Target = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'NinjaTrader 8\bin\Custom\Strategies\SuperBot')
)
$ErrorActionPreference = 'Stop'

# En PowerShell 5.1 con -File, $PSScriptRoot está vacío en los defaults de param().
if (-not $Source) { $Source = Join-Path $PSScriptRoot '..\nt8\Strategies' }
$Source = (Resolve-Path $Source).Path
$custom = Split-Path (Split-Path $Target -Parent) -Parent
if (-not (Test-Path $custom)) { throw "No se encontró NinjaTrader 8 en: $custom" }

if (Get-Process -Name 'NinjaTrader' -ErrorAction SilentlyContinue) {
  Write-Warning 'NinjaTrader está abierto: después de copiar, compilá con F5 en el NinjaScript Editor.'
}

if (Test-Path $Target) {
  # Fuera de bin\Custom: NT8 compila todo .cs de ese árbol y el backup duplicaría clases.
  $backupRoot = Join-Path (Split-Path (Split-Path $custom -Parent) -Parent) 'SuperBot_backups'
  New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
  $backup = Join-Path $backupRoot "SuperBot_$(Get-Date -Format 'yyyyMMdd_HHmmss')"
  Copy-Item $Target $backup -Recurse
  Remove-Item $Target -Recurse -Force
  Write-Host "Backup: $backup"
}
New-Item -ItemType Directory -Path $Target -Force | Out-Null
Get-ChildItem $Source -Recurse -Filter *.cs | ForEach-Object {
  $rel = $_.FullName.Substring($Source.Length).TrimStart('\')
  $dst = Join-Path $Target $rel
  New-Item -ItemType Directory -Path (Split-Path $dst -Parent) -Force | Out-Null
  Copy-Item $_.FullName $dst -Force
}
$n = (Get-ChildItem $Target -Recurse -Filter *.cs).Count
Write-Host "Copiados $n archivos .cs a $Target"
