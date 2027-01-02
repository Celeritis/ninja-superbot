"""Configuración fija de cada backtest. Fuente: guia-backtests.md y PLAN-FUTUROS.md (criterio sellado)."""

from collections.abc import Mapping
from dataclasses import dataclass, replace
from enum import StrEnum
from pathlib import Path

CARPETA_REGISTRO = r"C:\NiSuperbotRPA\work\cartera-nt8\registro"
# Repeticiones, una por versión del código para demo: deben dar operaciones idénticas a CARPETA_REGISTRO.
REPETICIONES = ("demo", "demo2")
HORARIO = "CME US Index Futures ETH"
COMISION = "NinjaTrader Brokerage Free"
UNION = "UseGlobalSettings/MergeBackAdjusted"
# Primera y última vela que procesa la estrategia (UTC), como exige control.py. NinjaTrader no le entrega
# la última vela guardada (18:15): no llega otra que la cierre.
PRIMERA = {
    "MNQ": "2019-05-05T22:04:00Z",
    "MES": "2019-05-05T22:01:00Z",
    "MYM": "2019-05-05T22:22:00Z",
    "NKD": "2019-05-05T22:01:00Z",
}
ULTIMA = "2025-11-28T18:14:00Z"
_P = "PropertyGridEditorPDEX_"


class Corrida(StrEnum):
    EJEMPLO = "ejemplo"
    C1 = "1"
    C2 = "2"
    C3 = "3"
    C4 = "4"
    C5 = "5"
    C6 = "6"
    D1 = "demo-1"
    D2 = "demo-2"
    D3 = "demo-3"
    D4 = "demo-4"
    D5 = "demo-5"
    D6 = "demo-6"
    E1 = "demo2-1"
    E2 = "demo2-2"
    E3 = "demo2-3"
    E4 = "demo2-4"
    E5 = "demo2-5"
    E6 = "demo2-6"


class Editor(StrEnum):
    TEXTO = "texto"
    LISTA = "lista"
    CASILLA = "casilla"


@dataclass(frozen=True)
class Ajuste:
    auto_id: str
    editor: Editor
    valor: str  # en casillas: "On" u "Off"


@dataclass(frozen=True)
class Configuracion:
    estrategia: str
    carpeta_menu: str | None
    simbolo: str
    vencimiento: tuple[str, ...]
    desde: str
    hasta: str
    limite_s: float
    contratos: int | None = None
    bolsa: str | None = None
    carpeta: str = CARPETA_REGISTRO

    @property
    def instrumento(self) -> str:
        return f"{self.simbolo} {self.vencimiento[0]}"

    def es_instrumento(self, texto: str) -> bool:
        return texto.strip().upper() in {f"{self.simbolo} {v}" for v in self.vencimiento}

    @property
    def es_cartera(self) -> bool:
        return self.contratos is not None

    @property
    def ajustes(self) -> tuple[Ajuste, ...]:
        propios: list[Ajuste] = []
        if self.contratos is not None:
            propios += [
                Ajuste(f"CarteraBase{_P}Contratos", Editor.TEXTO, str(self.contratos)),
                Ajuste(f"CarteraBase{_P}CarpetaRegistro", Editor.TEXTO, self.carpeta),
                Ajuste(f"StrategyBase{_P}BarsRequiredToTrade", Editor.TEXTO, "0"),
                Ajuste(f"StrategyBase{_P}EntriesPerDirection", Editor.TEXTO, "1"),
                Ajuste(f"StrategyBase{_P}EntryHandling", Editor.LISTA, "AllEntries"),
                Ajuste(f"StrategyBase{_P}IsExitOnSessionCloseStrategy", Editor.CASILLA, "Off"),
            ]
        if self.bolsa is not None:
            propios.append(Ajuste(f"CarteraCaidas{_P}Bolsa", Editor.LISTA, self.bolsa))
        return (
            *propios,
            Ajuste(f"BarsPeriod{_P}PDEX_MarketDataType", Editor.LISTA, "Last"),
            Ajuste("PART_editor", Editor.LISTA, "Minuto"),
            Ajuste(f"BarsPeriod{_P}PDEX_Value", Editor.TEXTO, "1"),
            Ajuste(f"NinjaScriptBase{_P}From", Editor.TEXTO, self.desde),
            Ajuste(f"NinjaScriptBase{_P}To", Editor.TEXTO, self.hasta),
            Ajuste(f"StrategyBase{_P}TradingHoursInstance", Editor.LISTA, HORARIO),
            Ajuste(f"StrategyBase{_P}IncludeCommission", Editor.CASILLA, "On"),
            Ajuste(f"StrategyBase{_P}BacktestCommissionTemplate", Editor.LISTA, COMISION),
            Ajuste(f"StrategyBase{_P}OrderFillResolution", Editor.LISTA, "Standard"),
            Ajuste(f"StrategyBase{_P}IsFillLimitOnTouch", Editor.CASILLA, "On"),
            Ajuste(f"StrategyBase{_P}Slippage", Editor.TEXTO, "1"),
        )


_DIC25 = ("12-25", "DEC25", "DIC25")


def _cartera(nombre: str, simbolo: str, contratos: int, bolsa: str | None = None) -> Configuracion:
    return Configuracion(
        nombre, "SuperBot", simbolo, _DIC25, "05/05/2019", "28/11/2025", 3600.0, contratos, bolsa
    )


_ORIGINALES: Mapping[Corrida, Configuracion] = {
    # Mismo tramo que las demás: uno corto puede terminar antes de que se lo vea arrancar.
    Corrida.EJEMPLO: Configuracion(
        "Muestra de Transición de MA", None, "MES", _DIC25, "05/05/2019", "28/11/2025", 3600.0
    ),
    Corrida.C1: _cartera("CarteraRuptura", "MNQ", 7),
    Corrida.C2: _cartera("CarteraRuidoDia", "MNQ", 4),
    Corrida.C3: _cartera("CarteraCaidas", "MNQ", 3, "NewYork"),
    Corrida.C4: _cartera("CarteraCaidas", "MES", 4, "NewYork"),
    Corrida.C5: _cartera("CarteraCaidas", "MYM", 6, "NewYork"),
    Corrida.C6: _cartera("CarteraCaidas", "NKD", 1, "Tokyo"),
}
CORRIDAS: Mapping[Corrida, Configuracion] = {
    **_ORIGINALES,
    **{
        Corrida(f"{version}-{c}"): replace(config, carpeta=f"{CARPETA_REGISTRO}-{version}")
        for version in REPETICIONES
        for c, config in _ORIGINALES.items()
        if config.es_cartera
    },
}


def registros(carpeta: Path, config: Configuracion) -> list[Path]:
    return sorted(carpeta.glob(f"{config.estrategia}_{config.simbolo}_*.csv"))


def diferencias(archivo: Path, config: Configuracion) -> list[str]:
    """Compara el encabezado con lo pedido. Lee SOLO la primera línea: las demás tienen precios."""
    with archivo.open(encoding="utf-8-sig") as f:
        linea = f.readline().strip()
    campos = dict(p.partition("=")[::2] for p in linea.removeprefix("# ").split(";"))
    esperados = {
        "union": UNION,
        "horario": HORARIO,
        "primera": PRIMERA[config.simbolo],
        "ultima": ULTIMA,
        "contratos": str(config.contratos),
        "comision": f"True/{COMISION}",
        "deslizamiento": "1",
        "limiteAlTocar": "True",
        "detalle": f"bolsa {config.bolsa}" if config.bolsa else "",
    }
    malos = [f"{k}={campos.get(k)}" for k, v in esperados.items() if campos.get(k) != v]
    if not config.es_instrumento(campos.get("instrumento", "")):
        malos.append(f"instrumento={campos.get('instrumento')}")
    return malos
