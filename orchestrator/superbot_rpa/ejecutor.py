"""Ejecuta un plan. Comprueba la seguridad antes de cada clic y se detiene en el primer desvío."""

import time
from collections.abc import Callable
from pathlib import Path

from .nt_control import Gui, Menu
from .nt_log import RegistroDescarga, RegistroNt
from .tareas import Compilar, Conectar, Conexion, Desconectar, Historial, Pedido, Plan, Tarea

ESPERA_CONEXION_S = 60.0
ESPERA_INICIO_S = 15.0
ESPERA_COMPILAR_S = 180.0
SILENCIO_DESCARGA_S = 600.0
_PEDIDOS = {
    Pedido.PRUEBA: ("SuperBot historial: 1 - prueba", "pedido_prueba.txt", 300.0),
    Pedido.M1: ("SuperBot historial: 2 - velas de 1 minuto", "pedido_m1.txt", 3600.0),
}


class Detenido(Exception):
    """El RPA no puede seguir sin riesgo. El mensaje es para René."""


class Ejecutor:
    def __init__(
        self,
        gui: Gui,
        registro: RegistroNt,
        descarga: RegistroDescarga,
        dll_custom: Path,
        anotar: Callable[[str], None],
        ahora: Callable[[], float] = time.time,
        dormir: Callable[[float], None] = time.sleep,
    ) -> None:
        self._gui = gui
        self._registro = registro
        self._descarga = descarga
        self._dll = dll_custom
        self._anotar = anotar
        self._ahora = ahora
        self._dormir = dormir

    def correr(self, plan: Plan) -> None:
        for numero, tarea in enumerate(plan.tareas, 1):
            self._anotar(f"{numero}/{len(plan.tareas)} {tarea.tipo}: empieza")
            self._anotar(f"{numero}/{len(plan.tareas)} {tarea.tipo}: {self._una(tarea)}")
        self.comprobar()

    def comprobar(self) -> None:
        """Ninguna estrategia activa y ninguna conexión fuera de Simulación y Reproducción."""
        if any(self._gui.estrategias_activas()):
            raise Detenido("hay una estrategia activada en el Centro de Control")
        permitidas = {c.value for c in Conexion}
        for nombre, evento in self._registro.ultimo_por_conexion().items():
            if nombre not in permitidas and not evento.desconectada:
                raise Detenido(f"hay una conexión que no es de prueba: {nombre}")

    def _una(self, tarea: Tarea) -> str:
        match tarea:
            case Conectar():
                return self._conectar(tarea.conexion)
            case Desconectar():
                return self._desconectar(tarea.conexion)
            case Historial():
                return self._historial(tarea.pedido)
            case Compilar():
                return self._compilar()

    def _abierta(self, conexion: Conexion) -> bool:
        evento = self._registro.ultimo_por_conexion().get(conexion.value)
        return evento is not None and not evento.desconectada

    def _lista(self, conexion: Conexion) -> bool:
        evento = self._registro.ultimo_por_conexion().get(conexion.value)
        return evento is not None and evento.conectada

    def _esperar(self, listo: Callable[[], bool], limite_s: float, que: str) -> None:
        fin = self._ahora() + limite_s
        while not listo():
            if self._ahora() >= fin:
                raise Detenido(f"pasaron {limite_s:.0f} s sin {que}")
            self._dormir(1.0)

    def _sin_descarga(self) -> None:
        if self._descarga.en_curso(self._ahora(), SILENCIO_DESCARGA_S):
            raise Detenido("hay una descarga en curso")

    def _conectar(self, conexion: Conexion) -> str:
        # El mismo clic conecta y desconecta: nunca pulsar sin conocer el estado.
        self.comprobar()
        if self._lista(conexion):
            return "ya estaba conectada"
        for c in Conexion:
            if self._abierta(c):
                raise Detenido(f"{c.value} está abierta; hay que desconectarla antes")
        previos = len(self._registro.eventos())
        self._gui.elegir(Menu.CONEXIONES, conexion.value)

        def conecto() -> bool:
            for e in self._registro.eventos()[previos:]:
                if e.conexion == conexion.value and e.fallo_acceso:
                    raise Detenido(
                        "fallo de acceso: cerrá NinjaTrader, abrilo, iniciá sesión y volvé a lanzar el RPA"
                    )
            return self._lista(conexion)

        self._esperar(conecto, ESPERA_CONEXION_S, f"conectar {conexion.value}")
        self.comprobar()
        return "conectada"

    def _desconectar(self, conexion: Conexion) -> str:
        self.comprobar()
        if not self._abierta(conexion):
            return "ya estaba desconectada"
        self._sin_descarga()
        self._gui.elegir(Menu.CONEXIONES, conexion.value)
        self._esperar(
            lambda: not self._abierta(conexion), ESPERA_CONEXION_S, f"desconectar {conexion.value}"
        )
        return "desconectada"

    def _historial(self, pedido: Pedido) -> str:
        self.comprobar()
        if not self._lista(Conexion.SIMULACION):
            raise Detenido("Simulación no está conectada")
        self._sin_descarga()
        texto, archivo, limite = _PEDIDOS[pedido]
        posicion = self._descarga.cantidad()
        self._gui.elegir(Menu.HERRAMIENTAS, texto)

        def arranco() -> bool:
            estado = self._descarga.desde(posicion, archivo)
            if estado.rechazo:
                raise Detenido(estado.rechazo)
            return estado.iniciada

        self._esperar(arranco, ESPERA_INICIO_S, "que arranque la descarga")
        self._esperar(
            lambda: self._descarga.desde(posicion, archivo).final is not None, limite, "terminar la descarga"
        )
        estado = self._descarga.desde(posicion, archivo)
        if estado.final != "FIN":
            raise Detenido(f"la descarga terminó mal: {estado.final}")
        return f"terminada, {estado.tramos_ok} tramos nuevos, {len(estado.problemas)} con problemas"

    def _compilar(self) -> str:
        self.comprobar()
        self._sin_descarga()
        antes = self._dll.stat().st_mtime_ns
        self._gui.compilar()
        self._esperar(
            lambda: self._dll.stat().st_mtime_ns != antes,
            ESPERA_COMPILAR_S,
            "compilar; revisá los errores en el Editor de NinjaScript",
        )
        return "compilado"
