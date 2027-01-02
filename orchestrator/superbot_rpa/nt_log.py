"""Lectura de los registros de NinjaTrader y del AddOn HistorialDescarga (solo lectura)."""

import re
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path

_ESTADO = re.compile(
    r"^(?P<ts>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d):\d{3}\|\d+\|\d+\|(?P<con>.+?): "
    r"Primary connection=(?P<pri>[^,]+), Price feed=(?P<pre>.+?)\s*$"
)
_FALLO = re.compile(
    r"^(?P<ts>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d):\d{3}\|\d+\|\d+\|(?P<con>.+?):\s+\(Logon failed\)"
)
_NOMBRE_LOG = re.compile(r"^log\.\d{8}\.\d{5}\.txt$")

CONECTADA = "Connected"
DESCONECTADA = "Disconnected"
FALLO_ACCESO = "Logon failed"


class RegistroIlegible(Exception):
    """No se puede saber el estado de las conexiones."""


@dataclass(frozen=True)
class EventoConexion:
    conexion: str
    primaria: str
    precios: str

    @property
    def conectada(self) -> bool:
        return self.primaria == CONECTADA and self.precios == CONECTADA

    @property
    def desconectada(self) -> bool:
        return self.primaria == DESCONECTADA and self.precios == DESCONECTADA

    @property
    def fallo_acceso(self) -> bool:
        return self.primaria == FALLO_ACCESO


def _texto(ruta: Path) -> str:
    # Solo líneas completas: la última puede estar a medio escribir, incluso a mitad de un carácter.
    crudo = ruta.read_bytes()
    crudo = crudo[: crudo.rfind(b"\n") + 1]
    try:
        return crudo.decode("utf-8-sig")
    except UnicodeDecodeError:
        return crudo.decode("cp1252", errors="replace")


class RegistroNt:
    """Eventos de conexión desde que arrancó el proceso de NinjaTrader (hora local)."""

    def __init__(self, carpeta: Path, desde: datetime) -> None:
        self._carpeta = carpeta
        self._desde = desde.replace(microsecond=0)

    def eventos(self) -> list[EventoConexion]:
        salida: list[EventoConexion] = []
        archivos = sorted(
            p
            for p in self._carpeta.iterdir()
            if _NOMBRE_LOG.match(p.name) and p.stat().st_mtime >= self._desde.timestamp()
        )
        if not archivos:
            raise RegistroIlegible("no encuentro el registro de esta sesión de NinjaTrader")
        for archivo in archivos:
            for linea in _texto(archivo).splitlines():
                estado = _ESTADO.match(linea)
                if estado is None and "Primary connection=" in linea:
                    raise RegistroIlegible("el registro de NinjaTrader tiene un formato desconocido")
                hallado = estado or _FALLO.match(linea)
                if hallado is None or datetime.fromisoformat(hallado["ts"]) < self._desde:
                    continue
                if estado:
                    salida.append(EventoConexion(estado["con"], estado["pri"], estado["pre"]))
                else:
                    salida.append(EventoConexion(hallado["con"], FALLO_ACCESO, FALLO_ACCESO))
        return salida

    def ultimo_por_conexion(self) -> dict[str, EventoConexion]:
        return {e.conexion: e for e in self.eventos() if not e.fallo_acceso}

    def fallo_sin_resolver(self, conexion: str) -> bool:
        """El acceso falló y esa conexión no volvió a conectar en esta sesión de NinjaTrader."""
        fallo = False
        for e in self.eventos():
            if e.conexion == conexion:
                fallo = e.fallo_acceso or (fallo and not e.conectada)
        return fallo


_PROBLEMAS = ("FALLO", "VACIO", "SIN RESPUESTA", "NO EXISTE", "LINEA INVALIDA", "HISTORIA AGOTADA")


@dataclass(frozen=True)
class EstadoDescarga:
    iniciada: bool
    final: str | None
    tramos_ok: int
    problemas: tuple[str, ...]
    rechazo: str | None


class RegistroDescarga:
    """descarga.log: cada línea es `<hora UTC>Z <mensaje>`."""

    def __init__(self, ruta: Path) -> None:
        self._ruta = ruta

    def _mensajes(self) -> list[str]:
        if not self._ruta.exists():
            return []
        return [x.strip().partition(" ")[2] for x in _texto(self._ruta).splitlines() if x.strip()]

    def cantidad(self) -> int:
        return len(self._mensajes())

    def en_curso(self, ahora: float, silencio_max_s: float) -> bool:
        """Hay un INICIO sin final. Si el archivo lleva mucho sin cambios, el AddOn murió (p. ej. F5)."""
        abierta = False
        for m in self._mensajes():
            if m.startswith("INICIO "):
                abierta = True
            elif m == "FIN" or m.startswith("DETENIDO"):
                abierta = False
        return abierta and ahora - self._ruta.stat().st_mtime < silencio_max_s

    def desde(self, posicion: int, pedido: str) -> EstadoDescarga:
        iniciada, final, ok, problemas, rechazo = False, None, 0, [], None
        for m in self._mensajes()[posicion:]:
            if m.startswith(f"INICIO {pedido} "):
                iniciada = True
            elif m.startswith(("Ya hay una descarga en curso", "Todavia no existe")):
                rechazo = m
            elif iniciada and (m == "FIN" or m.startswith("DETENIDO")):
                final = m
                break
            elif m.startswith("OK "):
                ok += 1
            elif any(p in m for p in _PROBLEMAS):
                problemas.append(m)
        return EstadoDescarga(iniciada, final, ok, tuple(problemas), rechazo)


class RegistroAnalizador:
    """Carpeta strategyanalyzerlogs: un .cs nuevo al arrancar un backtest y un .xml nuevo al terminar.

    Medido en NT8 8.1.9.3. Solo se miran nombre y fecha: el .xml trae resultados y no se abre.
    """

    def __init__(self, carpeta: Path) -> None:
        self._carpeta = carpeta

    def foto(self, extension: str) -> dict[str, int]:
        return {p.name: p.stat().st_mtime_ns for p in self._carpeta.glob(f"*.{extension}")}

    def hay_nuevo(self, extension: str, antes: dict[str, int]) -> bool:
        return any(antes.get(n) != fecha for n, fecha in self.foto(extension).items())

    def corriendo(self, ahora: float, limite_s: float) -> bool:
        """El último arranque no tiene final. Pasado el límite se lo da por cancelado."""
        arranque = max(self.foto("cs").values(), default=0)
        final = max(self.foto("xml").values(), default=0)
        return arranque > final and ahora - arranque / 1e9 < limite_s
