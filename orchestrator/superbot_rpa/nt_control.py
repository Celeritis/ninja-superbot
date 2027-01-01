"""Pantalla de NinjaTrader 8 por UI Automation. Sin coordenadas y con lista cerrada de controles."""

import re
import time
from collections.abc import Callable
from enum import StrEnum
from pathlib import Path
from typing import Any, Protocol


class Menu(StrEnum):
    CONEXIONES = "ControlCenterMenuItemConnections"
    HERRAMIENTAS = "ControlCenterMenuItemTools"


# Únicas entradas que se pueden pulsar.
PERMITIDAS = frozenset(
    {
        (Menu.CONEXIONES, "Simulación"),
        (Menu.CONEXIONES, "Reproducción"),
        (Menu.HERRAMIENTAS, "SuperBot historial: 1 - prueba"),
        (Menu.HERRAMIENTAS, "SuperBot historial: 2 - velas de 1 minuto"),
    }
)
_CELDA_ACTIVADO = re.compile(r"^RecordRow\d+_Activado$")


class ErrorGui(Exception):
    """La pantalla no está como se esperaba."""


class Gui(Protocol):
    def estrategias_activas(self) -> list[bool]: ...

    def elegir(self, menu: Menu, texto: str) -> None: ...

    def desconectar(self, conexion: str) -> None: ...

    def compilar(self) -> None: ...

    def captura(self, destino: Path) -> None: ...


class GuiUia:
    """Implementación con pywinauto. Solo existe en Windows."""

    def __init__(self, pid: int, solo_lectura: bool = False) -> None:
        from pywinauto import Application

        self._solo_lectura = solo_lectura
        self._app: Any = Application(backend="uia").connect(process=pid, timeout=10)

    def _centro(self) -> Any:
        return self._ventana("ControlCenter")

    def _ventana(self, auto_id: str) -> Any:
        halladas = [w for w in self._app.windows() if w.element_info.automation_id == auto_id]
        if len(halladas) != 1:
            raise ErrorGui(f"se esperaba una ventana {auto_id} y hay {len(halladas)}")
        return halladas[0]

    @staticmethod
    def _uno(raiz: Any, **criterio: Any) -> Any:
        tipo = criterio.pop("control_type", None)
        filtro = {"control_type": tipo} if tipo else {}
        halladas = [
            d
            for d in raiz.descendants(**filtro)
            if all(getattr(d.element_info, k) == v for k, v in criterio.items())
        ]
        if len(halladas) != 1:
            raise ErrorGui(f"se esperaba un control {criterio} y hay {len(halladas)}")
        return halladas[0]

    def estrategias_activas(self) -> list[bool]:
        """Lee celda y casilla de cada fila. Nunca toca la casilla. Ante cualquier duda, error."""
        centro = self._centro()
        pestana = self._uno(centro, automation_id="StrategiesGridTabItem")
        if not pestana.is_selected():
            self._exigir_escritura("la pestaña Estrategias no está a la vista")
            pestana.select()
            time.sleep(1.0)
        grilla = self._uno(centro, automation_id="grdStrategies")
        celdas = [
            d
            for d in grilla.descendants()
            if _CELDA_ACTIVADO.match(d.element_info.automation_id or "")
        ]
        casillas = [
            d
            for d in grilla.descendants(control_type="CheckBox")
            if d.element_info.automation_id == "EnableDisableSingleStrategyCommand"
        ]
        if len(celdas) != len(casillas):
            raise ErrorGui(f"la lista de estrategias no cierra: {len(celdas)} y {len(casillas)}")
        valores = [str(c.iface_value.CurrentValue).strip().lower() for c in celdas]
        if any(v not in ("true", "false") for v in valores):
            raise ErrorGui("no se pudo leer si una estrategia está activada")
        # 0 = Off; On e Indeterminate cuentan como activada.
        return [v == "true" or c.get_toggle_state() != 0 for v, c in zip(valores, casillas, strict=True)]

    def _exigir_escritura(self, motivo: str) -> None:
        if self._solo_lectura:
            raise ErrorGui(f"{motivo} (modo revisión: no se toca la pantalla)")

    def elegir(self, menu: Menu, texto: str) -> None:
        self._exigir_escritura("no se pulsa ninguna entrada de menú")
        if (menu, texto) not in PERMITIDAS:
            raise ErrorGui(f"entrada de menú no permitida: {texto}")
        padre = self._uno(self._centro(), automation_id=menu.value, control_type="MenuItem")
        padre.expand()
        try:
            self._reintentar(lambda: self._entrada(padre, texto)).invoke()
        finally:
            self._cerrar(padre)

    def desconectar(self, conexion: str) -> None:
        """Según la versión, se pulsa la conexión o su submenú «Desconectar»: se mira cuál hay."""
        self._exigir_escritura("no se desconecta")
        if (Menu.CONEXIONES, conexion) not in PERMITIDAS:
            raise ErrorGui(f"conexión no permitida: {conexion}")
        padre = self._uno(self._centro(), automation_id=Menu.CONEXIONES.value, control_type="MenuItem")
        padre.expand()
        try:
            entrada = self._reintentar(lambda: self._entrada(padre, conexion))
            if self._tiene_submenu(entrada):
                entrada.expand()
                entrada = self._reintentar(lambda: self._entrada(entrada, "Desconectar"))
            entrada.invoke()
        finally:
            self._cerrar(padre)

    @staticmethod
    def _tiene_submenu(entrada: Any) -> bool:
        from pywinauto.uia_defines import NoPatternInterfaceError

        try:
            # 3 = LeafNode: no se despliega.
            return int(entrada.get_expand_state()) != 3
        except NoPatternInterfaceError:
            return False

    @staticmethod
    def _cerrar(padre: Any) -> None:
        try:
            if padre.is_expanded():
                padre.collapse()
        except Exception as e:  # noqa: BLE001 - cerrar el menú es accesorio; no debe tapar el error real
            print(f"aviso: no se pudo cerrar el menú ({type(e).__name__})")

    def _entrada(self, padre: Any, texto: str) -> Any:
        """Los submenús WPF pueden colgar del menú o de una ventana emergente del mismo proceso."""
        vistas: dict[tuple[int, ...], Any] = {}
        for raiz in [padre, *self._app.windows()]:
            for d in raiz.descendants(control_type="MenuItem"):
                if (d.element_info.name or "").strip() == texto:
                    vistas[tuple(d.element_info.runtime_id)] = d
        if len(vistas) != 1:
            raise ErrorGui(f"se esperaba una entrada «{texto}» y hay {len(vistas)}")
        return next(iter(vistas.values()))

    @staticmethod
    def _reintentar(buscar: Callable[[], Any], limite_s: float = 5.0) -> Any:
        fin = time.monotonic() + limite_s
        while True:
            try:
                return buscar()
            except ErrorGui:
                if time.monotonic() >= fin:
                    raise
                time.sleep(0.3)

    def compilar(self) -> None:
        self._exigir_escritura("no se compila")
        editor = self._ventana("NinjaScriptEditorWindow")
        if editor.is_minimized():
            editor.restore()
        editor.set_focus()
        if not editor.is_active():
            raise ErrorGui("el Editor de NinjaScript no quedó al frente; no se envía F5")
        editor.type_keys("{F5}")

    def captura(self, destino: Path) -> None:
        imagen = self._centro().capture_as_image()
        if imagen is None:
            raise ErrorGui("no se pudo capturar la pantalla")
        destino.parent.mkdir(parents=True, exist_ok=True)
        imagen.save(destino)
