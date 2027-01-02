"""Cargar y encender las estrategias de la cartera demo. Excepción del ADR 0018 (01/01/2027)."""

import re
import time
from collections.abc import Callable
from typing import Any

from .cartera_demo import CARTERA, ENCENDIDO, Carga, Estrategia, Fila, reconocer
from .nt_control import CambioInesperado, ErrorGui
from .nt_importar import GuiImportar

_CELDA = re.compile(r"^RecordRow\d+_(.*)$")
_ACTIVADO = re.compile(r"^RecordRow\d+_Activado$")


class GuiEstrategias(GuiImportar):
    def filas_estrategias(self) -> list[Fila]:
        return [fila for fila, _ in self._leer_filas()]

    def _leer_filas(self) -> list[tuple[Fila, Any]]:
        """Cada fila con su celda Activado."""
        # Deja la pestaña a la vista y exige la lista completa.
        activas = self.estrategias_activas()
        grilla = self._uno(self._centro(), automation_id="grdStrategies")
        celdas = [d for d in grilla.descendants() if _ACTIVADO.match(d.element_info.automation_id or "")]
        if len(celdas) != len(activas):
            raise ErrorGui(f"la lista de estrategias cambió al leerla: {len(celdas)} filas")
        filas = [(self._renglon(c), c) for c in celdas]
        if sum(f.activa for f, _ in filas) != sum(activas):
            raise ErrorGui("la lista de estrategias cambió al leerla")
        return filas

    def _casilla(self, celda: Any) -> Any:
        return self._uno(celda, automation_id="EnableDisableSingleStrategyCommand", control_type="CheckBox")

    def _prendida(self, celda: Any) -> bool:
        return self._valor(celda).lower() != "false" or self._casilla(celda).get_toggle_state() != 0

    def encender(self, cual: Estrategia) -> None:
        self._exigir_escritura("no se enciende ninguna estrategia")
        if cual not in ENCENDIDO:
            raise ErrorGui(f"{cual} no está autorizada para encenderse")
        propias = [(f, c) for f, c in self._leer_filas() if f.cual is cual]
        if len(propias) != 1:
            raise ErrorGui(f"se esperaba una fila {cual} y hay {len(propias)}")
        fila, celda = propias[0]
        if fila.activa or not fila.cuenta_correcta:
            raise ErrorGui(f"{cual} ya está activada o en otra cuenta")
        # NinjaTrader puede reordenar la lista: se relee el renglón de esta misma casilla, justo antes.
        if self._renglon(celda) != fila:
            raise ErrorGui("la lista de estrategias cambió; no se enciende nada")
        casilla = self._casilla(celda)
        if not casilla.is_enabled():
            raise ErrorGui(f"la casilla de {cual} está deshabilitada")
        try:
            casilla.iface_toggle.Toggle()
        except Exception as e:  # noqa: BLE001 - pudo encenderse igual
            raise CambioInesperado(f"no se sabe si se encendió {cual}: {type(e).__name__}") from e

    def _renglon(self, celda: Any) -> Fila:
        """Lee la fila que contiene ahora esa celda.

        Medido el 01/01/2027: NinjaTrader numera «RecordRow0» a todas las filas.
        """
        if not _ACTIVADO.match(celda.element_info.automation_id or ""):
            raise ErrorGui("la celda Activado ya no está en la lista")
        renglon = celda.parent()
        for _ in range(6):
            if renglon is None or renglon.element_info.control_type == "DataItem":
                break
            renglon = renglon.parent()
        if renglon is None or renglon.element_info.control_type != "DataItem":
            raise ErrorGui("no se reconoce la fila de una estrategia")
        textos: dict[str, str] = {}
        for d in renglon.descendants():
            if hallada := _CELDA.match(d.element_info.automation_id or ""):
                if hallada[1] in textos:
                    raise ErrorGui(f"la fila tiene dos veces la columna {hallada[1]}")
                textos[hallada[1]] = self._valor(d)
        return reconocer(textos, self._prendida(celda))

    def cargar(
        self, cual: Estrategia, anotar: Callable[[str], None], verificada: Callable[[], None] | None
    ) -> None:
        """Completa el alta, la relee, avisa con `verificada` y recién ahí acepta. Queda apagada.

        Sin `verificada` es un ensayo: hace todo lo anterior y cancela.
        """
        carga = CARTERA[cual]
        dialogo = self._abrir_alta("estrategias", self._grilla("estrategias"), anotar)
        ventana = int(dialogo.handle)
        try:
            self._elegir_en_arbol(dialogo, carga.estrategia)
            # La cuenta queda puesta antes del Enter del instrumento, y elegirlo puede cambiar otros campos.
            self._ajustar(dialogo, carga)
            self._instrumento_alta(dialogo, carga, ventana)
            self._ajustar(dialogo, carga)
            # El último campo escrito se guarda al perder el foco.
            aceptar = self._uno(dialogo, automation_id="btnOk", control_type="Button")
            aceptar.set_focus()
            time.sleep(1.0)
            if not aceptar.is_enabled() or not aceptar.has_keyboard_focus():
                raise ErrorGui("el botón OK no quedó activo; el último campo puede no haberse guardado")
            self._releer_en_calma(dialogo, carga)
            leidos = [
                f"{a.auto_id.rpartition('Editor')[2]}={a.valor}" for a in (*carga.ajustes, *carga.exigidos)
            ]
            anotar(f"configuración verificada: {cual}, {carga.instrumento}; {'; '.join(leidos)}")
        except CambioInesperado:
            raise
        except BaseException as e:
            # Antes de cancelar: si cancelar también falla, este motivo no se pierde.
            anotar(f"no se aceptó: {type(e).__name__}: {e}")
            try:
                self._volcar(dialogo, "diálogo", anotar)
            finally:
                self._cancelar(dialogo)
            raise
        if verificada is None:
            self._cancelar(dialogo)
            return
        try:
            verificada()
            aceptar.invoke()
            fin = time.monotonic() + 15.0
            while ventana in self.ventanas() and time.monotonic() < fin:
                time.sleep(0.5)
            cerrada = ventana not in self.ventanas()
        except Exception as e:  # noqa: BLE001 - pudo cargarse igual
            raise CambioInesperado(f"no se sabe si se cargó {cual}: {type(e).__name__}") from e
        if not cerrada:
            raise CambioInesperado("la ventana de alta no se cerró al aceptar")
        time.sleep(1.0)

    def _releer_en_calma(self, dialogo: Any, carga: Carga) -> None:
        """Vale una relectura entera durante la cual nadie tocó mouse ni teclado."""
        fin = time.monotonic() + 60.0
        while time.monotonic() < fin:
            empezo = time.monotonic()
            if malos := self._diferencias_alta(dialogo, carga):
                raise ErrorGui("la configuración en pantalla no coincide: " + "; ".join(malos))
            if self.quietud() > time.monotonic() - empezo:
                return
            time.sleep(1.0)
        raise ErrorGui("alguien usó el mouse o el teclado durante toda la relectura")

    def _ajustar(self, dialogo: Any, carga: Carga) -> None:
        for ajuste in carga.ajustes:
            if self._leer(ajuste, dialogo) != ajuste.valor:
                self._poner(ajuste, dialogo)

    def _instrumento_alta(self, dialogo: Any, carga: Carga, ventana: int) -> None:
        selector = self._uno(dialogo, automation_id="InstrumentSelector")
        caja = self._uno(selector, automation_id="textBox")
        caja.set_focus()
        caja.iface_value.SetValue(carga.instrumento)
        ventanas = set(self.ventanas())
        if not caja.has_keyboard_focus():
            raise ErrorGui("el campo Instrumento no quedó activo; no se envía Enter")
        caja.type_keys("{ENTER}", set_foreground=False)
        time.sleep(1.5)
        if set(self.ventanas()) - ventanas:
            raise CambioInesperado("al elegir el instrumento se abrió otra ventana")
        if ventana not in self.ventanas():
            # Enter pudo aceptar el diálogo a medio completar. Quedaría apagada.
            raise CambioInesperado(
                "la ventana de alta se cerró antes de tiempo; revisá la lista de estrategias"
            )

    def _diferencias_alta(self, dialogo: Any, carga: Carga) -> list[str]:
        malos: list[str] = []
        instrumento = self._valor(self._uno(dialogo, automation_id="InstrumentSelector"))
        if not carga.es_instrumento(instrumento):
            malos.append(f"instrumento: {instrumento or 'vacío'}")
        for ajuste in (*carga.ajustes, *carga.exigidos):
            try:
                actual = self._leer(ajuste, dialogo)
            except ErrorGui:
                actual = "no está en pantalla"
            if actual != ajuste.valor:
                # La cuenta que aparezca puede ser ajena: no se anota.
                visto = "otra" if ajuste.auto_id.endswith("Account") else actual or "vacío"
                malos.append(f"{ajuste.auto_id.rpartition('Editor')[2]}: {visto} (va {ajuste.valor})")
        return malos
