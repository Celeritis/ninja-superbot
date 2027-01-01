# Funciones compartidas por Respaldar.ps1 y Restaurar.ps1. Windows PowerShell 5.1.
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$script:CredencialClave = 'superbot/backup-nt8'
$script:Formato = 1

if (-not ('SuperBot.Credencial' -as [type])) {
  Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
namespace SuperBot {
  public static class Credencial {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CREDENTIAL {
      public uint Flags; public uint Type; public string TargetName; public string Comment;
      public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
      public uint CredentialBlobSize; public IntPtr CredentialBlob; public uint Persist;
      public uint AttributeCount; public IntPtr Attributes; public string TargetAlias; public string UserName;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredReadW(string target, uint type, uint flags, out IntPtr cred);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWriteW(ref CREDENTIAL cred, uint flags);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr cred);

    public static byte[] Leer(string target) {
      IntPtr p;
      if (!CredReadW(target, 1, 0, out p)) {
        int e = Marshal.GetLastWin32Error();
        if (e == 1168) return null;
        throw new Win32Exception(e);
      }
      try {
        var c = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL));
        var b = new byte[c.CredentialBlobSize];
        if (b.Length > 0) Marshal.Copy(c.CredentialBlob, b, 0, b.Length);
        return b;
      } finally { CredFree(p); }
    }
    public static void Guardar(string target, string usuario, string secreto) {
      var b = Encoding.Unicode.GetBytes(secreto);
      IntPtr p = Marshal.AllocHGlobal(b.Length);
      try {
        Marshal.Copy(b, 0, p, b.Length);
        var c = new CREDENTIAL { Type = 1, TargetName = target, UserName = usuario, Persist = 2,
          CredentialBlob = p, CredentialBlobSize = (uint)b.Length };
        if (!CredWriteW(ref c, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
      } finally {
        for (int i = 0; i < b.Length; i++) Marshal.WriteByte(p, i, 0);
        Marshal.FreeHGlobal(p);
      }
    }
  }
}
'@
}

function ConvertFrom-Segura([Security.SecureString]$Valor) {
  (New-Object Net.NetworkCredential('', $Valor)).Password
}

function Assert-Clave([string]$Clave) {
  # Solo ASCII imprimible: 7-Zip la recibe por stdin y así no depende de la página de códigos.
  if ($Clave -cnotmatch '^[\x21-\x7E]{16,}$') {
    throw 'La clave debe tener 16 caracteres o más, sin espacios, acentos ni eñes.'
  }
}

function Get-Clave([Security.SecureString]$Clave) {
  if ($Clave) { $texto = ConvertFrom-Segura $Clave }
  else {
    $b = [SuperBot.Credencial]::Leer($script:CredencialClave)
    if ($null -eq $b) { throw "Falta la clave. Ejecutá: Respaldar.ps1 -ConfigurarClave" }
    $texto = [Text.Encoding]::Unicode.GetString($b)
  }
  Assert-Clave $texto
  $texto
}

function Resolve-7Zip([string]$Ruta) {
  $candidatas = @($Ruta, (Join-Path $env:ProgramFiles '7-Zip\7z.exe')) | Where-Object { $_ }
  foreach ($c in $candidatas) { if (Test-Path -LiteralPath $c) { return (Resolve-Path -LiteralPath $c).Path } }
  throw 'No se encontró 7-Zip (7z.exe). Instalalo desde https://www.7-zip.org o pasá -Ruta7z.'
}

# La clave va por stdin: por argumento quedaría visible en la lista de procesos.
function Invoke-7Zip([string]$Exe, [string]$Argumentos, [string]$Clave, [int]$Veces = 1) {
  $psi = New-Object Diagnostics.ProcessStartInfo
  $psi.FileName = $Exe
  $psi.Arguments = $Argumentos
  $psi.UseShellExecute = $false
  $psi.CreateNoWindow = $true
  $psi.RedirectStandardInput = $true
  $psi.RedirectStandardOutput = $true
  $psi.RedirectStandardError = $true
  $p = [Diagnostics.Process]::Start($psi)
  $sal = $p.StandardOutput.ReadToEndAsync()
  $err = $p.StandardError.ReadToEndAsync()
  $bytes = [Text.Encoding]::ASCII.GetBytes(("$Clave`n" * $Veces))
  try {
    $p.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
    $p.StandardInput.BaseStream.Flush()
  } catch [IO.IOException] { Write-Verbose '7-Zip cerró la entrada antes de tiempo.' }
  $p.StandardInput.Close()
  $p.WaitForExit()
  if ($p.ExitCode -ne 0) {
    throw "7-Zip terminó con código $($p.ExitCode): $(($err.Result + $sal.Result).Trim())"
  }
}

function Invoke-Robocopy([string]$Origen, [string]$Destino, [string[]]$ExcluirRutas = @(), [string[]]$ExcluirNombres = @()) {
  $a = @($Origen, $Destino, '/E', '/COPY:DAT', '/DCOPY:DAT', '/XJ', '/R:1', '/W:1', '/NP', '/NFL', '/NDL', '/NJH', '/NJS')
  $xd = @($ExcluirRutas) + @($ExcluirNombres) | Where-Object { $_ }
  if ($xd) { $a += '/XD'; $a += $xd }
  $sal = & robocopy.exe @a
  if ($LASTEXITCODE -ge 8) { throw "robocopy falló ($LASTEXITCODE) en ${Origen}: $($sal -join ' ')" }
  $global:LASTEXITCODE = 0
}

function Get-Archivos([string]$Raiz) {
  $base = (Resolve-Path -LiteralPath $Raiz).Path.TrimEnd('\')
  foreach ($f in [IO.Directory]::EnumerateFiles($base, '*', 'AllDirectories')) {
    [pscustomobject]@{ Ruta = $f; Relativa = $f.Substring($base.Length + 1) }
  }
}

function New-Manifiesto([string]$Datos, [string]$Salida) {
  $filas = foreach ($a in Get-Archivos $Datos) {
    [pscustomobject]@{
      ruta   = $a.Relativa
      bytes  = (New-Object IO.FileInfo($a.Ruta)).Length
      sha256 = (Get-FileHash -LiteralPath $a.Ruta -Algorithm SHA256).Hash
    }
  }
  $filas | Export-Csv -LiteralPath $Salida -NoTypeInformation -Encoding UTF8
  @($filas)
}

# Devuelve las diferencias; una lista vacía significa copia idéntica.
function Compare-Manifiesto([string]$Datos, [string]$Manifiesto) {
  $esperado = @{}
  foreach ($f in Import-Csv -LiteralPath $Manifiesto -Encoding UTF8) { $esperado[$f.ruta] = $f.sha256 }
  if ($esperado.Count -eq 0) { throw 'El manifiesto está vacío.' }
  foreach ($a in Get-Archivos $Datos) {
    if (-not $esperado.ContainsKey($a.Relativa)) { "sobra: $($a.Relativa)"; continue }
    if ((Get-FileHash -LiteralPath $a.Ruta -Algorithm SHA256).Hash -ne $esperado[$a.Relativa]) { "distinto: $($a.Relativa)" }
    $esperado.Remove($a.Relativa)
  }
  foreach ($r in $esperado.Keys) { "falta: $r" }
}

# Move-Item mueve una carpeta por partes si algo está bloqueado y deja mezcla.
# Estas llamadas son todo o nada dentro del mismo volumen.
function Move-Entero([string]$De, [string]$A) {
  if ([IO.Directory]::Exists($De)) { [IO.Directory]::Move($De, $A) } else { [IO.File]::Move($De, $A) }
}

# 7-Zip no conoce la ubicación actual de PowerShell: las rutas se pasan siempre absolutas.
function Resolve-Absoluta([string]$Ruta) {
  $r = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Ruta).TrimEnd('\')
  if ($r -match '^[A-Za-z]:$') { throw "No puede ser la raíz de una unidad: $Ruta" }
  $r
}

# Lo que se extrae trae tokens en claro: solo el usuario actual, SYSTEM y Administradores.
function New-CarpetaPrivada([string]$Ruta, [switch]$PuedeExistir) {
  if ((Test-Path -LiteralPath $Ruta) -and -not $PuedeExistir) { throw "Ya existe: $Ruta" }
  New-Item -ItemType Directory -Path $Ruta -Force | Out-Null
  $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
  & icacls.exe $Ruta /inheritance:r /grant:r "*${sid}:(OI)(CI)F" '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' /Q | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "No se pudo restringir el acceso a $Ruta" }
}

function Get-VersionNT8 {
  $exe = Join-Path $env:ProgramFiles 'NinjaTrader 8\bin\NinjaTrader.exe'
  if (Test-Path -LiteralPath $exe) { (Get-Item -LiteralPath $exe).VersionInfo.FileVersion }
}

function Get-CarpetaNT8 { Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'NinjaTrader 8' }
