"""Pantalla de NinjaTrader 8 por UI Automation. Sin coordenadas y con lista cerrada de controles."""

import re
import time
from collections.abc import Callable
from dataclasses import dataclass
from enum import StrEnum
from typing import Any, Protocol

from .corridas import Ajuste, Configuracion, Editor


class Menu(StrEnum):
    CONEXIONES = "ControlCenterMenuItemConnections"
    HERRAMIENTAS = "ControlCenterMenuItemTools"
    NUEVA = "ControlCenterMenuItemNew"


# Únicas entradas que se pueden pulsar.
PERMITIDAS = frozenset(
    {
        (Menu.CONEXIONES, "Simulación"),
        (Menu.CONEXIONES, "Reproducción"),
        (Menu.HERRAMIENTAS, "SuperBot historial: 1 - prueba"),
        (Menu.HERRAMIENTAS, "SuperBot historial: 2 - velas de 1 minuto"),
        (Menu.NUEVA, "Analizador de Estrategia"),
        (Menu.NUEVA, "Editor de NinjaScript"),
    }
)
_CELDA_ACTIVADO = re.compile(r"^RecordRow\d+_Activado$")


# Con ratón: dice si NinjaTrader ya reaccionó al intento anterior. Se consulta justo antes de pulsar.
type Reaccion = Callable[[], bool]


class ErrorGui(Exception):
    """La pantalla no está como se esperaba."""


class CambioInesperado(ErrorGui):
    """Una lectura modificó algo en NinjaTrader."""


class Gui(Protocol):
    def estrategias_activas(self) -> list[bool]: ...

    def elegir(self, menu: Menu, texto: str, raton: Reaccion | None = None) -> None: ...

    def conectar(self, conexion: str, raton: Reaccion | None = None, teclado: bool = False) -> str: ...

    def desconectar(self, conexion: str, raton: Reaccion | None = None) -> str: ...

    def bloqueadas(self) -> list[str]: ...

    def abrir_editor(self) -> None: ...

    def analizador_abierto(self) -> bool: ...

    def compilar(self) -> None: ...

    def preparar_backtest(self, config: Configuracion) -> None: ...

    def diferencias_backtest(self, config: Configuracion) -> list[str]: ...

    def ejecutar_backtest(self) -> None: ...

    def ventanas(self) -> dict[int, str]: ...

    def medir(self, pantalla: str, anotar: Callable[[str], None]) -> None: ...


@dataclass(frozen=True)
class _Alta:
    """Dónde se abre un diálogo de alta. La entrada se busca por patrón: el texto exacto no está medido."""

    pestana: re.Pattern[str]
    entrada: re.Pattern[str]


_ALTAS = {
    "cuentas": _Alta(
        re.compile(r"^(Cuentas|Accounts)$", re.I),
        re.compile(
            r"^(Agregar|Añadir|Nueva|Crear|Add)\b(?=.*\b(cuenta|account)\b).*\b(simulaci[oó]n|simulada|simulation)\b.*$",
            re.I,
        ),
    ),
    "estrategias": _Alta(
        re.compile(r"^(Estrategias|Strategies)$", re.I),
        re.compile(r"^((Nueva|Agregar|Añadir|New) (estrategia|strategy)|Estrategia nueva)(\.\.\.|…)?$", re.I),
    ),
}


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
    def _uno(raiz: Any, *, control_type: str | None = None, **criterio: str) -> Any:
        """Busca por AutomationId o Name con FindAll: recorrer el árbol desde Python tarda segundos."""
        from pywinauto.controls.uiawrapper import UIAWrapper
        from pywinauto.uia_defines import IUIA
        from pywinauto.uia_element_info import UIAElementInfo

        ((clave, valor),) = criterio.items()
        dll = IUIA().UIA_dll
        propiedad = {"automation_id": dll.UIA_AutomationIdPropertyId, "name": dll.UIA_NamePropertyId}[clave]
        condicion = IUIA().iuia.CreatePropertyCondition(propiedad, valor)
        todos = raiz.element_info.element.FindAll(IUIA().tree_scope["descendants"], condicion)
        infos = [UIAElementInfo(todos.GetElement(i)) for i in range(todos.Length)]
        halladas = [i for i in infos if control_type in (None, i.control_type)]
        if len(halladas) != 1:
            raise ErrorGui(f"se esperaba un control {valor} y hay {len(halladas)}")
        return UIAWrapper(halladas[0])

    def estrategias_activas(self) -> list[bool]:
        """Lee celda y casilla de cada fila. Nunca toca la casilla. Ante cualquier duda, error."""
        centro = self._centro()
        if centro.is_minimized() and not self._solo_lectura:
            centro.restore()
        pestana = self._uno(centro, automation_id="StrategiesGridTabItem")
        if not pestana.is_selected():
            self._exigir_escritura("la pestaña Estrategias no está a la vista")
            pestana.select()
            time.sleep(1.0)
        grilla = self._uno(centro, automation_id="grdStrategies")
        celdas = [
            d for d in grilla.descendants() if _CELDA_ACTIVADO.match(d.element_info.automation_id or "")
        ]
        casillas = [
            d
            for d in grilla.descendants(control_type="CheckBox")
            if d.element_info.automation_id == "EnableDisableSingleStrategyCommand"
        ]
        if len(celdas) != len(casillas):
            raise ErrorGui(f"la lista de estrategias no cierra: {len(celdas)} y {len(casillas)}")
        filas = self._uno(grilla, name="Records", control_type="DataGrid").iface_grid.CurrentRowCount
        if filas != len(celdas):
            raise ErrorGui(f"la lista de estrategias no está completa a la vista: {len(celdas)} de {filas}")
        valores = [str(c.iface_value.CurrentValue).strip().lower() for c in celdas]
        if any(v not in ("true", "false") for v in valores):
            raise ErrorGui("no se pudo leer si una estrategia está activada")
        # 0 = Off; On e Indeterminate cuentan como activada.
        return [v == "true" or c.get_toggle_state() != 0 for v, c in zip(valores, casillas, strict=True)]

    def _exigir_escritura(self, motivo: str) -> None:
        if self._solo_lectura:
            raise ErrorGui(f"{motivo} (modo revisión: no se toca la pantalla)")

    def elegir(self, menu: Menu, texto: str, raton: Reaccion | None = None) -> None:
        self._exigir_escritura("no se pulsa ninguna entrada de menú")
        if (menu, texto) not in PERMITIDAS:
            raise ErrorGui(f"entrada de menú no permitida: {texto}")
        padre = self._abrir_menu(menu, raton)
        try:
            self._pulsar(self._entrada_abriendo(padre, texto), raton)
        finally:
            self._cerrar(padre)

    def conectar(self, conexion: str, raton: Reaccion | None = None, teclado: bool = False) -> str:
        return self._en_conexion(conexion, "Conectar", raton, teclado)

    def desconectar(self, conexion: str, raton: Reaccion | None = None) -> str:
        """Medido el 01/01/2027: con la conexión abierta, pulsar la entrada no hace nada.

        La entrada no tiene submenú y contiene dos elementos «Desconectar»: se pulsa ese.
        """
        return self._en_conexion(conexion, "Desconectar", raton)

    def _en_conexion(self, conexion: str, accion: str, raton: Reaccion | None, teclado: bool = False) -> str:
        """Pulsa la acción que la entrada tenga adentro. Devuelve lo que vio y lo que hizo."""
        self._exigir_escritura("no se toca ninguna conexión")
        if (Menu.CONEXIONES, conexion) not in PERMITIDAS:
            raise ErrorGui(f"conexión no permitida: {conexion}")
        padre = self._abrir_menu(Menu.CONEXIONES, raton)
        try:
            entrada = self._entrada_abriendo(padre, conexion)
            dentro = entrada.descendants()
            visto = "; ".join(self._describir(d) for d in dentro) or "nada"
            propias = [d for d in dentro if (d.element_info.name or "").strip() == accion]
            botones = [d for d in propias if d.element_info.control_type == "Button"]
            if len(botones) > 1 or (accion == "Desconectar" and not propias):
                raise ErrorGui(f"no se reconoce «{accion}» dentro de {conexion}: {visto}")
            if accion == "Conectar" and any(
                (d.element_info.name or "").strip() == "Desconectar" and d.element_info.rectangle.width() > 0
                for d in dentro
            ):
                raise ErrorGui(f"{conexion} ofrece «Desconectar»: ya está conectada en pantalla; no se pulsa")
            # Botón; si no hay, el elemento de más afuera; si tampoco, la entrada (solo al conectar).
            blanco = (botones or propias or [entrada])[0]
            if raton is None and propias and not botones:
                return f"sin botón «{accion}», se deja para el ratón; adentro: {visto}"
            self._pulsar(blanco, raton, teclado)
            # NinjaTrader atiende el clic un instante después: con el menú ya cerrado se puede perder.
            fin = time.monotonic() + 3.0
            while time.monotonic() < fin and not (raton is not None and raton()):
                time.sleep(0.2)
            return f"se pulsó {self._describir(blanco)}; adentro: {visto}"
        finally:
            self._cerrar(padre)

    @staticmethod
    def _describir(d: Any) -> str:
        info = d.element_info
        return f"{info.control_type} «{info.name}» id={info.automation_id} {info.rectangle}"

    def _abrir_menu(self, menu: Menu, raton: Reaccion | None) -> Any:
        centro = self._centro()
        if centro.is_minimized():
            centro.restore()
        if raton is not None:
            centro.set_focus()
        padre = self._uno(centro, automation_id=menu.value, control_type="MenuItem")
        padre.expand()
        return padre

    @staticmethod
    def _pulsar(entrada: Any, ya_reacciono: Reaccion | None, teclado: bool = False) -> None:
        """Con ratón, pulsa solo si bajo el puntero está esa entrada o algo que contiene.

        No usa click_input: recalcula la posición y puede esperar antes de pulsar, y en ese lapso el menú
        podría cerrarse. Acá la comprobación es lo último antes del clic.
        """
        if ya_reacciono is None:
            entrada.invoke()
            return
        nombre = entrada.element_info.name
        buscada = entrada.element_info.runtime_id
        if not buscada or not entrada.is_enabled():
            raise ErrorGui(f"la entrada «{nombre}» no se puede pulsar")
        time.sleep(0.5)  # el menú termina de desplegarse
        if teclado:
            entrada.set_focus()
            if not entrada.has_keyboard_focus():
                raise ErrorGui(f"la entrada «{nombre}» no quedó activa; no se envía Enter")
            if not ya_reacciono():
                entrada.type_keys("{ENTER}", set_foreground=False)
            return
        zona = entrada.rectangle()
        if zona.width() <= 0 or zona.height() <= 0:
            raise ErrorGui(f"la entrada «{nombre}» no está a la vista")
        GuiUia._clic(entrada, ya_reacciono)

    @staticmethod
    def _clic(blanco: Any, ya_reacciono: Reaccion, derecho: bool = False, niveles: int = 6) -> None:
        """La comprobación de qué hay bajo el puntero es lo último antes del clic."""
        import win32api
        import win32con
        from pywinauto.uia_element_info import UIAElementInfo

        if derecho and win32api.GetSystemMetrics(win32con.SM_SWAPBUTTON):
            raise ErrorGui("los botones del ratón están invertidos en Windows; no se pulsa")
        nombre = blanco.element_info.name or blanco.element_info.automation_id
        buscada = blanco.element_info.runtime_id
        zona = blanco.rectangle()
        punto = (zona.mid_point().x, zona.mid_point().y)
        win32api.SetCursorPos(punto)
        time.sleep(0.2)
        if ya_reacciono():
            return
        debajo: Any = UIAElementInfo.from_point(*punto)
        if derecho and debajo.control_type in ("CheckBox", "Button"):
            raise ErrorGui(f"bajo el puntero hay un {debajo.control_type}; no se pulsa")
        for _ in range(niveles):
            if debajo is None or debajo.runtime_id == buscada:
                break
            debajo = debajo.parent
        else:
            debajo = None
        if not buscada or debajo is None:
            raise ErrorGui(f"otra cosa tapa «{nombre}»; no se pulsa")
        if tuple(win32api.GetCursorPos()) != punto:
            raise ErrorGui("alguien movió el ratón; no se pulsa")
        baja, sube = (
            (win32con.MOUSEEVENTF_RIGHTDOWN, win32con.MOUSEEVENTF_RIGHTUP)
            if derecho
            else (win32con.MOUSEEVENTF_LEFTDOWN, win32con.MOUSEEVENTF_LEFTUP)
        )
        win32api.mouse_event(baja, 0, 0, 0, 0)
        time.sleep(0.1)
        win32api.SetCursorPos(punto)
        win32api.mouse_event(sube, 0, 0, 0, 0)

    @staticmethod
    def _cerrar(padre: Any) -> None:
        try:
            if padre.is_expanded():
                padre.collapse()
        except Exception as e:  # noqa: BLE001 - cerrar el menú es accesorio; no debe tapar el error real
            print(f"aviso: no se pudo cerrar el menú ({type(e).__name__})")

    def _entrada_abriendo(self, padre: Any, texto: str) -> Any:
        """Una vez, el menú se abrió sin sus entradas (01/01/2027): se cierra y se abre de nuevo."""
        for _ in range(2):
            try:
                return self._reintentar(lambda: self._entrada(padre, texto))
            except ErrorGui:
                self._cerrar(padre)
                time.sleep(1.0)
                self._centro().set_focus()
                padre.expand()
        return self._reintentar(lambda: self._entrada(padre, texto))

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

    def bloqueadas(self) -> list[str]:
        """Un diálogo modal deshabilita su ventana dueña."""
        return [
            str(w.element_info.name) for w in self._app.windows() if w.is_visible() and not w.is_enabled()
        ]

    def abrir_editor(self) -> None:
        self._exigir_escritura("no se abre el Editor")
        self._abrir_ventana("NinjaScriptEditorWindow", "Editor de NinjaScript")

    def analizador_abierto(self) -> bool:
        return self._abierta("StrategyAnalyzerWindow")

    def _abierta(self, auto_id: str) -> bool:
        return any(w.element_info.automation_id == auto_id for w in self._app.windows())

    def _abrir_ventana(self, auto_id: str, texto: str) -> None:
        if self._abierta(auto_id):
            return
        self.elegir(Menu.NUEVA, texto)
        try:
            self._reintentar(lambda: self._ventana(auto_id), 20.0)
        except ErrorGui:
            self.elegir(Menu.NUEVA, texto, lambda: self._abierta(auto_id))
            self._reintentar(lambda: self._ventana(auto_id), 20.0)
        time.sleep(3.0)

    def compilar(self) -> None:
        self._exigir_escritura("no se compila")
        editor = self._ventana("NinjaScriptEditorWindow")
        for _ in range(3):
            if editor.is_minimized():
                editor.restore()
            editor.set_focus()
            time.sleep(0.5)
            if editor.is_active():
                break
            # Windows puede negarle el frente a una ventana; al restaurarla sí lo toma.
            editor.minimize()
            time.sleep(0.5)
        else:
            raise ErrorGui("el Editor de NinjaScript no quedó al frente; no se envía F5")
        editor.type_keys("{F5}")

    # --- Analizador de Estrategia: siempre por patrones UIA. Por coordenadas, una fila tapada
    # cae encima del botón Ejecute.

    def _analizador(self) -> Any:
        return self._ventana("StrategyAnalyzerWindow")

    def _panel(self) -> Any:
        """Ajustes. El informe de resultados repite algunos controles: no se busca ahí."""
        return self._uno(self._analizador(), automation_id="splitPane")

    def ventanas(self) -> dict[int, str]:
        return {int(w.handle): str(w.element_info.name) for w in self._app.windows() if w.is_visible()}

    def preparar_backtest(self, config: Configuracion) -> None:
        self._exigir_escritura("no se configura ningún backtest")
        self._abrir_ventana("StrategyAnalyzerWindow", "Analizador de Estrategia")
        ventana = self._analizador()
        if ventana.is_minimized():
            ventana.restore()
        ventana.set_focus()
        if self._estrategia() != config.estrategia:
            self._elegir_estrategia(config)
        if not config.es_instrumento(self._instrumento()):
            self._elegir_instrumento(config)
        panel = self._panel()
        for ajuste in config.ajustes:
            if self._leer(ajuste, panel) != ajuste.valor:
                self._poner(ajuste, panel)
        # El último campo escrito recién se guarda al perder el foco.
        self._uno(self._analizador(), automation_id="Run", control_type="Button").set_focus()
        time.sleep(1.0)

    def diferencias_backtest(self, config: Configuracion) -> list[str]:
        malos: list[str] = []
        panel = self._panel()
        id_tipo = "StrategyAnalyzerTabPropertiesPropertyGridEditorBacktestType"
        tipo = self._elegido(self._uno(panel, automation_id=id_tipo))
        if tipo != "Backtest":
            malos.append(f"tipo de prueba: {tipo}")
        if self._estrategia() != config.estrategia:
            malos.append(f"estrategia: {self._estrategia()}")
        if not config.es_instrumento(self._instrumento()):
            malos.append(f"instrumento: {self._instrumento() or 'vacío'}")
        for ajuste in config.ajustes:
            try:
                actual = self._leer(ajuste, panel)
            except ErrorGui:
                actual = "no está en pantalla"
            if actual != ajuste.valor:
                malos.append(f"{ajuste.auto_id.rpartition('_')[2]}: {actual or 'vacío'} (va {ajuste.valor})")
        return malos

    def ejecutar_backtest(self) -> None:
        self._exigir_escritura("no se ejecuta ningún backtest")
        self._uno(self._analizador(), automation_id="Run", control_type="Button").invoke()

    def _estrategia(self) -> str:
        menu = self._raiz_estrategia()
        textos = menu.descendants(control_type="Text")
        nombres = [menu.element_info.name, *(t.element_info.name for t in textos)]
        return next((n.strip() for n in nombres if n and n.strip()), "")

    def _raiz_estrategia(self) -> Any:
        selector = self._uno(self._panel(), automation_id="NinjaScriptSelector")
        menu = self._uno(selector, automation_id="mainMenu")
        entradas = menu.children(control_type="MenuItem")
        if len(entradas) != 1:
            raise ErrorGui(f"selector de estrategia inesperado: {len(entradas)} entradas")
        return entradas[0]

    def _elegir_estrategia(self, config: Configuracion) -> None:
        raiz = self._raiz_estrategia()
        raiz.expand()
        try:
            nivel = raiz
            if config.carpeta_menu:
                carpeta = config.carpeta_menu
                nivel = self._reintentar(lambda: self._entrada(raiz, carpeta))
                nivel.expand()
            self._reintentar(lambda: self._entrada(nivel, config.estrategia)).invoke()
        finally:
            self._cerrar(raiz)
        time.sleep(1.5)
        if self._estrategia() != config.estrategia:
            raise ErrorGui(f"no quedó elegida la estrategia {config.estrategia}")

    def _instrumento(self) -> str:
        selector = self._uno(self._panel(), automation_id="InstrumentSelector")
        return str(selector.iface_value.CurrentValue or "").strip()

    def _elegir_instrumento(self, config: Configuracion) -> None:
        selector = self._uno(self._panel(), automation_id="InstrumentSelector")
        caja = self._uno(selector, automation_id="textBox")
        caja.set_focus()
        caja.iface_value.SetValue(config.instrumento)
        if not caja.has_keyboard_focus():
            raise ErrorGui("el campo Instrumento no quedó activo; no se envía Enter")
        caja.type_keys("{ENTER}", set_foreground=False)
        time.sleep(1.5)
        if not config.es_instrumento(self._instrumento()):
            raise ErrorGui(f"no quedó elegido el instrumento {config.instrumento}")

    def _leer(self, ajuste: Ajuste, panel: Any) -> str:
        control = self._uno(panel, automation_id=ajuste.auto_id)
        match ajuste.editor:
            case Editor.TEXTO:
                return str(control.iface_value.CurrentValue or "").strip()
            case Editor.CASILLA:
                return {0: "Off", 1: "On"}.get(control.iface_toggle.CurrentToggleState, "indefinido")
            case Editor.LISTA:
                return self._elegido(control)

    @staticmethod
    def _elegido(combo: Any) -> str:
        elegidos = combo.iface_selection.GetCurrentSelection()
        if elegidos.Length != 1:
            return ""
        return str(elegidos.GetElement(0).CurrentName or "").strip()

    def _poner(self, ajuste: Ajuste, panel: Any) -> None:
        control = self._uno(panel, automation_id=ajuste.auto_id)
        control.set_focus()
        match ajuste.editor:
            case Editor.TEXTO:
                control.iface_value.SetValue(ajuste.valor)
            case Editor.CASILLA:
                control.iface_toggle.Toggle()
            case Editor.LISTA:
                self._elegir_en_lista(control, ajuste.valor)
        time.sleep(0.3)

    @staticmethod
    def _elegir_en_lista(combo: Any, valor: str) -> None:
        """ItemContainer encuentra también los elementos que la lista todavía no dibujó."""
        from pywinauto.controls.uiawrapper import UIAWrapper
        from pywinauto.uia_defines import IUIA
        from pywinauto.uia_element_info import UIAElementInfo

        combo.expand()
        try:
            time.sleep(0.5)
            nombre = IUIA().UIA_dll.UIA_NamePropertyId
            hallado = combo.iface_item_container.FindItemByProperty(0, nombre, valor)
            if not hallado:
                raise ErrorGui(f"la lista no tiene «{valor}»")
            elemento = UIAWrapper(UIAElementInfo(hallado))
            try:
                elemento.iface_virtualized_item.Realize()
            except Exception as e:  # noqa: BLE001 - un elemento ya dibujado no ofrece este patrón
                print(f"aviso: «{valor}» ya estaba dibujado ({type(e).__name__})")
            elemento.iface_selection_item.Select()
        finally:
            combo.collapse()

    # --- Medición de los diálogos de alta. Nunca acepta: abre, lee y cierra.

    def medir(self, pantalla: str, anotar: Callable[[str], None]) -> None:
        """Anota cada paso al leerlo: si uno falla, lo anterior ya quedó escrito."""
        self._exigir_escritura("no se abre ningún diálogo")
        alta = _ALTAS[pantalla]
        centro = self._centro()
        if centro.is_minimized():
            centro.restore()
        centro.set_focus()
        pestanas = centro.descendants(control_type="TabItem")
        anotar("pestañas: " + "; ".join(self._describir(p) for p in pestanas))
        elegidas = [p for p in pestanas if alta.pestana.match((p.element_info.name or "").strip())]
        if len(elegidas) != 1:
            raise ErrorGui(f"no se reconoce la pestaña: {len(elegidas)} candidatas")
        elegidas[0].select()
        time.sleep(1.5)
        grillas = [
            d
            for d in centro.descendants()
            if (d.element_info.automation_id or "").startswith("grd") and d.rectangle().width() > 0
        ]
        anotar("grillas: " + "; ".join(self._describir(g) for g in grillas))
        if len(grillas) != 1:
            raise ErrorGui("no se sabe dónde hacer clic derecho")
        filas = self._filas(grillas[0])
        anotar(f"filas: {filas}")
        antes = set(self.ventanas())
        self._clic(grillas[0], lambda: False, derecho=True, niveles=30)
        time.sleep(1.0)
        entradas = self._menu_contextual()
        anotar("menú: " + "; ".join(self._describir(e) for e in entradas))
        utiles = [e for e in entradas if alta.entrada.match((e.element_info.name or "").strip())]
        if len(utiles) != 1:
            self._cerrar_contextual(entradas)
            raise ErrorGui(f"no se reconoce la entrada de alta: {len(utiles)} candidatas")
        try:
            utiles[0].invoke()
            dialogo = self._reintentar(lambda: self._nueva(antes), 15.0)
            try:
                time.sleep(1.0)
                self._volcar(dialogo, "diálogo", anotar)
                if pantalla == "estrategias":
                    self._medir_estrategia(dialogo, anotar)
            finally:
                dialogo.close()
                time.sleep(1.0)
        finally:
            ahora = self._filas(grillas[0])
            if ahora != filas:
                raise CambioInesperado(f"la lista de {pantalla} pasó de {filas} a {ahora} filas")

    def _filas(self, grilla: Any) -> int:
        return int(self._uno(grilla, name="Records", control_type="DataGrid").iface_grid.CurrentRowCount)

    def _nueva(self, antes: set[int]) -> Any:
        nuevas = [
            w
            for w in self._app.windows()
            if w.is_visible() and int(w.handle) not in antes and (w.element_info.name or "").strip()
        ]
        if len(nuevas) != 1:
            raise ErrorGui(f"se esperaba un diálogo nuevo y hay {len(nuevas)}")
        return nuevas[0]

    def _menu_contextual(self) -> list[Any]:
        """Entradas a la vista que no son de la barra de menú del Centro de Control."""
        barra = {m.value for m in Menu}
        vistas: dict[tuple[int, ...], Any] = {}
        for ventana in self._app.windows():
            for d in ventana.descendants(control_type="MenuItem"):
                info = d.element_info
                if info.automation_id not in barra and d.rectangle().width() > 0:
                    vistas[tuple(info.runtime_id)] = d
        return list(vistas.values())

    def _cerrar_contextual(self, entradas: list[Any]) -> None:
        if entradas and any(w.is_active() for w in self._app.windows()):
            entradas[0].type_keys("{ESC}", set_foreground=False)

    def _medir_estrategia(self, dialogo: Any, anotar: Callable[[str], None]) -> None:
        """Elige una estrategia propia en la lista para que aparezcan sus parámetros."""
        carpeta = self._en_lista(dialogo, "SuperBot")
        if len(carpeta) == 1:
            carpeta[0].expand()
            time.sleep(1.5)
        hallados = self._en_lista(dialogo, "CarteraCaidas")
        if len(hallados) != 1:
            self._volcar(dialogo, "diálogo con la carpeta abierta", anotar)
            raise ErrorGui(f"no se reconoce CarteraCaidas en el diálogo: {len(hallados)} candidatos")
        hallados[0].select()
        time.sleep(1.5)
        self._volcar(dialogo, "diálogo con CarteraCaidas", anotar)

    @staticmethod
    def _en_lista(dialogo: Any, nombre: str) -> list[Any]:
        tipos = ("TreeItem", "ListItem", "DataItem", "MenuItem")
        return [
            d
            for d in dialogo.descendants()
            if (d.element_info.name or "").strip() == nombre and d.element_info.control_type in tipos
        ]

    @classmethod
    def _volcar(cls, raiz: Any, titulo: str, anotar: Callable[[str], None]) -> None:
        """Tipo, identificador, nombre y posición. No lee valores de los campos."""
        anotar(f"{titulo}: {cls._describir(raiz)}")
        for h in raiz.descendants()[:600]:
            anotar(f"{titulo} > {cls._describir(h)}")
