"""Ejecuta un plan. Comprueba la seguridad antes de cada clic y se detiene en el primer desvío."""

import time
from collections.abc import Callable, Sequence
from pathlib import Path

from .corridas import CORRIDAS, Configuracion, Corrida, diferencias, registros
from .nt_control import CambioInesperado, ErrorGui, Gui, Menu, Reaccion
from .nt_log import RegistroAnalizador, RegistroDescarga, RegistroIlegible, RegistroNt
from .tareas import (
    Backtest,
    Compilar,
    Conectar,
    Conexion,
    CrearCuenta,
    Cuenta,
    Desconectar,
    Historial,
    Medir,
    Pedido,
    Plan,
    Tarea,
    VerificarCuentas,
)

ESPERA_CONEXION_S = 60.0
ESPERA_INICIO_S = 15.0
ESPERA_REACCION_S = 15.0
LIMITE_BACKTEST_S = 3600.0
INTENTOS_CONFIGURAR = 3
EFECTIVO_DEMO = 100_000
ESPERA_COMPILAR_S = 600.0  # una compilación del 01/01/2027 tardó casi 3 minutos
SILENCIO_DESCARGA_S = 600.0
ESPERA_ARRANQUE_BACKTEST_S = 120.0
ESPERA_REGISTRO_S = 60.0
FALLO_ACCESO = "fallo de acceso: cerrá NinjaTrader, abrilo, iniciá sesión y volvé a lanzar el RPA"
_PEDIDOS = {
    Pedido.PRUEBA: ("SuperBot historial: 1 - prueba", "pedido_prueba.txt", 300.0),
    Pedido.M1: ("SuperBot historial: 2 - velas de 1 minuto", "pedido_m1.txt", 3600.0),
}


class Detenido(Exception):
    """El RPA no puede seguir sin riesgo. El mensaje es para René."""


class Corte(Detenido):
    """Falta una condición de seguridad: no se sigue ni siquiera en un plan de prueba."""


class SinLeer(Corte):
    """La pantalla no dejó comprobar la seguridad."""


class Ejecutor:
    def __init__(
        self,
        gui: Gui,
        registro: RegistroNt,
        descarga: RegistroDescarga,
        analizador: RegistroAnalizador,
        dll_custom: Path,
        anotar: Callable[[str], None],
        ahora: Callable[[], float] = time.time,
        dormir: Callable[[float], None] = time.sleep,
        carpeta_registro: Path | None = None,
        marcas: Path = Path(r"C:\NiSuperbotRPA\work\rpa-nt8\marcas"),
    ) -> None:
        self._marcas = marcas
        self._carpeta = carpeta_registro
        self._gui = gui
        self._registro = registro
        self._descarga = descarga
        self._analizador = analizador
        self._dll = dll_custom
        self._anotar = anotar
        self._ahora = ahora
        self._dormir = dormir

    def correr(self, plan: Plan) -> int:
        """Devuelve cuántas tareas fallaron; sin `seguir`, la primera corta el plan."""
        compila = any(isinstance(t, Compilar) for t in plan.tareas)
        if compila and self._queda_cartera(plan.tareas) and self._gui.analizador_abierto():
            # Un Analizador abierto antes de compilar puede seguir usando la versión anterior.
            raise Detenido("cerrá el Analizador de Estrategia y volvé a lanzar el RPA")
        fallos = 0
        for numero, tarea in enumerate(plan.tareas, 1):
            rotulo = f"{numero}/{len(plan.tareas)} {tarea.tipo}"
            if fallos and self._queda_cartera([tarea]):
                fallos += 1
                self._anotar(f"{rotulo}: OMITIDA, falló una tarea anterior; la corrida no se gastó")
                continue
            self._anotar(f"{rotulo}: empieza")
            try:
                resultado = self._una(tarea)
                # No cuenta como prueba superada: no se pulsó nada.
                titulo = "SIN CAMBIOS" if resultado.startswith("ya estaba") else "BIEN"
                self._anotar(f"{rotulo}: {titulo}, {resultado}")
            except (Corte, RegistroIlegible):
                raise
            except Exception as e:  # noqa: BLE001 - la pantalla también falla con errores COM
                if not plan.seguir:
                    raise
                fallos += 1
                self._anotar(f"{rotulo}: FALLÓ, {type(e).__name__}: {e}")
        self.comprobar()
        return fallos

    @staticmethod
    def _queda_cartera(tareas: Sequence[Tarea]) -> bool:
        """Las corridas de la cartera se hacen una sola vez y solo si todo lo anterior salió bien."""
        return any(isinstance(t, Backtest) and CORRIDAS[t.corrida].es_cartera for t in tareas)

    def comprobar(self) -> None:
        """Ninguna estrategia activa y ninguna conexión fuera de Simulación y Reproducción."""
        self.comprobar_conexiones()
        try:
            bloqueadas = self._gui.bloqueadas()
            activas = self._gui.estrategias_activas()
        except Exception as e:  # noqa: BLE001 - sin lectura no hay seguridad, sea cual sea el error
            raise SinLeer(f"no se pudo comprobar la pantalla: {type(e).__name__}: {e}") from e
        if bloqueadas:
            raise Corte(f"hay un diálogo abierto en NinjaTrader sobre: {', '.join(bloqueadas)}")
        if any(activas):
            raise Corte("hay una estrategia activada en el Centro de Control")

    def comprobar_conexiones(self) -> None:
        permitidas = {c.value for c in Conexion}
        for nombre, evento in self._registro.ultimo_por_conexion().items():
            if nombre not in permitidas and not evento.desconectada:
                raise Corte(f"hay una conexión que no es de prueba: {nombre}")

    def _una(self, tarea: Tarea) -> str:
        match tarea:
            case Conectar():
                return self._conectar(tarea.conexion)
            case Desconectar():
                return self._desconectar(tarea.conexion)
            case Historial():
                return self._historial(tarea.pedido)
            case Medir():
                self.comprobar()
                ventanas = self._gui.ventanas()
                try:
                    self._gui.medir(tarea.pantalla.value, self._sangria)
                except CambioInesperado as e:
                    raise Corte(str(e)) from e
                finally:
                    if nuevas := [v for h, v in self._gui.ventanas().items() if h not in ventanas]:
                        raise Corte(f"quedó abierta una ventana; cerrala sin aceptar: {', '.join(nuevas)}")
                self.comprobar()
                return "pantalla leída; la lista quedó con las mismas filas"
            case CrearCuenta():
                return self._crear_cuenta(tarea.cuenta)
            case VerificarCuentas():
                self.comprobar()
                faltan = {c.value for c in Cuenta} - self._gui.cuentas_demo(self._sangria)
                if faltan:
                    raise Detenido(f"no aparecen: {', '.join(sorted(faltan))}")
                return "están las tres cuentas"
            case Compilar():
                return self._compilar()
            case Backtest():
                return self._backtest(tarea.corrida)

    def _sangria(self, linea: str) -> None:
        self._anotar(f"  {linea}")

    def _crear_cuenta(self, cuenta: Cuenta) -> str:
        self.comprobar()
        if not self._lista(Conexion.SIMULACION):
            raise Detenido("Simulación no está conectada: una cuenta existente podría no verse")
        if cuenta.value in self._gui.cuentas_demo(self._sangria):
            return "ya estaba creada"
        # NinjaTrader puede no mostrarla hasta reconectar: la marca evita crearla dos veces.
        marca = self._marcas / f"{cuenta.value}.intentada"
        if marca.exists():
            raise Detenido(f"{cuenta.value} ya se intentó y no aparece; revisala antes de repetir")
        self._marcas.mkdir(parents=True, exist_ok=True)
        marca.touch(exist_ok=False)
        ventanas = self._gui.ventanas()
        try:
            self._gui.crear_cuenta(cuenta.value, EFECTIVO_DEMO, self._sangria)
        except CambioInesperado as e:
            raise Corte(str(e)) from e
        except Exception:
            # Falló antes de aceptar: no quedó creada.
            marca.unlink()
            raise
        finally:
            if nuevas := [v for h, v in self._gui.ventanas().items() if h not in ventanas]:
                raise Corte(f"quedó abierta una ventana; cerrala sin aceptar: {', '.join(nuevas)}")
        self.comprobar()
        return "creada"

    def _abierta(self, conexion: Conexion) -> bool:
        evento = self._registro.ultimo_por_conexion().get(conexion.value)
        return evento is not None and not evento.desconectada

    def _lista(self, conexion: Conexion) -> bool:
        evento = self._registro.ultimo_por_conexion().get(conexion.value)
        return evento is not None and evento.conectada

    def _esperar(self, listo: Callable[[], bool], limite_s: float, que: str) -> None:
        fin = self._ahora() + limite_s
        while not listo():
            self.comprobar_conexiones()
            if self._ahora() >= fin:
                raise Detenido(f"pasaron {limite_s:.0f} s sin {que}")
            self._dormir(1.0)

    def _pulsar_hasta(
        self,
        pulsar: Callable[[Reaccion | None], None],
        reacciono: Reaccion,
        con_teclado: Callable[[], None] | None = None,
    ) -> None:
        """Invoke y, solo si NinjaTrader no dejó ningún rastro, un clic de ratón y después Enter.

        El mismo clic conecta y desconecta: no se pulsa de nuevo si hubo alguna reacción.
        """
        pulsar(None)
        if self._reacciona(reacciono):
            return
        self._anotar("NinjaTrader no reaccionó; se repite con el ratón")
        pulsar(reacciono)
        self.comprobar()
        if con_teclado is None or self._reacciona(reacciono):
            return
        self._anotar("NinjaTrader no reaccionó; se repite con el teclado")
        con_teclado()
        self.comprobar()

    def _reacciona(self, reacciono: Reaccion) -> bool:
        fin = self._ahora() + ESPERA_REACCION_S
        while self._ahora() < fin:
            if reacciono():
                return True
            self._dormir(1.0)
        self.comprobar()
        return reacciono()

    def _sin_descarga(self) -> None:
        if self._descarga.en_curso(self._ahora(), SILENCIO_DESCARGA_S):
            raise Detenido("hay una descarga en curso")

    def _conectar(self, conexion: Conexion) -> str:
        # El mismo clic conecta y desconecta: nunca pulsar sin conocer el estado.
        self.comprobar()
        if self._lista(conexion):
            return "ya estaba conectada"
        if self._registro.fallo_sin_resolver(conexion.value):
            raise Corte(FALLO_ACCESO)
        for c in Conexion:
            if self._abierta(c):
                raise Detenido(f"{c.value} está abierta; hay que desconectarla antes")
        previos = len(self._registro.eventos())

        def reacciono() -> bool:
            return len(self._registro.eventos()) > previos

        self._pulsar_hasta(
            lambda raton: self._anotar(f"menú: {self._gui.conectar(conexion.value, raton)}"),
            reacciono,
            lambda: self._anotar(f"menú: {self._gui.conectar(conexion.value, reacciono, teclado=True)}"),
        )

        def conecto() -> bool:
            for e in self._registro.eventos()[previos:]:
                if e.conexion == conexion.value and e.fallo_acceso:
                    raise Corte(FALLO_ACCESO)
            return self._lista(conexion)

        self._esperar(conecto, ESPERA_CONEXION_S, f"conectar {conexion.value}")
        self.comprobar()
        return "conectada"

    def _desconectar(self, conexion: Conexion) -> str:
        self.comprobar()
        if not self._abierta(conexion):
            return "ya estaba desconectada"
        self._sin_descarga()
        self._sin_backtest(LIMITE_BACKTEST_S)
        previos = len(self._registro.eventos())
        self._pulsar_hasta(
            lambda raton: self._anotar(f"menú: {self._gui.desconectar(conexion.value, raton)}"),
            lambda: len(self._registro.eventos()) > previos,
        )
        self._esperar(lambda: not self._abierta(conexion), ESPERA_CONEXION_S, f"desconectar {conexion.value}")
        self.comprobar()
        return "desconectada"

    def _historial(self, pedido: Pedido) -> str:
        self.comprobar()
        if not self._lista(Conexion.SIMULACION):
            raise Detenido("Simulación no está conectada")
        self._sin_descarga()
        texto, archivo, limite = _PEDIDOS[pedido]
        posicion = self._descarga.cantidad()
        self._pulsar_hasta(
            lambda raton: self._gui.elegir(Menu.HERRAMIENTAS, texto, raton),
            lambda: self._descarga.cantidad() > posicion,
        )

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
        # Un tramo vacío es normal: un contrato ya vencido no tiene velas. Se informa y se sigue.
        fallidos = [p for p in estado.problemas if not p.startswith("VACIO")]
        if fallidos:
            raise Detenido(f"la descarga quedó incompleta: {len(fallidos)} tramos, p. ej. {fallidos[0]}")
        return f"terminada, {estado.tramos_ok} tramos nuevos, {len(estado.problemas)} vacíos"

    def _compilar(self) -> str:
        self.comprobar()
        self._sin_descarga()
        self._sin_backtest(LIMITE_BACKTEST_S)
        self._gui.abrir_editor()
        self.comprobar()
        antes = previo = self._dll.stat().st_mtime_ns
        self._gui.compilar()

        def estable() -> bool:
            # Cambió y lleva una vuelta sin cambiar: ya no se está escribiendo.
            nonlocal previo
            actual = self._dll.stat().st_mtime_ns
            listo = actual != antes and actual == previo
            previo = actual
            return listo

        self._esperar(
            estable,
            ESPERA_COMPILAR_S,
            "compilar; revisá los errores en el Editor de NinjaScript",
        )
        return "compilado"

    def _backtest(self, corrida: Corrida) -> str:
        config = CORRIDAS[corrida]
        carpeta = self._carpeta or Path(config.carpeta)
        self.comprobar()
        self._sin_backtest(config.limite_s)
        self._sin_descarga()
        if config.es_cartera:
            # Cada corrida se hace una sola vez: repetirla invalidaría la prueba.
            if not carpeta.is_dir():
                raise Detenido(f"no existe la carpeta {carpeta}")
            if registros(carpeta, config):
                raise Detenido(f"la corrida {corrida} ya tiene registro; no se repite")
            if self._marca(corrida).exists():
                raise Detenido(f"la corrida {corrida} ya se intentó; no se repite sin revisarla")
        malos = self._configurar(config)
        if malos:
            raise Detenido("la configuración en pantalla no coincide: " + "; ".join(malos))
        self._anotar(f"configuración verificada: {config.estrategia}, {config.instrumento}")
        self.comprobar()
        self._sin_backtest(config.limite_s)
        ventanas = self._gui.ventanas()
        if config.es_cartera:
            # Antes de ejecutar: si algo falla después, la corrida igual cuenta como hecha.
            self._marcas.mkdir(parents=True, exist_ok=True)
            with self._marca(corrida).open("x", encoding="utf-8") as f:
                f.write(f"{config.estrategia} {config.instrumento}\n")
        arranques = self._analizador.foto("cs")
        finales = self._analizador.foto("xml")
        self._gui.ejecutar_backtest()

        def termino() -> bool:
            return self._analizador.hay_nuevo("xml", finales)

        try:
            self._esperar(
                lambda: self._analizador.hay_nuevo("cs", arranques) or termino(),
                ESPERA_ARRANQUE_BACKTEST_S,
                "ver arrancar el backtest; revisá la pantalla antes de repetirlo",
            )
            self._anotar("el backtest arrancó")
            self._esperar(termino, config.limite_s, "que termine el backtest")
        except Detenido as e:
            # Puede seguir corriendo: nada más se pulsa encima.
            raise Corte(str(e)) from e
        nuevas = [v for h, v in self._gui.ventanas().items() if h not in ventanas]
        if nuevas:
            raise Corte(f"NinjaTrader abrió una ventana inesperada: {', '.join(sorted(nuevas))}")
        if not config.es_cartera:
            return "terminado, NinjaTrader guardó su registro"
        self._esperar(
            lambda: bool(registros(carpeta, config)),
            ESPERA_REGISTRO_S,
            "que aparezca el registro; la corrida terminó, no la repitas",
        )
        archivos = registros(carpeta, config)
        if len(archivos) != 1:
            raise Detenido(f"hay {len(archivos)} registros para la corrida {corrida}")
        malos = diferencias(archivos[0], config)
        if malos:
            raise Detenido("el registro no coincide con lo pedido: " + "; ".join(malos))
        return f"terminado, registro {archivos[0].name}"

    def _configurar(self, config: Configuracion) -> list[str]:
        """Un control puede faltar por un instante. Repetir es seguro: todavía no se ejecutó nada."""
        for intento in range(1, INTENTOS_CONFIGURAR + 1):
            try:
                self._gui.preparar_backtest(config)
                malos = self._gui.diferencias_backtest(config)
                if not malos:
                    return []
            except ErrorGui as e:
                malos = [str(e)]
            self._anotar(f"configurar, intento {intento} de {INTENTOS_CONFIGURAR}: {'; '.join(malos)}")
            self._dormir(2.0)
            self.comprobar()
        return malos

    def _marca(self, corrida: Corrida) -> Path:
        return self._marcas / f"corrida-{corrida}.intentada"

    def _sin_backtest(self, limite_s: float) -> None:
        if self._analizador.corriendo(self._ahora(), limite_s):
            raise Detenido("ya hay un backtest corriendo")
