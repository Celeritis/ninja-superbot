"""Importar velas desde Herramientas > Historial de datos. Identificadores de NT8 8.1.9.3."""

import re
import time
from collections.abc import Callable
from pathlib import Path
from typing import Any

from .nt_altas import GuiAltas
from .nt_control import CambioInesperado, ErrorGui, Menu

_P = "HistoricalDataWindowImport"
# Nunca el de inicio de barra: correría todas las velas un minuto.
_FORMATO = re.compile(r"^NinjaTrader \(fin de la barra de sellos de tiempo\)$")
_TIPO = re.compile(r"^(Last|Último)$")
_UTC = re.compile(r"^\(UTC\) .*universal|^UTC$", re.I)
_LISTAS = {"FormatSelector": _FORMATO, "DataTypeSelector": _TIPO, "TimeZoneSelector": _UTC}


def la_unica(opciones: list[str], buscada: re.Pattern[str]) -> str:
    halladas = [o for o in opciones if buscada.search(o)]
    if len(halladas) != 1:
        raise ErrorGui(f"se esperaba una opción {buscada.pattern} y hay {len(halladas)} en {opciones}")
    return halladas[0]


class GuiImportar(GuiAltas):
    def importar(self, archivo: Path, anotar: Callable[[str], None], por_aceptar: Callable[[], None]) -> None:
        """Ajusta la importación, la relee y elige el archivo. Si algo no coincide, cierra sin importar."""
        antes = set(self.ventanas())
        self.elegir(Menu.HERRAMIENTAS, "Historial de datos")
        self._reintentar(lambda: self._nueva(antes), 20.0)
        ventana = self._ventana_historial()
        time.sleep(2.0)
        aceptado = False
        try:
            panel = self._uno(ventana, automation_id=f"{_P}Expander")
            if not panel.is_expanded():
                panel.expand()
                time.sleep(1.0)
            elegidas = {lista: self._elegir(ventana, lista, patron) for lista, patron in _LISTAS.items()}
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
            aceptado = self._elegir_archivo(selector, archivo, por_aceptar)
        except Exception as e:
            anotar(f"no se completó: {type(e).__name__}: {e}")
            if not aceptado and not isinstance(e, CambioInesperado):
                self._volcar(ventana, "historial", anotar)
            raise
        finally:
            # Con la importación en marcha la ventana queda abierta: la cierra `cerrar_historial`.
            if not aceptado:
                self.cerrar_historial()

    def _ventana_historial(self) -> Any:
        return self._ventana("HistoricalDataWindow")

    def cerrar_historial(self) -> None:
        boton = self._uno(self._ventana_historial(), automation_id="NTWindowButtonClose")
        boton.invoke()
        time.sleep(1.0)

    def _elegir(self, ventana: Any, lista: str, patron: re.Pattern[str]) -> str:
        combo = self._uno(ventana, automation_id=f"{_P}{lista}")
        if patron.search(actual := self._elegido(combo)):
            return actual
        combo.expand()
        try:
            time.sleep(0.5)
            opciones = [str(o.element_info.name) for o in combo.descendants(control_type="ListItem")]
        finally:
            combo.collapse()
        valor = la_unica(opciones, patron)
        combo.set_focus()
        self._elegir_en_lista(combo, valor)
        time.sleep(0.5)
        return valor

    def _elegir_archivo(self, selector: Any, archivo: Path, por_aceptar: Callable[[], None]) -> bool:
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
        except BaseException:
            self._uno(selector, automation_id="2", control_type="Button").invoke()
            time.sleep(1.0)
            raise
        por_aceptar()
        try:
            botones[0].invoke()
        except Exception as e:  # noqa: BLE001 - pudo importarse igual
            raise CambioInesperado(f"no se sabe si se importó: {type(e).__name__}") from e
        return True
