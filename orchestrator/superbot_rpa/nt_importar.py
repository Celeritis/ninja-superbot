"""Importar velas desde Herramientas > Historial de datos. Identificadores de NT8 8.1.9.3."""

import re
import time
from collections.abc import Callable
from pathlib import Path
from typing import Any

from .nt_altas import GuiAltas
from .nt_control import CambioInesperado, ErrorGui, Menu

_P = "HistoricalDataWindowImport"
# La lista expone el nombre interno. Este es el de fin de barra; el de inicio correría las velas un minuto.
_FORMATO = re.compile(r"^NinjaTrader\.NinjaScript\.ImportTypes\.TextImportType$")
_TIPO = re.compile(r"^(Last|Último)$")
# Medido el 01/01/2027. Nombre exacto: «UTC-11», «UTC-02» y «UTC+12» también están en la lista.
_UTC = "UTC"
_LISTAS = {"FormatSelector": _FORMATO, "DataTypeSelector": _TIPO}
# Textos en español de NinjaTrader 8.1.9.3; falta ver si salen en una ventana.
_IMPORTADO = re.compile(r"^\d[\d.,]* registros? de datos .*importad[oa]s? con éxito\.?$", re.I)
_ZONA = "TimeZoneSelector"


def la_unica(opciones: list[str], buscada: re.Pattern[str]) -> str:
    halladas = [o for o in opciones if buscada.search(o)]
    if len(halladas) != 1:
        raise ErrorGui(f"se esperaba una opción {buscada.pattern} y hay {len(halladas)} en {opciones}")
    return halladas[0]


class GuiImportar(GuiAltas):
    def importar(self, archivo: Path, anotar: Callable[[str], None], por_aceptar: Callable[[], None]) -> None:
        """Ajusta la importación, la relee y elige el archivo. Si algo no coincide, cierra sin importar."""
        aceptado = False

        def aceptar() -> None:
            nonlocal aceptado
            por_aceptar()
            aceptado = True

        if not self._abierta("HistoricalDataWindow"):
            self.elegir(Menu.HERRAMIENTAS, "Historial de datos")
        ventana = self._reintentar(self._ventana_historial, 20.0)
        try:
            time.sleep(2.0)
            panel = self._uno(ventana, automation_id=f"{_P}Expander")
            if not panel.is_expanded():
                panel.expand()
                time.sleep(1.0)
            # Todas antes de elegir: si una no coincide, la bitácora ya dice qué ofrecen las demás.
            opciones = {lista: self._opciones(ventana, lista) for lista in (*_LISTAS, _ZONA)}
            anotar(f"opciones: {opciones}")
            elegidas = {lista: la_unica(opciones[lista], patron) for lista, patron in _LISTAS.items()}
            elegidas[_ZONA] = _UTC
            for lista, valor in elegidas.items():
                combo = self._uno(ventana, automation_id=f"{_P}{lista}")
                if self._elegido(combo) != valor:
                    combo.set_focus()
                    self._elegir_en_lista(combo, valor)
                    time.sleep(0.5)
            for opcion in ("GenerateMinuteBarsOption", "GenerateDayBarsOption"):
                casilla = self._uno(ventana, automation_id=f"{_P}{opcion}")
                if casilla.iface_toggle.CurrentToggleState != 0:
                    casilla.iface_toggle.Toggle()
                    time.sleep(0.3)
            # Elegir una lista puede cambiar las otras: se relee todo junto.
            for lista, valor in elegidas.items():
                actual = self._elegido(self._uno(ventana, automation_id=f"{_P}{lista}"))
                if actual != valor:
                    raise ErrorGui(f"{lista} quedó en «{actual}» (va «{valor}»)")
            for opcion in ("GenerateMinuteBarsOption", "GenerateDayBarsOption"):
                if self._uno(ventana, automation_id=f"{_P}{opcion}").iface_toggle.CurrentToggleState != 0:
                    raise ErrorGui(f"{opcion} quedó marcada")
            anotar(f"configuración verificada: {elegidas}, sin generar barras")
            previas = set(self.ventanas())
            self._uno(ventana, automation_id=f"{_P}Button", control_type="Button").invoke()
            selector = self._reintentar(lambda: self._nueva(previas), 15.0)
            self._elegir_archivo(selector, archivo, aceptar)
        except Exception as e:
            anotar(f"no se completó: {type(e).__name__}: {e}")
            # Después de aceptar, la ventana queda abierta: cerrarla podría cortar la importación.
            if not aceptado:
                try:
                    self._volcar(ventana, "historial", anotar)
                    self.cerrar_historial()
                except Exception as otro:  # noqa: BLE001 - no debe tapar el motivo original
                    anotar(f"además, no se pudo cerrar Historial de datos: {type(otro).__name__}: {otro}")
            raise

    def _ventana_historial(self) -> Any:
        return self._ventana("HistoricalDataWindow")

    def aceptar_importado(self, antes: set[int], anotar: Callable[[str], None]) -> None:
        historial = int(self._ventana_historial().handle)
        self._aceptar_aviso(antes | {historial}, _IMPORTADO, anotar)

    def cerrar_historial(self) -> None:
        boton = self._uno(self._ventana_historial(), automation_id="NTWindowButtonClose")
        boton.invoke()
        time.sleep(1.0)

    def _opciones(self, ventana: Any, lista: str) -> list[str]:
        combo = self._uno(ventana, automation_id=f"{_P}{lista}")
        combo.expand()
        try:
            time.sleep(0.5)
            return [str(o.element_info.name).strip() for o in combo.descendants(control_type="ListItem")]
        finally:
            combo.collapse()

    def _elegir_archivo(self, selector: Any, archivo: Path, por_aceptar: Callable[[], None]) -> None:
        """Diálogo común de Windows: 1148 es el nombre, 1 es Abrir y 2 es Cancelar."""
        if selector.element_info.class_name != "#32770":
            raise CambioInesperado("el botón Importar abrió una ventana que no es el selector de archivos")
        try:
            nombre = self._uno(selector, automation_id="1148", control_type="Edit")
            self._escribir(nombre, str(archivo))
            if self._valor(nombre) != str(archivo):
                raise ErrorGui(f"el nombre de archivo quedó «{self._valor(nombre)}»")
            botones = [
                d
                for d in selector.descendants()
                if d.element_info.automation_id == "1"
                and d.element_info.control_type in ("Button", "SplitButton")
            ]
            if len(botones) != 1:
                raise ErrorGui(f"se esperaba un botón Abrir y hay {len(botones)}")
            por_aceptar()
        except Exception:
            self._uno(selector, automation_id="2", control_type="Button").invoke()
            time.sleep(1.0)
            raise
        try:
            botones[0].invoke()
        except Exception as e:  # noqa: BLE001 - pudo importarse igual
            raise CambioInesperado(f"no se sabe si se importó: {type(e).__name__}") from e
