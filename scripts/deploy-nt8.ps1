<#
.SYNOPSIS
  Copia nt8/Strategies y nt8/AddOns al directorio Custom de NinjaTrader 8 para compilar y probar.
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
# La carpeta de destino se borra antes de copiar: solo se acepta la del SuperBot dentro de Custom.
if (-not [IO.Path]::IsPathRooted($Target)) { throw "Target debe ser una ruta absoluta: $Target" }
$Target = [IO.Path]::GetFullPath($Target).TrimEnd('\')
if ($Target -notlike '*\bin\Custom\Strategies\SuperBot') { throw "Target debe terminar en \bin\Custom\Strategies\SuperBot: $Target" }
$custom = Split-Path (Split-Path $Target -Parent) -Parent
if (-not (Test-Path $custom)) { throw "No se encontró NinjaTrader 8 en: $custom" }

if (Get-Process -Name 'NinjaTrader' -ErrorAction SilentlyContinue) {
  Write-Warning 'NinjaTrader está abierto: después de copiar, compilá con F5 en el NinjaScript Editor.'
}

function Copy-Module([string]$From, [string]$To, [string]$BackupName) {
  if (Test-Path -LiteralPath $To) {
    # Fuera de bin\Custom: NT8 compila todo .cs de ese árbol y el backup duplicaría clases.
    $backupRoot = Join-Path (Split-Path (Split-Path $custom -Parent) -Parent) 'SuperBot_backups'
    New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
    $backup = Join-Path $backupRoot "${BackupName}_$(Get-Date -Format 'yyyyMMdd_HHmmss')"
    Copy-Item -LiteralPath $To -Destination $backup -Recurse
    Remove-Item -LiteralPath $To -Recurse -Force
    Write-Host "Backup: $backup"
  }
  New-Item -ItemType Directory -Path $To -Force | Out-Null
  Get-ChildItem $From -Recurse -Filter *.cs | ForEach-Object {
    $rel = $_.FullName.Substring($From.Length).TrimStart('\')
    $dst = Join-Path $To $rel
    New-Item -ItemType Directory -Path (Split-Path $dst -Parent) -Force | Out-Null
    Copy-Item $_.FullName $dst -Force
  }
  $n = @(Get-ChildItem $To -Recurse -Filter *.cs).Count
  Write-Host "Copiados $n archivos .cs a $To"
}

# El complemento usa los módulos de Strategies: van siempre juntos.
$addOns = Join-Path (Split-Path $Source -Parent) 'AddOns'
$addOnsTarget = Join-Path $custom 'AddOns\SuperBot'
# Un enlace podría llevar el borrado a otra carpeta, por ejemplo el repo. Se comprueban todas antes de tocar alguna.
foreach ($dir in @((Split-Path $Target -Parent), $Target, (Split-Path $addOnsTarget -Parent), $addOnsTarget)) {
  if ((Test-Path -LiteralPath $dir) -and (Get-Item -LiteralPath $dir -Force).LinkType) { throw "Es un enlace, no una carpeta: $dir" }
}
Copy-Module $Source $Target 'SuperBot'
if (Test-Path $addOns) {
  Copy-Module $addOns $addOnsTarget 'SuperBot_AddOns'
}
