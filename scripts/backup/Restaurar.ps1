<#
.SYNOPSIS
  Verifica o restaura un respaldo creado con Respaldar.ps1.
.DESCRIPTION
  Ensayo en carpeta aparte (no toca la instalación; se puede correr con NinjaTrader abierto):
    powershell -ExecutionPolicy Bypass -File scripts\backup\Restaurar.ps1 -Archivo X.7z -Carpeta C:\prueba
  Restauración real de NinjaTrader (cerrado, sin posiciones abiertas):
    powershell -ExecutionPolicy Bypass -File scripts\backup\Restaurar.ps1 -Archivo X.7z -EnLugar
  Con -SinTokens se quita la sesión guardada, para iniciar sesión con otro usuario.
  Lo que había se mueve a work\backup-nt8\previo_*; si algo falla, se vuelve atrás solo.
  Solo reemplaza lo que trae el respaldo: cachés y Reproducción quedan como están.
#>
[CmdletBinding(DefaultParameterSetName = 'Ensayo')]
param(
  [Parameter(Mandatory = $true)][string]$Archivo,
  [Parameter(Mandatory = $true, ParameterSetName = 'Ensayo')][string]$Carpeta,
  [Parameter(Mandatory = $true, ParameterSetName = 'Real')][switch]$EnLugar,
  [Parameter(ParameterSetName = 'Real')][string[]]$Componentes = @('nt8'),
  [Parameter(ParameterSetName = 'Real')][switch]$PermitirOtraVersion,
  [string]$Proyecto = 'C:\NiSuperbotRPA',
  [string]$SuperBot = 'C:\SuperBot',
  [string]$NT8,
  [switch]$SinTokens,
  [string]$Ruta7z,
  [Security.SecureString]$Clave
)
. (Join-Path $PSScriptRoot 'Comun.ps1')

function Clear-Tokens([string]$CarpetaNT8) {
  $ruta = Join-Path $CarpetaNT8 'Config.xml'
  $x = New-Object Xml.XmlDocument
  $x.PreserveWhitespace = $true
  $x.Load($ruta)
  $nodos = @($x.SelectNodes("//*[local-name()='CachedConnectionTokens']"))
  foreach ($n in $nodos) { foreach ($h in @($n.ChildNodes)) { [void]$n.RemoveChild($h) } }
  $x.Save($ruta)
  Write-Host "Tokens de sesión quitados ($($nodos.Count) bloque)."
}

$Archivo = (Resolve-Path -LiteralPath $Archivo).Path
$exe7z = Resolve-7Zip $Ruta7z
if (-not $NT8) { $NT8 = Get-CarpetaNT8 }
if ($EnLugar) {
  $Componentes = @($Componentes | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
  # Con -NT8 en otra carpeta se puede ensayar el reemplazo completo sin cerrar NinjaTrader.
  $esLaReal = [IO.Path]::GetFullPath($NT8).TrimEnd('\') -eq [IO.Path]::GetFullPath((Get-CarpetaNT8)).TrimEnd('\')
  if ($esLaReal -and (Get-Process -Name NinjaTrader -ErrorAction SilentlyContinue)) { throw 'NinjaTrader está abierto. Cerralo sin posiciones abiertas y repetí.' }
  if ($Componentes -contains 'superbot' -and (Get-Process -Name superbot-core -ErrorAction SilentlyContinue)) { throw 'superbot-core está en marcha. Detenelo antes de restaurar superbot.' }
}
elseif ((Test-Path -LiteralPath $Carpeta) -and (Get-ChildItem -LiteralPath $Carpeta -Force | Select-Object -First 1)) {
  throw "La carpeta de ensayo debe estar vacía: $Carpeta"
}
$lateral = "$Archivo.sha256"
if (Test-Path -LiteralPath $lateral) {
  $esperado = ((Get-Content -LiteralPath $lateral -TotalCount 1) -split '\s+')[0]
  if ((Get-FileHash -LiteralPath $Archivo -Algorithm SHA256).Hash -ne $esperado) { throw 'El archivo está dañado: no coincide su SHA-256.' }
}
$textoClave = Get-Clave $Clave

$sello = Get-Date -Format 'yyyyMMdd_HHmmss'
$base = Join-Path $Proyecto 'work\backup-nt8'
if ($EnLugar) { $extraido = Join-Path $base "extraido_$sello" } else { $extraido = $Carpeta }
$terminado = $false
New-Item -ItemType Directory -Path $extraido -Force | Out-Null
try {
  # Sin -p: vacío significa clave vacía y 7-Zip no la pide.
  Invoke-7Zip $exe7z "x -y -o`"$extraido`" -- `"$Archivo`"" $textoClave
  $datos = Join-Path $extraido 'datos'
  $inv = Get-Content -LiteralPath (Join-Path $extraido 'inventario.json') -Raw -Encoding UTF8 | ConvertFrom-Json
  if ($inv.formato -ne $Formato) { throw "Formato de respaldo desconocido: $($inv.formato)" }
  $dif = @(Compare-Manifiesto $datos (Join-Path $extraido 'manifiesto.csv'))
  if ($dif.Count) { throw "El contenido no coincide con el manifiesto ($($dif.Count)): $(($dif | Select-Object -First 5) -join '; ')" }
  Write-Host "Verificado: $($inv.archivos) archivos idénticos al respaldo del $($inv.creado_utc) (NinjaTrader $($inv.version_nt8))."
  if ($SinTokens) { Clear-Tokens (Join-Path $datos 'nt8') }
  if (-not $EnLugar) { $terminado = $true; Write-Host "Ensayo en $extraido. La instalación no se tocó."; return }

  $instalada = Get-VersionNT8
  if ($instalada -ne $inv.version_nt8 -and -not $PermitirOtraVersion) {
    throw "Versión instalada '$instalada', respaldo '$($inv.version_nt8)'. Instalá la misma o usá -PermitirOtraVersion."
  }
  $pares = foreach ($c in $Componentes) {
    if (@($inv.componentes) -notcontains $c) { throw "El respaldo no tiene '$c'. Tiene: $($inv.componentes -join ', ')" }
    $o = Join-Path $datos $c
    if ($c -eq 'nt8') {
      # db se reemplaza por partes para no perder replay si el respaldo no lo trae.
      Get-ChildItem -LiteralPath $o -Force | Where-Object { $_.Name -ne 'db' } |
        ForEach-Object { @{ De = $_.FullName; A = (Join-Path $NT8 $_.Name); Rel = "nt8\$($_.Name)" } }
      Get-ChildItem -LiteralPath (Join-Path $o 'db') -Force |
        ForEach-Object { @{ De = $_.FullName; A = (Join-Path $NT8 "db\$($_.Name)"); Rel = "nt8\db\$($_.Name)" } }
    }
    elseif ($c -eq 'superbot') { @{ De = $o; A = $SuperBot; Rel = $c } }
    else { @{ De = $o; A = (Join-Path $Proyecto $c); Rel = $c } }
  }
  $previo = Join-Path $base "previo_$sello"
  $hechos = New-Object Collections.Generic.List[object]
  try {
    foreach ($p in $pares) {
      $guardado = Join-Path $previo $p.Rel
      $paso = @{ A = $p.A; Guardado = $guardado; Habia = $false; Puesto = $false; De = $p.De }
      $hechos.Add($paso)
      New-Item -ItemType Directory -Path (Split-Path $guardado -Parent), (Split-Path $p.A -Parent) -Force | Out-Null
      if (Test-Path -LiteralPath $p.A) { Move-Item -LiteralPath $p.A -Destination $guardado; $paso.Habia = $true }
      Move-Item -LiteralPath $p.De -Destination $p.A
      $paso.Puesto = $true
    }
  } catch {
    Write-Warning "Falló la restauración, vuelvo atrás: $_"
    for ($i = $hechos.Count - 1; $i -ge 0; $i--) {
      $h = $hechos[$i]
      if ($h.Puesto) { Move-Item -LiteralPath $h.A -Destination $h.De }
      if ($h.Habia) { Move-Item -LiteralPath $h.Guardado -Destination $h.A }
    }
    throw
  }
  Write-Host "Restaurado: $($Componentes -join ', '). Lo anterior quedó en $previo"
  Write-Host 'Antes de conectar: tildar "Modo de simulación global", revisar cuentas simuladas, estrategias y parámetros.'
} finally {
  # Un ensayo fallido también se borra: lo extraído trae tokens en claro.
  if (-not $terminado -and (Test-Path -LiteralPath $extraido)) { Remove-Item -LiteralPath $extraido -Recurse -Force }
}
