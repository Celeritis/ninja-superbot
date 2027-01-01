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
  if ($nodos.Count -eq 0) { throw 'Config.xml no tiene el bloque CachedConnectionTokens: no puedo asegurar que quede sin sesión.' }
  foreach ($n in $nodos) { foreach ($h in @($n.ChildNodes)) { [void]$n.RemoveChild($h) } }
  $x.Save($ruta)
  $x.Load($ruta)
  if ($x.SelectNodes("//*[local-name()='CachedConnectionTokens']/*").Count) { throw 'Quedaron tokens en Config.xml.' }
  Write-Host "Tokens de sesión quitados ($($nodos.Count) bloque)."
}

function Assert-Cerrado {
  # Con -NT8 en otra carpeta se puede ensayar el reemplazo completo sin cerrar NinjaTrader.
  $esLaReal = $NT8 -eq (Resolve-Absoluta (Get-CarpetaNT8))
  if ($esLaReal -and (Get-Process -Name NinjaTrader -ErrorAction SilentlyContinue)) { throw 'NinjaTrader está abierto. Cerralo sin posiciones abiertas y repetí.' }
  if (($Componentes -contains 'superbot' -or $Componentes -contains 'todo') -and (Get-Process -Name superbot-core -ErrorAction SilentlyContinue)) { throw 'superbot-core está en marcha. Detenelo antes de restaurar superbot.' }
}

# Al mover dentro del volumen se conservan los permisos de origen: se vuelve a los heredados del destino.
function Reset-Permisos([string]$Ruta, [string]$Anterior, [string]$Componente) {
  & icacls.exe $Ruta /reset /T /L /Q | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "No se pudieron reponer los permisos de $Ruta" }
  if ($Componente -ne 'superbot') { return }
  foreach ($sub in '', 'bus') {
    $viejo = Join-Path $Anterior $sub
    $nuevo = Join-Path $Ruta $sub
    if ((Test-Path -LiteralPath $viejo) -and (Test-Path -LiteralPath $nuevo)) { Set-Acl -LiteralPath $nuevo -AclObject (Get-Acl -LiteralPath $viejo) }
    else { Write-Warning "Recreá a mano los permisos de $nuevo (docs/03 §5)." }
  }
}

$Archivo = (Resolve-Path -LiteralPath $Archivo).Path
$exe7z = Resolve-7Zip $Ruta7z
if (-not $NT8) { $NT8 = Get-CarpetaNT8 }
$NT8 = Resolve-Absoluta $NT8
$Proyecto = Resolve-Absoluta $Proyecto
$SuperBot = Resolve-Absoluta $SuperBot
if (-not $EnLugar) { $Carpeta = Resolve-Absoluta $Carpeta }
if ($EnLugar) {
  $Componentes = @($Componentes | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
  Assert-Cerrado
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
$reversionIncompleta = $false
New-CarpetaPrivada $extraido -PuedeExistir:(-not $EnLugar)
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
  if (-not $EnLugar) { $terminado = $true; Write-Host "Ensayo en $extraido. La instalación no se tocó."; Write-Warning "Contiene tokens en claro: borrá la carpeta al terminar."; return }

  $instalada = Get-VersionNT8
  if ($instalada -ne $inv.version_nt8 -and -not $PermitirOtraVersion) {
    throw "Versión instalada '$instalada', respaldo '$($inv.version_nt8)'. Instalá la misma o usá -PermitirOtraVersion."
  }
  if ($Componentes -contains 'todo') { $Componentes = @($inv.componentes) }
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
  if ($Componentes -contains 'nt8') {
    # Un journal viejo se aplicaría sobre la base restaurada y la dañaría.
    $pares = @($pares) + @('-wal', '-shm', '-journal' | ForEach-Object { "db\NinjaTrader.sqlite$_" } |
        Where-Object { -not (Test-Path -LiteralPath (Join-Path $datos "nt8\$_")) } |
        ForEach-Object { @{ De = $null; A = (Join-Path $NT8 $_); Rel = "nt8\$_" } })
  }
  Assert-Cerrado
  $previo = Join-Path $base "previo_$sello"
  New-CarpetaPrivada $previo
  $hechos = New-Object Collections.Generic.List[object]
  $completo = $false
  try {
    foreach ($p in $pares) {
      $guardado = Join-Path $previo $p.Rel
      $paso = @{ A = $p.A; Guardado = $guardado; De = $p.De; Habia = (Test-Path -LiteralPath $p.A) }
      $hechos.Add($paso)
      New-Item -ItemType Directory -Path (Split-Path $guardado -Parent), (Split-Path $p.A -Parent) -Force | Out-Null
      if ($paso.Habia) { Move-Entero $p.A $guardado }
      if ($p.De) {
        Move-Entero $p.De $p.A
        Reset-Permisos $p.A $guardado $p.Rel
      }
    }
    $completo = $true
  } finally {
    # En finally, no en catch: Ctrl+C también tiene que volver atrás.
    if (-not $completo) {
      Write-Warning 'Restauración interrumpida: vuelvo atrás.'
      for ($i = $hechos.Count - 1; $i -ge 0; $i--) {
        $h = $hechos[$i]
        try {
          # Se decide por lo que hay en disco: el corte pudo caer entre dos movimientos.
          if ($h.De -and -not (Test-Path -LiteralPath $h.De) -and (Test-Path -LiteralPath $h.A)) { Move-Entero $h.A $h.De }
          if ($h.Habia -and (Test-Path -LiteralPath $h.Guardado)) { Move-Entero $h.Guardado $h.A }
        } catch {
          $reversionIncompleta = $true
          Write-Warning "Sin revertir: $($h.A). Lo anterior está en $($h.Guardado). $_"
        }
      }
    }
  }
  Write-Host "Restaurado: $($Componentes -join ', '). Lo anterior quedó en $previo"
  Write-Warning "$previo contiene tokens en claro: borrala cuando confirmes que NinjaTrader anda bien."
  Write-Host 'Antes de conectar: tildar "Modo de simulación global", revisar cuentas simuladas, estrategias y parámetros.'
} finally {
  # Un ensayo fallido también se borra: lo extraído trae tokens en claro.
  if (-not $terminado -and -not $reversionIncompleta -and (Test-Path -LiteralPath $extraido)) { Remove-Item -LiteralPath $extraido -Recurse -Force }
}
