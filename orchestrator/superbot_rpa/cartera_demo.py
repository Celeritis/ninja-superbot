"""Cartera demo: las cinco estrategias que se cargan y se encienden. ADR 0018, excepción."""

import sys
from collections.abc import Mapping
from dataclasses import dataclass
from datetime import UTC, datetime, time, timedelta, timezone
from enum import StrEnum
from pathlib import Path

from .corridas import HORARIO, Ajuste, Editor

CARPETA_DEMO = Path(r"C:\NiSuperbotRPA\work\cartera-demo")
_VENCIMIENTO = ("03-27", "MAR27")
_P = "PropertyGridEditor"  # en este diálogo los identificadores no llevan el «PDEX_» del Analizador

# Autorización de René: una sola vez, desde el domingo 03/01/2027 a las 20:00 de Argentina.
DESDE = datetime(2027, 1, 3, 23, 0, tzinfo=UTC)
HASTA = datetime(2027, 1, 8, 21, 0, tzinfo=UTC)
_ET_ENERO = timezone(
    timedelta(hours=-5)
)  # la VM no tiene tzdata y la ventana cae entera en horario de invierno


class Estrategia(StrEnum):
    RUIDO_MNQ = "CarteraRuidoDia_MNQ"
    RUPTURA_MNQ = "CarteraRuptura_MNQ"
    CAIDAS_MNQ = "CarteraCaidas_MNQ"
    CAIDAS_MES = "CarteraCaidas_MES"
    CAIDAS_MYM = "CarteraCaidas_MYM"


@dataclass(frozen=True)
class Carga:
    estrategia: str
    simbolo: str
    contratos: int
    cuenta: str
    dias: int
    bolsa: str | None = None

    @property
    def instrumento(self) -> str:
        return f"{self.simbolo} {_VENCIMIENTO[0]}"

    def es_instrumento(self, texto: str) -> bool:
        return texto.strip().upper() in {f"{self.simbolo} {v}" for v in _VENCIMIENTO}

    @property
    def ajustes(self) -> tuple[Ajuste, ...]:
        """Se escriben si hace falta."""
        propios = (
            Ajuste(f"CarteraBase{_P}Contratos", Editor.TEXTO, str(self.contratos)),
            Ajuste(f"CarteraBase{_P}CarpetaRegistro", Editor.TEXTO, str(CARPETA_DEMO)),
            Ajuste(f"BarsPeriod{_P}PDEX_MarketDataType", Editor.LISTA, "Last"),
            Ajuste("PART_editor", Editor.LISTA, "Minuto"),
            Ajuste(f"BarsPeriod{_P}PDEX_Value", Editor.TEXTO, "1"),
            Ajuste(f"StrategyBase{_P}DaysToLoad", Editor.TEXTO, str(self.dias)),
            Ajuste(f"StrategyBase{_P}TradingHoursInstance", Editor.LISTA, HORARIO),
            Ajuste(f"StrategyBase{_P}Account", Editor.LISTA, self.cuenta),
        )
        if self.bolsa is None:
            return propios
        return (*propios, Ajuste(f"CarteraCaidas{_P}Bolsa", Editor.LISTA, self.bolsa))

    @property
    def exigidos(self) -> tuple[Ajuste, ...]:
        """Valores que trae la estrategia. Si difieren no se corrigen: algo no es lo que se espera."""
        return (
            Ajuste(f"NinjaScriptBase{_P}Name", Editor.TEXTO, self.estrategia),
            Ajuste(f"StrategyBase{_P}BarsRequiredToTrade", Editor.TEXTO, "0"),
            Ajuste(f"StrategyBase{_P}EntriesPerDirection", Editor.TEXTO, "1"),
            Ajuste(f"StrategyBase{_P}IsExitOnSessionCloseStrategy", Editor.CASILLA, "Off"),
        )


CARTERA: Mapping[Estrategia, Carga] = {
    Estrategia.RUIDO_MNQ: Carga("CarteraRuidoDia", "MNQ", 4, "SimCartera2", 80),
    Estrategia.RUPTURA_MNQ: Carga("CarteraRuptura", "MNQ", 7, "SimCartera1", 200),
    Estrategia.CAIDAS_MNQ: Carga("CarteraCaidas", "MNQ", 3, "SimCartera3", 420, "NewYork"),
    Estrategia.CAIDAS_MES: Carga("CarteraCaidas", "MES", 4, "SimCartera3", 420, "NewYork"),
    Estrategia.CAIDAS_MYM: Carga("CarteraCaidas", "MYM", 6, "SimCartera3", 420, "NewYork"),
}
# En este orden. MES y MYM van al final: solo se suman si la rueda que les faltaba pasó el control.
ENCENDIDO = (
    Estrategia.RUIDO_MNQ,
    Estrategia.RUPTURA_MNQ,
    Estrategia.CAIDAS_MNQ,
    Estrategia.CAIDAS_MES,
    Estrategia.CAIDAS_MYM,
)
MINIMO_ENCENDIDO = 3


def por_que_no_ahora(utc: datetime, todo_el_plan: bool = False) -> str | None:
    """Fuera de la ventana autorizada, con el mercado cerrado o por cerrar."""
    if not DESDE <= utc < HASTA:
        return (
            "fuera de la autorización: del domingo 03/01/2027 20:00 al viernes 08/01/2027 18:00 de Argentina"
        )
    # CME cierra de 17 a 18 ET. Las cinco llevan unas dos horas: el plan no empieza si no entra entero.
    if time(12 if todo_el_plan else 16, 0) <= utc.astimezone(_ET_ENERO).time() < time(18, 0):
        return "el mercado está cerrado o por cerrar: se enciende desde las 20:00 de Argentina"
    return None


@dataclass(frozen=True)
class Fila:
    """Renglón de la pestaña Estrategias. `cual` es None si no es de la cartera demo."""

    cual: Estrategia | None
    cuenta_correcta: bool
    activa: bool


def reconocer(celdas: Mapping[str, str], activa: bool) -> Fila:
    valores = {v.strip() for v in celdas.values()}
    halladas = [
        c
        for c, carga in CARTERA.items()
        if carga.estrategia in valores and any(carga.es_instrumento(v) for v in valores)
    ]
    if len(halladas) != 1:
        return Fila(None, False, activa)
    cuentas = valores & {c.cuenta for c in CARTERA.values()}
    return Fila(halladas[0], cuentas == {CARTERA[halladas[0]].cuenta}, activa)


def leer_compartido(ruta: Path) -> bytes:
    """Sin permiso de borrado compartido, NinjaTrader no puede reemplazar el archivo mientras se lee."""
    if sys.platform != "win32":
        return ruta.read_bytes()
    import pywintypes
    import win32con
    import win32file

    compartir = win32con.FILE_SHARE_READ | win32con.FILE_SHARE_WRITE | win32con.FILE_SHARE_DELETE
    try:
        h = win32file.CreateFile(
            str(ruta), win32con.GENERIC_READ, compartir, None, win32con.OPEN_EXISTING, 0, None
        )
        try:
            _, datos = win32file.ReadFile(h, win32file.GetFileSize(h))
        finally:
            h.Close()
    except pywintypes.error as e:
        raise OSError(f"no se pudo leer {ruta.name}: {e.strerror}") from e
    return bytes(datos)


class RegistroDemo:
    """Archivos que escribe cada estrategia. Solo lectura."""

    def __init__(self, carpeta: Path) -> None:
        self._carpeta = carpeta

    def _eventos(self, cual: Estrategia) -> list[str]:
        ruta = self._carpeta / f"eventos_{cual}.csv"
        if not ruta.exists():
            return []
        # La última línea puede estar a medio escribir.
        completo, _, _ = leer_compartido(ruta).rpartition(b"\n")
        return completo.decode("utf-8-sig").splitlines()

    def cantidad(self, cual: Estrategia) -> int:
        return len(self._eventos(cual))

    def desde(self, cual: Estrategia, posicion: int) -> list[str]:
        return [linea.strip().partition(",")[2] for linea in self._eventos(cual)[posicion:]]

    def estado(self, cual: Estrategia) -> dict[str, str]:
        ruta = self._carpeta / f"estado_{cual}.txt"
        if not ruta.exists():
            return {}
        try:
            texto = leer_compartido(ruta).decode("utf-8-sig")
        except OSError:  # la estrategia lo reemplaza entero cada minuto
            return {}
        pares = (linea.partition("=") for linea in texto.splitlines())
        return {k.strip(): v.strip() for k, _, v in pares}


def escrito(estado: Mapping[str, str]) -> float:
    """Hora del último estado, en segundos; 0 si todavía no hay."""
    texto = estado.get("escrito")
    if not texto:
        return 0.0
    hora = datetime.fromisoformat(texto)
    if hora.tzinfo is None:
        raise ValueError(f"el estado no dice la zona horaria: {texto}")
    return hora.timestamp()
