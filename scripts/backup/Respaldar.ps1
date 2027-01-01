<#
.SYNOPSIS
  Respaldo completo y cifrado de NinjaTrader 8 y del proyecto, sin cerrar NinjaTrader.
.DESCRIPTION
  Primera vez (pide la clave y la guarda en Windows Credential Manager):
    powershell -ExecutionPolicy Bypass -File scripts\backup\Respaldar.ps1 -ConfigurarClave
  Cada respaldo (consola como administrador):
    powershell -ExecutionPolicy Bypass -File scripts\backup\Respaldar.ps1 -Destinos D:\Backups,Z:\Backups
  Copia desde una instantánea de volumen (VSS), arma un manifiesto SHA-256, cifra con 7-Zip
  (AES-256, nombres incluidos), prueba el archivo y lo copia a cada destino. No borra respaldos viejos.
#>
[CmdletBinding()]
param(
  [string[]]$Destinos,
  [string]$Proyecto = 'C:\NiSuperbotRPA',
  [string]$SuperBot = 'C:\SuperBot',
  [string]$NT8,
  [string[]]$CarpetasWork,
  [string[]]$Extras = @(),
  [string]$PgBin = 'C:\Program Files\PostgreSQL\17\bin',
  [string]$Ruta7z,
  [Security.SecureString]$Clave,
  [switch]$ConReproduccion,
  [switch]$SinPostgres,
  [switch]$ConfigurarClave
)
. (Join-Path $PSScriptRoot 'Comun.ps1')

if ($ConfigurarClave) {
  if ($null -ne [SuperBot.Credencial]::Leer($CredencialClave)) {
    Write-Warning 'Ya hay una clave. Los respaldos hechos con ella solo se abren si la tenés anotada.'
    if ((Read-Host 'Escribí REEMPLAZAR para cambiarla') -cne 'REEMPLAZAR') { Write-Host 'Sin cambios.'; return }
  }
  $a = ConvertFrom-Segura (Read-Host 'Clave del respaldo (16 caracteres o más)' -AsSecureString)
  $b = ConvertFrom-Segura (Read-Host 'Repetila' -AsSecureString)
  if ($a -cne $b) { throw 'Las claves no coinciden. No se guardó nada.' }
  Assert-Clave $a
  [SuperBot.Credencial]::Guardar($CredencialClave, 'backup', $a)
  Write-Host 'Clave guardada. Anotala también fuera de esta máquina: sin ella no se puede restaurar.'
  return
}

# Con -File, PowerShell 5.1 entrega "a,b" como un solo texto.
$Destinos = @($Destinos | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
if (-not $Destinos) { throw 'Indicá al menos un destino con -Destinos.' }
$yo = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $yo.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  throw 'Hace falta una consola de administrador para crear la instantánea de volumen.'
}
if (-not $NT8) { $NT8 = Get-CarpetaNT8 }
$NT8 = Resolve-Absoluta $NT8
$Proyecto = Resolve-Absoluta $Proyecto
$SuperBot = Resolve-Absoluta $SuperBot
$Destinos = @($Destinos | ForEach-Object { Resolve-Absoluta $_ })
if (-not (Test-Path -LiteralPath (Join-Path $NT8 'db\NinjaTrader.sqlite'))) { throw "No parece la carpeta de NinjaTrader 8: $NT8" }
$exe7z = Resolve-7Zip $Ruta7z
$textoClave = Get-Clave $Clave
foreach ($d in $Destinos) {
  New-Item -ItemType Directory -Path $d -Force | Out-Null
  $prueba = Join-Path $d ".prueba_$([guid]::NewGuid().ToString('N'))"
  [IO.File]::WriteAllText($prueba, 'x'); [IO.File]::Delete($prueba)
}

# Componentes: nombre dentro del respaldo, origen y exclusiones.
$sinCache = @('tmp', 'cache', 'EBWebView', 'BrazeWebView2', 'BrazeWebSDK', 'db\cache')
if (-not $ConReproduccion) { $sinCache += 'db\replay' }
$componentes = @(@{ Nombre = 'nt8'; Origen = $NT8; Rutas = $sinCache; Nombres = @() })
if (Test-Path -LiteralPath $SuperBot) { $componentes += @{ Nombre = 'superbot'; Origen = $SuperBot; Rutas = @(); Nombres = @() } }
$ausentes = @()
if (-not $CarpetasWork) {
  # Todo work, salvo los temporales de este script y los respaldos parciales viejos.
  $CarpetasWork = @(Get-ChildItem -LiteralPath (Join-Path $Proyecto 'work') -Directory |
      Where-Object { $_.Name -notin 'backup-nt8', 'respaldos' } | ForEach-Object { $_.Name })
}
$CarpetasWork = @($CarpetasWork | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
foreach ($c in $CarpetasWork) {
  $o = Join-Path $Proyecto "work\$c"
  if (Test-Path -LiteralPath $o) { $componentes += @{ Nombre = "work\$c"; Origen = $o; Rutas = @(); Nombres = @('.venv', 'venv', '__pycache__') } }
  else { $ausentes += $c; Write-Warning "No existe, no se respalda: $o" }
}
if (Test-Path -LiteralPath (Join-Path $Proyecto 'config')) { $componentes += @{ Nombre = 'config'; Origen = (Join-Path $Proyecto 'config'); Rutas = @(); Nombres = @() } }
$volumen = [IO.Path]::GetPathRoot($NT8)
foreach ($c in $componentes) {
  if ([IO.Path]::GetPathRoot($c.Origen) -ne $volumen) { throw "Todo debe estar en $volumen para usar una sola instantánea: $($c.Origen)" }
}

$nombre = "nt8_$(Get-Date -Format 'yyyyMMdd_HHmmss')"
$trabajo = Join-Path $Proyecto "work\backup-nt8\tmp_$nombre"
$datos = Join-Path $trabajo 'datos'
$enlace = Join-Path $trabajo 'instantanea'
$sombraId = $null
Get-ChildItem -Path (Join-Path $Proyecto 'work\backup-nt8') -Directory -ErrorAction SilentlyContinue |
  Where-Object { $_.Name -like 'tmp_*' -or $_.Name -like 'extraido_*' } |
  ForEach-Object { Write-Warning "Quedó de una corrida interrumpida, con tokens en claro. Revisala y borrala: $($_.FullName)" }
$reloj = [Diagnostics.Stopwatch]::StartNew()
New-CarpetaPrivada $trabajo
try {
  New-Item -ItemType Directory -Path $datos | Out-Null
  if (-not $SinPostgres) {
    $b = [SuperBot.Credencial]::Leer('superbot/postgres')
    if ($null -eq $b) { throw 'Falta la credencial superbot/postgres. Usá -SinPostgres para omitir la base.' }
    New-Item -ItemType Directory -Path (Join-Path $datos 'postgres') | Out-Null
    # ingest no puede leer schema_migrations; se rehace con 'migrate force' al restaurar.
    $env:PGPASSWORD = [Text.Encoding]::Unicode.GetString($b)
    try {
      & (Join-Path $PgBin 'pg_dump.exe') -h 127.0.0.1 -U ingest -w -Fc --exclude-table=public.schema_migrations -f (Join-Path $datos 'postgres\superbot.dump') superbot
      if ($LASTEXITCODE -ne 0) { throw "pg_dump falló ($LASTEXITCODE)." }
    } finally { Remove-Item Env:\PGPASSWORD }
  }

  $r = Invoke-CimMethod -ClassName Win32_ShadowCopy -MethodName Create -Arguments @{ Volume = $volumen; Context = 'ClientAccessible' }
  if ($r.ReturnValue -ne 0) { throw "No se pudo crear la instantánea (código $($r.ReturnValue))." }
  $sombraId = $r.ShadowID
  $sombra = Get-CimInstance Win32_ShadowCopy -Filter "ID='$sombraId'"
  cmd.exe /c mklink /d "$enlace" "$($sombra.DeviceObject)\" | Out-Null
  if ($LASTEXITCODE -ne 0) { throw 'No se pudo montar la instantánea.' }
  foreach ($c in $componentes) {
    $o = Join-Path $enlace $c.Origen.Substring($volumen.Length)
    $x = @($c.Rutas | ForEach-Object { Join-Path $o $_ })
    Invoke-Robocopy $o (Join-Path $datos $c.Nombre) $x $c.Nombres
  }

  $tareas = Join-Path $datos 'tareas'
  New-Item -ItemType Directory -Path $tareas | Out-Null
  Get-ScheduledTask -TaskName 'SuperBot*' -ErrorAction SilentlyContinue | ForEach-Object {
    Export-ScheduledTask -TaskName $_.TaskName -TaskPath $_.TaskPath | Set-Content -LiteralPath (Join-Path $tareas "$($_.TaskName).xml") -Encoding Unicode
  }
  $escritorio = Join-Path $datos 'escritorio'
  New-Item -ItemType Directory -Path $escritorio | Out-Null
  Get-ChildItem -LiteralPath ([Environment]::GetFolderPath('Desktop')) -File |
    Where-Object { $_.Extension -in '.cmd', '.bat', '.lnk' } | Copy-Item -Destination $escritorio
  foreach ($e in @($Extras | ForEach-Object { $_ -split ',' } | Where-Object { $_ })) {
    New-Item -ItemType Directory -Path (Join-Path $datos 'extras') -Force | Out-Null
    Copy-Item -LiteralPath $e -Destination (Join-Path $datos 'extras') -Recurse
  }

  $filas = New-Manifiesto $datos (Join-Path $trabajo 'manifiesto.csv')
  [ordered]@{
    formato        = $Formato
    creado_utc     = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    version_nt8    = Get-VersionNT8
    nt8_abierto    = [bool](Get-Process -Name NinjaTrader -ErrorAction SilentlyContinue)
    reproduccion   = [bool]$ConReproduccion
    postgres       = -not $SinPostgres
    componentes    = @($componentes | ForEach-Object { $_.Nombre })
    ausentes       = $ausentes
    archivos       = $filas.Count
    bytes          = ($filas | Measure-Object bytes -Sum).Sum
  } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $trabajo 'inventario.json') -Encoding UTF8

  $archivo = Join-Path $trabajo "$nombre.7z"
  Invoke-7Zip $exe7z "a -t7z -mx=5 -mhe=on -p -- `"$archivo`" `"$datos`" `"$trabajo\manifiesto.csv`" `"$trabajo\inventario.json`"" $textoClave 2
  Invoke-7Zip $exe7z "t -- `"$archivo`"" $textoClave

  $hash = (Get-FileHash -LiteralPath $archivo -Algorithm SHA256).Hash
  foreach ($d in $Destinos) {
    $final = Join-Path $d "$nombre.7z"
    Copy-Item -LiteralPath $archivo -Destination "$final.parcial"
    if ((Get-FileHash -LiteralPath "$final.parcial" -Algorithm SHA256).Hash -ne $hash) { throw "La copia en $d no coincide." }
    Move-Item -LiteralPath "$final.parcial" -Destination $final
    Set-Content -LiteralPath "$final.sha256" -Value "$hash  $nombre.7z" -Encoding Ascii
    Write-Host "OK $final"
  }
  Write-Host ("{0} archivos, {1:N0} MB, cifrado {2:N0} MB, {3:N0} s" -f $filas.Count,
    (($filas | Measure-Object bytes -Sum).Sum / 1MB), ((Get-Item -LiteralPath $archivo).Length / 1MB), $reloj.Elapsed.TotalSeconds)
} finally {
  # Cada paso se intenta aunque falle el anterior. Primero el enlace: un borrado
  # recursivo no debe entrar en la instantánea.
  $fallas = @()
  try { if (Test-Path -LiteralPath $enlace) { [IO.Directory]::Delete($enlace) } } catch { $fallas += "enlace: $_" }
  try { if ($sombraId) { Get-CimInstance Win32_ShadowCopy -Filter "ID='$sombraId'" | Remove-CimInstance } } catch { $fallas += "instantánea ${sombraId}: $_" }
  try { if (Test-Path -LiteralPath $datos) { Remove-Item -LiteralPath $datos -Recurse -Force } } catch { $fallas += "datos en claro: $_" }
  try { if ((Test-Path -LiteralPath $trabajo) -and -not (Test-Path -LiteralPath $enlace)) { Remove-Item -LiteralPath $trabajo -Recurse -Force } } catch { $fallas += "temporales: $_" }
  foreach ($f in $fallas) { Write-Warning "Limpieza incompleta en ${trabajo}: $f" }
}
