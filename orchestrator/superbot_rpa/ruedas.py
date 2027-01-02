"""Ruedas que NinjaTrader no tenía y se reconstruyeron con sus propias operaciones. Lista cerrada."""

from collections.abc import Mapping
from dataclasses import dataclass
from enum import StrEnum
from pathlib import Path

ARCHIVOS = Path(r"C:\NiSuperbotRPA\work\nt8-historial\importar")
VELAS = Path.home() / "Documents" / "NinjaTrader 8" / "db" / "minute"
RESPALDOS = Path(r"C:\NiSuperbotRPA\work\respaldos")


class Contrato(StrEnum):
    MES = "MES 03-27"
    MYM = "MYM 03-26"


@dataclass(frozen=True)
class Rueda:
    """El archivo trae los dos días completos: NinjaTrader podría reemplazar el día entero."""

    dias: tuple[str, str]  # el segundo es el que faltaba
    huella: str


RUEDAS: Mapping[Contrato, Rueda] = {
    Contrato.MES: Rueda(
        ("20261217", "20261218"), "0caa6158c621542fbcc842ab414f760eae504ea0909edf4d6be1f13ee6e8b185"
    ),
    Contrato.MYM: Rueda(
        ("20260122", "20260123"), "8fe77c1add8b83771fbd8ad0c93279b7467717d0ebf566d389930aef0cd71aa8"
    ),
}
