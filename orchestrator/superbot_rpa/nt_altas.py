"""Altas en el Centro de Control: cuentas simuladas y estrategias. Excepción del ADR 0018 (01/01/2027)."""

import re
import time
from collections.abc import Callable
from dataclasses import dataclass
from typing import Any

from .corridas import COMISION
from .nt_control import CambioInesperado, ErrorGui, GuiUia, Menu

CUENTAS_DEMO = ("SimCartera1", "SimCartera2", "SimCartera3")
_PREFIJO = "Sim"
_CAMPO = "AccountWrapperPropertyGridEditor"
_CELDA = re.compile(r"^RecordRow(\d+)_")
# CarteraRuidoDia da vuelta la posición con 8 contratos; SimCartera3 llega a 13.
_MINIMO_TAMANO = 20
# Único aviso que se acepta. Medido el 01/01/2027, sin tildes.
_AVISO_RECONECTAR = "Desconexion y reconexion es necesario para que el cambio tome efecto."
_SIN_RIESGO = re.compile(r"^(|<?(Ning[uú]n[oa]?|None)>?)$", re.I)
_DOLAR = re.compile(r"d[oó]lar|dollar|USD", re.I)
_OTRO_DOLAR = re.compile(r"canad|austral|hong|singap|zeland|zealand|taiw|\b(AUD|CAD|NZD|HKD|SGD|TWD)\b", re.I)


@dataclass(frozen=True)
class Alta:
    pestana: str
    grilla: str
    entrada: re.Pattern[str]


ALTAS = {
    "cuentas": Alta("AccountsGridTabItem", "grdAccount", re.compile(r"^Añadir cuenta de simulación$")),
    "estrategias": Alta(
        "StrategiesGridTabItem",
        "grdStrategies",
        re.compile(r"^((Nueva|Agregar|Añadir|New) (estrategia|strategy)|Estrategia nueva)(\.\.\.|…)?$", re.I),
    ),
}


def entero(texto: str) -> int | None:
    """100000, 100.000, 100.000,00, $100,000.00: el entero; None si no se entiende."""
    limpio = re.sub(r"[^\d.,]", "", texto)
    limpio = re.sub(r"[.,]0{1,2}$", "", limpio)
    if not re.fullmatch(r"\d+|\d{1,3}([.,]\d{3})+", limpio):
        return None
    return int(re.sub(r"\D", "", limpio))


def es_dolar(moneda: str) -> bool:
    """Dólar estadounidense. El texto exacto de NinjaTrader en español no está medido."""
    return bool(_DOLAR.search(moneda)) and not _OTRO_DOLAR.search(moneda)


class GuiAltas(GuiUia):
    def medir(self, pantalla: str, anotar: Callable[[str], None]) -> None:
        """Abre el alta, anota sus controles y cancela. Cada línea se escribe al leerla."""
        if pantalla == "importar":
            self._medir_importar(anotar)
            return
        grilla = self._grilla(pantalla)
        filas = self._filas(grilla)
        anotar(f"filas: {filas}")
        dialogo = self._abrir_alta(pantalla, grilla, anotar)
        try:
            self._volcar(dialogo, "diálogo", anotar)
            if pantalla == "estrategias":
                self._elegir_en_arbol(dialogo, "CarteraCaidas")
                self._volcar(dialogo, "diálogo con CarteraCaidas", anotar)
        finally:
            self._cancelar(dialogo)
            ahora = self._filas(grilla)
            if ahora != filas:
                raise CambioInesperado(f"la lista de {pantalla} pasó de {filas} a {ahora} filas")

    def _medir_importar(self, anotar: Callable[[str], None]) -> None:
        """Abre Historial de datos, anota y cierra. No pulsa ningún botón de adentro."""
        antes = set(self.ventanas())
        self.elegir(Menu.HERRAMIENTAS, "Historial de datos")
        ventana = self._reintentar(lambda: self._nueva(antes), 20.0)
        time.sleep(2.0)
        try:
            self._volcar(ventana, "historial", anotar, sin_cuentas=True)
            solapas = [
                d
                for d in ventana.descendants(control_type="TabItem")
                if (d.element_info.name or "").strip() == "Importar"
            ]
            if len(solapas) == 1:
                solapas[0].iface_selection_item.Select()
                time.sleep(1.0)
                self._volcar(ventana, "importar", anotar, sin_cuentas=True)
            for lista in ventana.descendants(control_type="ComboBox"):
                if lista.rectangle().width() <= 0:
                    continue
                lista.expand()
                try:
                    time.sleep(0.5)
                    opciones = [o.element_info.name for o in lista.descendants(control_type="ListItem")]
                finally:
                    lista.collapse()
                anotar(f"lista {self._describir(lista)}: {opciones}")
        finally:
            self._uno(ventana, automation_id="NTWindowButtonClose", control_type="Button").invoke()
            time.sleep(1.0)

    def cuentas_demo(self, anotar: Callable[[str], None]) -> set[str]:
        """Cuáles de las tres cuentas están en la lista."""
        return set(self._celdas_cuentas(anotar))

    def cuenta_usada(self, nombre: str, efectivo: int, anotar: Callable[[str], None]) -> str | None:
        """Qué muestra que la cuenta ya operó o tiene una posición, o None."""
        celdas = self._celdas_cuentas(anotar).get(nombre)
        if celdas is None:
            return "no está en la lista"
        for columna, valor in {
            "Valor en efectivo": efectivo,
            "Liquidación neto": efectivo,
            "Margen intradía": 0,
            "PnL realizado": 0,
            "PnL no realizadas": 0,
        }.items():
            if columna not in celdas or entero(celdas[columna]) != valor:
                return f"{columna}: {celdas.get(columna, 'no está a la vista')}"
        return None

    def _celdas_cuentas(self, anotar: Callable[[str], None]) -> dict[str, dict[str, str]]:
        """No anota ni devuelve ninguna cuenta que no sea de la cartera."""
        grilla = self._grilla("cuentas")
        filas: dict[str, dict[str, str]] = {}
        for d in grilla.descendants():
            auto_id = d.element_info.automation_id or ""
            if hallada := _CELDA.match(auto_id):
                filas.setdefault(hallada[1], {})[auto_id[hallada.end() :]] = self._valor(d)
        if len(filas) != self._filas(grilla):
            raise ErrorGui("la lista de cuentas no está completa a la vista")
        propias: dict[str, dict[str, str]] = {}
        for celdas in filas.values():
            nombres = {v for v in celdas.values() if v in CUENTAS_DEMO}
            if len(nombres) == 1:
                nombre = nombres.pop()
                if nombre in propias:
                    raise ErrorGui(f"hay dos cuentas {nombre}")
                propias[nombre] = celdas
                anotar(f"{nombre}: {celdas}")
        return propias

    def crear_cuenta(self, nombre: str, efectivo: int, anotar: Callable[[str], None]) -> None:
        if nombre not in CUENTAS_DEMO:
            raise ErrorGui(f"cuenta no permitida: {nombre}")
        dialogo = self._abrir_alta("cuentas", self._grilla("cuentas"), anotar)
        try:
            campo = self._uno(dialogo, automation_id=f"{_CAMPO}Name", control_type="Edit")
            # El diálogo muestra el prefijo «Sim» fijo, delante del campo.
            self._uno(dialogo, name=_PREFIJO, control_type="Text")
            self._escribir(campo, nombre.removeprefix(_PREFIJO))
            caja = self._uno(dialogo, automation_id=f"{_CAMPO}SimulatorInitialCash")
            if entero(self._valor(caja)) != efectivo:
                self._escribir(caja, str(efectivo))
            for limite in ("MaxOrderSize", "MaxPositionSize"):
                tope = self._uno(dialogo, automation_id=f"{_CAMPO}{limite}")
                if (entero(self._valor(tope)) or 0) < _MINIMO_TAMANO:
                    self._escribir(tope, str(_MINIMO_TAMANO))
            plantilla = self._uno(dialogo, automation_id=f"{_CAMPO}CommissionName")
            if self._elegido(plantilla) != COMISION:
                plantilla.set_focus()
                self._elegir_en_lista(plantilla, COMISION)
            # El último campo escrito se guarda al perder el foco.
            aceptar = self._uno(dialogo, automation_id="btnOk", control_type="Button")
            aceptar.set_focus()
            time.sleep(0.5)
            if not aceptar.has_keyboard_focus():
                raise ErrorGui("el botón OK no quedó activo; el último campo puede no haberse guardado")
            moneda = self._elegido(self._uno(dialogo, automation_id=f"{_CAMPO}Denomination"))
            comision = self._elegido(self._uno(dialogo, automation_id=f"{_CAMPO}CommissionName"))
            riesgo = self._riesgo(self._uno(dialogo, automation_id=f"{_CAMPO}RiskName"))
            textos = {
                c: self._valor(self._uno(dialogo, automation_id=f"{_CAMPO}{c}"))
                for c in (
                    "Name",
                    "SimulatorInitialCash",
                    "MaxOrderSize",
                    "MaxPositionSize",
                    "MinimumCashValue",
                )
            }
            anotar(f"{nombre}: {textos}, moneda={moneda}, comisión={comision}, riesgo={riesgo}")
            if textos["Name"] != nombre.removeprefix(_PREFIJO):
                raise ErrorGui(f"el nombre quedó «{textos['Name']}»")
            if entero(textos["SimulatorInitialCash"]) != efectivo:
                raise ErrorGui(f"el efectivo quedó en «{textos['SimulatorInitialCash']}»")
            for limite in ("MaxOrderSize", "MaxPositionSize"):
                if (entero(textos[limite]) or 0) < _MINIMO_TAMANO:
                    raise ErrorGui(f"{limite} quedó en «{textos[limite]}»")
            if comision != COMISION:
                raise ErrorGui(f"la comisión quedó en «{comision}»")
            if not _SIN_RIESGO.match(riesgo):
                raise ErrorGui(f"trae la plantilla de riesgo «{riesgo}», que puede cerrar posiciones")
            if not es_dolar(moneda):
                raise ErrorGui(f"la moneda es «{moneda}», no dólar")
        except BaseException:
            self._cancelar(dialogo)
            raise
        ventana = int(dialogo.handle)
        antes = set(self.ventanas())
        try:
            aceptar.invoke()
            fin = time.monotonic() + 10.0
            while ventana in self.ventanas() and time.monotonic() < fin:
                time.sleep(0.5)
            cerrada = ventana not in self.ventanas()
            if cerrada:
                self._aceptar_aviso(antes)
        except CambioInesperado:
            raise
        except Exception as e:  # noqa: BLE001 - pudo crearse igual: no se da por no hecha
            raise CambioInesperado(f"no se sabe si se creó {nombre}: {type(e).__name__}") from e
        if not cerrada:
            raise CambioInesperado("la ventana de la cuenta no se cerró al aceptar")

    def _aceptar_aviso(self, antes: set[int]) -> None:
        """Tras crear una cuenta, NinjaTrader avisa que hay que reconectar. Otro texto no se toca."""
        from pywinauto.controls.uiawrapper import UIAWrapper
        from pywinauto.uia_element_info import UIAElementInfo

        fin = time.monotonic() + 5.0
        while not (nuevas := [h for h in self.ventanas() if h not in antes]):
            if time.monotonic() >= fin:
                return
            time.sleep(0.3)
        aviso = UIAWrapper(UIAElementInfo(nuevas[0]))
        if len(nuevas) != 1 or aviso.element_info.automation_id != "NTMessageBox":
            return
        time.sleep(0.5)
        texto = (self._uno(aviso, automation_id="txtScrollBar").element_info.name or "").strip()
        if texto != _AVISO_RECONECTAR:
            raise CambioInesperado(f"NinjaTrader avisó: {texto}")
        self._uno(aviso, automation_id="NTMessageBoxOKButton", control_type="Button").invoke()
        time.sleep(1.0)

    def _riesgo(self, combo: Any) -> str:
        """Vacío solo si no hay nada elegido ni texto a la vista."""
        if combo.iface_selection.GetCurrentSelection().Length == 1:
            return self._elegido(combo)
        return self._valor(combo)

    # --- Piezas comunes

    def _grilla(self, pantalla: str) -> Any:
        self._exigir_escritura("no se recorre ninguna lista")
        alta = ALTAS[pantalla]
        centro = self._centro()
        # Con la ventana baja, la lista no dibuja todas sus filas.
        if not centro.is_maximized():
            centro.maximize()
            time.sleep(1.0)
        centro.set_focus()
        pestana = self._uno(centro, automation_id=alta.pestana)
        if not pestana.is_selected():
            pestana.select()
            time.sleep(1.5)
        return self._uno(centro, automation_id=alta.grilla)

    def _filas(self, grilla: Any) -> int:
        return int(self._uno(grilla, name="Records", control_type="DataGrid").iface_grid.CurrentRowCount)

    def _abrir_alta(self, pantalla: str, grilla: Any, anotar: Callable[[str], None]) -> Any:
        antes = set(self.ventanas())
        previas = set(self._entradas_visibles())
        self._clic(grilla, lambda: False, derecho=True, niveles=30)
        time.sleep(1.0)
        entradas = [e for clave, e in self._entradas_visibles().items() if clave not in previas]
        anotar("menú: " + "; ".join(self._describir(e) for e in entradas))
        utiles = [e for e in entradas if ALTAS[pantalla].entrada.match((e.element_info.name or "").strip())]
        if len(utiles) != 1:
            if entradas:
                entradas[0].type_keys("{ESC}", set_foreground=False)
            raise ErrorGui(f"no se reconoce la entrada de alta: {len(utiles)} candidatas")
        # Siempre Invoke: al lado hay entradas que borran cuentas y cierran posiciones.
        utiles[0].invoke()
        dialogo = self._reintentar(lambda: self._nueva(antes), 15.0)
        time.sleep(1.0)
        return dialogo

    def _nueva(self, antes: set[int]) -> Any:
        from pywinauto.controls.uiawrapper import UIAWrapper
        from pywinauto.uia_element_info import UIAElementInfo

        nuevas = [h for h in self.ventanas() if h not in antes]
        if len(nuevas) != 1:
            raise ErrorGui(f"se esperaba un diálogo nuevo y hay {len(nuevas)}")
        return UIAWrapper(UIAElementInfo(nuevas[0]))

    def _cancelar(self, dialogo: Any) -> None:
        """El diálogo de estrategias no le pone identificador al botón."""
        try:
            boton = self._uno(dialogo, automation_id="btnCancel", control_type="Button")
        except ErrorGui:
            boton = self._uno(dialogo, name="Cancelar", control_type="Button")
        boton.invoke()
        time.sleep(1.0)

    def _entradas_visibles(self) -> dict[tuple[int, ...], Any]:
        barra = {m.value for m in Menu}
        return {
            tuple(d.element_info.runtime_id): d
            for ventana in self._app.windows()
            for d in ventana.descendants(control_type="MenuItem")
            if d.element_info.automation_id not in barra and d.rectangle().width() > 0
        }

    @staticmethod
    def _valor(d: Any) -> str:
        from pywinauto.uia_defines import NoPatternInterfaceError

        try:
            return str(d.iface_value.CurrentValue or "").strip()
        except NoPatternInterfaceError:
            return str(d.element_info.name or "").strip()

    @staticmethod
    def _escribir(campo: Any, texto: str) -> None:
        campo.set_focus()
        campo.iface_value.SetValue(texto)
        time.sleep(0.3)

    def _elegir_en_arbol(self, dialogo: Any, estrategia: str) -> None:
        """Los elementos del árbol no exponen su nombre: está en un texto hijo."""
        arbol = self._uno(dialogo, automation_id="treeAvailableItems", control_type="Tree")
        carpeta = self._rama(arbol, "SuperBot")
        if not carpeta.is_expanded():
            carpeta.expand()
        self._reintentar(lambda: self._rama(carpeta, estrategia)).iface_selection_item.Select()

        def elegida() -> None:
            nombre = self._valor(self._uno(dialogo, automation_id="NinjaScriptBasePropertyGridEditorName"))
            if nombre != estrategia:
                raise ErrorGui(f"no quedó elegida {estrategia}, sino «{nombre}»")

        self._reintentar(elegida)
        time.sleep(1.0)

    @staticmethod
    def _rama(raiz: Any, nombre: str) -> Any:
        halladas = [
            d
            for d in raiz.descendants(control_type="TreeItem")
            if any((t.element_info.name or "").strip() == nombre for t in d.children(control_type="Text"))
        ]
        if len(halladas) != 1:
            raise ErrorGui(f"se esperaba «{nombre}» en el árbol y hay {len(halladas)}")
        return halladas[0]

    @classmethod
    def _volcar(
        cls, raiz: Any, titulo: str, anotar: Callable[[str], None], sin_cuentas: bool = False
    ) -> None:
        """No lee valores ni nombra opciones de listas: puede haber cuentas."""
        anotar(f"{titulo}: {cls._describir(raiz)}")
        todos = raiz.descendants()[:1500]
        if sin_cuentas:
            for h in todos:
                # El árbol de instrumentos es largo y no hace falta.
                if h.element_info.control_type not in ("ScrollBar", "Thumb", "TreeItem", "DataItem"):
                    anotar(f"{titulo} > {cls._describir(h)}")
            return
        ocultos = {
            tuple(t.element_info.runtime_id)
            for h in todos
            if h.element_info.control_type in ("ComboBox", "ListItem")
            for t in h.descendants()
        }
        for h in todos:
            tipo = h.element_info.control_type
            if tipo in ("ScrollBar", "Thumb"):
                continue
            if tipo in ("ComboBox", "ListItem") or tuple(h.element_info.runtime_id) in ocultos:
                anotar(f"{titulo} > {tipo} (nombre oculto) id={h.element_info.automation_id}")
            else:
                anotar(f"{titulo} > {cls._describir(h)}")
