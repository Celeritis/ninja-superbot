"""Ejecuta un plan. Comprueba la seguridad antes de cada clic y se detiene en el primer desvío."""

import hashlib
import re
import shutil
import time
from collections import Counter
from collections.abc import Callable, Container, Sequence
from datetime import UTC, datetime
from pathlib import Path

from .cartera_demo import (
    CARPETA_DEMO,
    CARTERA,
    DESDE,
    ENCENDIDO,
    Estrategia,
    Fila,
    RegistroDemo,
    escrito,
    por_que_no_ahora,
)
from .corridas import CORRIDAS, Configuracion, Corrida, diferencias, registros
from .nt_control import CambioInesperado, ErrorGui, Gui, Menu, Reaccion
from .nt_log import RegistroAnalizador, RegistroDescarga, RegistroIlegible, RegistroNt
from .ruedas import ARCHIVOS, RESPALDOS, RUEDAS, VELAS, Contrato
from .tareas import (
    Backtest,
    CargarEstrategia,
    Compilar,
    Conectar,
    Conexion,
    CrearCuenta,
    Cuenta,
    Desconectar,
    Encender,
    EnsayarCarga,
    Historial,
    ImportarRueda,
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
ESPERA_EN_VIVO_S = 600.0
MINUTOS_BUENOS_S = 900.0
LIMITE_ESTABLE_S = 2400.0
CONTROL_FILAS_S = 60.0
ESPERA_LECTURA_S = 60.0
ESPERA_IGUAL_S = 180.0  # la cuenta puede tardar en alcanzar a la estrategia
ESTADO_VIEJO_S = 300.0  # se escribe con cada vela de 1 minuto
ESPERA_IMPORTAR_S = 120.0
QUIETO_S = 15.0
CALMA_S = 5.0  # sin mouse ni teclado antes de empezar un paso
LIMITE_CALMA_S = 1800.0
INTENTOS_PASO = 3
ESPERA_VENTANA_S = 180.0  # para que una persona cierre lo que abrió
ESPERA_APERTURA_S = 7200.0
# Se pueden repetir: miran antes si ya están hechos, y una marca impide hacerlos dos veces.
REPETIBLES = (VerificarCuentas, CargarEstrategia, EnsayarCarga, Encender, Medir)
FALLO_ACCESO = "fallo de acceso: cerrá NinjaTrader, abrilo, iniciá sesión y volvé a lanzar el RPA"
_PEDIDOS = {
    Pedido.PRUEBA: ("SuperBot historial: 1 - prueba", "pedido_prueba.txt", 300.0),
    Pedido.M1: ("SuperBot historial: 2 - velas de 1 minuto", "pedido_m1.txt", 3600.0),
}


def _iguales(estado: dict[str, str]) -> bool:
    """La cuenta tiene lo mismo que la estrategia. Un dato que falta es un error, no una igualdad."""
    try:
        return int(estado["cuenta"]) == int(estado["estrategia"])
    except (KeyError, ValueError) as e:
        raise Corte(f"no se entiende la posición del estado: {e}") from e


RECONSTRUIDAS = {Estrategia.CAIDAS_MES: Contrato.MES, Estrategia.CAIDAS_MYM: Contrato.MYM}


class Detenido(Exception):
    """El RPA no puede seguir sin riesgo. El mensaje es para René."""


class Corte(Detenido):
    """Falta una condición de seguridad: no se sigue ni siquiera en un plan de prueba."""


class SinLeer(Corte):
    """La pantalla no dejó comprobar la seguridad."""


class Ocupada(SinLeer):
    """Hay un diálogo abierto en NinjaTrader: puede ser de una persona."""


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
        demo: Path = CARPETA_DEMO,
        ruedas: tuple[Path, Path, Path] = (ARCHIVOS, VELAS, RESPALDOS),
    ) -> None:
        # Solo un plan de encendido admite estrategias activas, y únicamente las que encendió el RPA.
        self.enciende = False
        self._demo = RegistroDemo(demo)
        self._archivos, self._velas, self._respaldos = ruedas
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
        self.enciende = plan.enciende
        prepara = self.enciende and any(isinstance(t, CargarEstrategia) for t in plan.tareas)
        if self.enciende and (motivo := self._fuera_de_hora(todo_el_plan=True)):
            # El domingo se puede lanzar antes: prepara todo y espera las 20:00 para encender.
            if not (prepara and 0 < self._falta_para_abrir() <= ESPERA_APERTURA_S):
                raise Corte(motivo)
        if self.enciende:
            # Mejor saberlo antes de encender la primera.
            for t in plan.tareas:
                if isinstance(t, Encender):
                    self._exigir_controlada(t.estrategia)
        self.comprobar()
        self._anotar("comprobación inicial correcta")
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
                resultado = self._insistir(tarea)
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

    def _insistir(self, tarea: Tarea) -> str:
        """Si alguien estorbó, espera la calma y repite el paso entero, mirando de nuevo la pantalla."""
        if not isinstance(tarea, REPETIBLES):
            if isinstance(tarea, Conectar):
                self._esperar_calma()  # un segundo clic podría desconectar: no se repite
            return self._una(tarea)
        if isinstance(tarea, Encender):
            self._esperar_apertura()
        intento = 1
        while True:
            self._esperar_calma()
            try:
                return self._una(tarea)
            except (Detenido, RegistroIlegible, CambioInesperado) as e:
                # Lo demás no lo arregla repetir, o no se sabe qué quedó hecho.
                if not isinstance(e, SinLeer) or intento >= INTENTOS_PASO:
                    raise
                motivo = str(e)
            except Exception as e:  # noqa: BLE001 - la pantalla también falla con errores COM
                if intento >= INTENTOS_PASO:
                    raise
                motivo = f"{type(e).__name__}: {e}"
            self._anotar(f"  intento {intento} de {INTENTOS_PASO}: {motivo}; se espera y se repite")
            self._sin_dialogos()
            intento += 1

    def _esperar_calma(self) -> None:
        inicio, avisado = self._ahora(), False
        while self._gui.quietud() < CALMA_S:
            if self._ahora() - inicio >= LIMITE_CALMA_S:
                raise Detenido("el mouse o el teclado no dejaron de usarse en media hora")
            if not avisado and self._ahora() - inicio > CALMA_S + 1:
                avisado = True
                self._anotar("  alguien está usando la máquina; espero a que termine")
            self._dormir(1.0)
        if avisado:
            self._anotar("  la máquina quedó libre; sigo")

    def _sin_dialogos(self) -> None:
        """Da tiempo a que una persona cierre el diálogo que haya abierto. Si no, el intento lo dirá."""
        fin = self._ahora() + ESPERA_VENTANA_S
        while self._gui.bloqueadas() and self._ahora() < fin:
            self._dormir(2.0)

    def _falta_para_abrir(self) -> float:
        return DESDE.timestamp() - self._ahora()

    def _esperar_apertura(self) -> None:
        if (falta := self._falta_para_abrir()) <= 0:
            return
        self._anotar(f"  todo preparado; faltan {falta / 60:.0f} minutos para las 20:00, espero")
        while (falta := self._falta_para_abrir()) > 0:
            self._dormir(min(falta, 60.0))

    @staticmethod
    def _queda_cartera(tareas: Sequence[Tarea]) -> bool:
        """Las corridas de la cartera se hacen una sola vez y solo si todo lo anterior salió bien."""
        return any(isinstance(t, Backtest) and CORRIDAS[t.corrida].es_cartera for t in tareas)

    def comprobar(self) -> None:
        """Ninguna estrategia activa y ninguna conexión fuera de Simulación y Reproducción."""
        self.comprobar_conexiones()
        try:
            avisos = self._gui.avisos(set())
            bloqueadas = self._gui.bloqueadas()
            activas = self._gui.estrategias_activas()
            filas = self._gui.filas_estrategias() if self.enciende and any(activas) else []
        except Exception as e:  # noqa: BLE001 - sin lectura no hay seguridad, sea cual sea el error
            raise SinLeer(f"no se pudo comprobar la pantalla: {type(e).__name__}: {e}") from e
        if avisos:
            raise Corte(f"NinjaTrader tiene un aviso abierto: {'; '.join(avisos)}")
        if bloqueadas:
            raise Ocupada(f"hay un diálogo abierto en NinjaTrader sobre: {', '.join(bloqueadas)}")
        if any(activas) and not (self.enciende and self._son_las_encendidas(filas, sum(activas))):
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
                    self._sin_ventanas_nuevas(ventanas)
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
            case CargarEstrategia():
                return self._cargar(tarea.estrategia)
            case EnsayarCarga():
                return self._ensayar_carga(tarea.estrategia)
            case Encender():
                return self._encender(tarea.estrategia)
            case ImportarRueda():
                return self._importar(tarea.contrato)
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
            self._sin_ventanas_nuevas(ventanas)
        self.comprobar()
        return "creada"

    def _fila(self, cual: Estrategia) -> Fila | None:
        """La fila de esa estrategia, comprobada; None si no está cargada."""
        propias = [f for f in self._gui.filas_estrategias() if f.cual is cual]
        if len(propias) > 1:
            raise Corte(f"{cual} está cargada {len(propias)} veces")
        if propias and not propias[0].cuenta_correcta:
            raise Corte(f"{cual} no está en {CARTERA[cual].cuenta}")
        return propias[0] if propias else None

    def _cargar(self, cual: Estrategia) -> str:
        self.comprobar()
        if not self._lista(Conexion.SIMULACION):
            raise Detenido("Simulación no está conectada")
        cuenta = CARTERA[cual].cuenta
        intento, cargada = self._marca(f"cargar-{cual}"), self._marca(f"cargada-{cual}")
        # Se escribe entre la relectura completa del alta y el OK.
        aceptada = self._marca(f"aceptada-{cual}")
        if self._fila(cual):
            if not cargada.exists() and aceptada.exists():
                # Sus parámetros se comprobaron; faltaba verla en la lista.
                self.comprobar()
                cargada.touch()
                return f"ya estaba cargada en {cuenta}; quedó confirmada"
            if not cargada.exists():
                raise Corte(f"{cual} ya está en la lista, pero el RPA no comprobó sus parámetros")
            return f"ya estaba cargada en {cuenta}"
        # NinjaTrader pierde las filas al cerrarse: una que se vio cargada se puede cargar de nuevo.
        if intento.exists() and not cargada.exists():
            raise Corte(f"{cual} ya se intentó cargar y no se la vio en la lista; revisala antes de repetir")
        if cuenta not in self._gui.cuentas_demo(lambda _: None):
            raise Detenido(f"no aparece la cuenta {cuenta}")
        previas = self._gui.filas_estrategias()
        if any(f.activa for f in previas):
            raise Corte(f"falta cargar {cual} y ya hay una estrategia encendida; no se carga nada")
        filas = len(previas)
        ventanas = self._gui.ventanas()
        self._marcas.mkdir(parents=True, exist_ok=True)
        cargada.unlink(missing_ok=True)
        aceptada.unlink(missing_ok=True)
        intento.touch()
        try:
            self._gui.cargar(cual, self._sangria, lambda: aceptada.touch())
        except CambioInesperado as e:
            if not aceptada.exists() or any(h not in ventanas for h in self._gui.ventanas()):
                raise Corte(str(e)) from e
            # Se aceptó con todo comprobado: lo que pasó después lo dice la lista.
            self._anotar(f"  {e}; se mira la lista")
        except Exception as e:
            # Una persona pudo aceptar el alta a medio completar.
            self._sin_ventanas_nuevas(ventanas)
            self._exigir_lista_igual(previas, e)
            intento.unlink()  # no se llegó a aceptar
            raise
        finally:
            self._sin_ventanas_nuevas(ventanas)
        self.comprobar()
        if self._fila(cual) is None or len(self._gui.filas_estrategias()) != filas + 1:
            raise Corte(f"{cual} se aceptó, pero no aparece en la lista como se esperaba")
        cargada.touch()
        return f"cargada en {cuenta}, apagada"

    def _exigir_lista_igual(self, antes: Sequence[Fila], causa: Exception) -> None:
        fin = self._ahora() + ESPERA_LECTURA_S
        while True:
            try:
                igual = Counter(self._gui.filas_estrategias()) == Counter(antes)
                break
            except Exception as e:  # noqa: BLE001 - sin lectura no se sabe si quedó algo cargado
                if self._ahora() >= fin:
                    raise Corte(f"{causa}; y no se pudo leer si quedó algo cargado: {e}") from causa
                self._dormir(5.0)
        if not igual:
            raise Corte(
                f"la lista de estrategias cambió sin que el RPA aceptara; revisala: {causa}"
            ) from causa

    def _ensayar_carga(self, cual: Estrategia) -> str:
        """Todo el alta menos el OK: la lista tiene que quedar igual."""
        self.comprobar()
        antes, ventanas = self._gui.filas_estrategias(), self._gui.ventanas()
        try:
            self._gui.cargar(cual, self._sangria, None)
        except CambioInesperado as e:
            raise Corte(str(e)) from e
        except Exception as e:
            self._sin_ventanas_nuevas(ventanas)
            self._exigir_lista_igual(antes, e)
            raise
        finally:
            self._sin_ventanas_nuevas(ventanas)
        self.comprobar()
        if Counter(self._gui.filas_estrategias()) != Counter(antes):
            raise Corte("la lista de estrategias cambió durante el ensayo; revisala")
        return f"alta de {cual} completada, releída y cancelada"

    def _importar(self, contrato: Contrato) -> str:
        """Una rueda reconstruida. El control de lo importado se hace aparte, por lectura."""
        self.comprobar()
        if self._abierta(Conexion.REPRODUCCION):
            raise Detenido("Reproducción está abierta")
        self._sin_descarga()
        self._sin_backtest(LIMITE_BACKTEST_S)
        rueda, archivo, carpeta = (
            RUEDAS[contrato],
            self._archivos / f"{contrato}.Last.txt",
            self._velas / contrato,
        )
        marca, hecha = self._marca(f"importar-{contrato}.intentada"), self._marca(f"importada-{contrato}")
        if hecha.exists():
            return "ya estaba importada"
        if marca.exists():
            raise Corte(f"la importación de {contrato} ya se intentó y no se la vio terminar; revisala")
        if hashlib.sha256(archivo.read_bytes()).hexdigest() != rueda.huella:
            raise Detenido("el archivo a importar no es el que se controló")
        antes, ventanas = self._foto_velas(carpeta), self._gui.ventanas()
        copia = self._respaldos / f"velas_{contrato}_{datetime.now():%Y%m%d_%H%M%S}_antes_importar"
        shutil.copytree(carpeta, copia)
        for nombre, (_, bytes_) in antes.items():
            if (copia / nombre).stat().st_size != bytes_:
                raise Detenido(f"la copia previa de {nombre} no coincide")
        self._anotar(f"  copia previa: {copia}, {len(antes)} archivos")
        self._marcas.mkdir(parents=True, exist_ok=True)
        try:
            self._gui.importar(archivo, self._sangria, lambda: marca.touch())
        except CambioInesperado as e:
            raise Corte(str(e)) from e
        except Exception:
            self._sin_ventanas_nuevas(ventanas)
            raise
        previo, desde = antes, self._ahora()

        def quieto() -> bool:
            """Cambió la rueda importada y la carpeta lleva unos segundos sin moverse."""
            nonlocal previo, desde
            actual = self._foto_velas(carpeta)
            if actual != previo:
                previo, desde = actual, self._ahora()
            cambiaron = [n for n, f in actual.items() if antes.get(n) != f]
            return any(rueda.dias[1] in n for n in cambiaron) and self._ahora() - desde >= QUIETO_S

        try:
            self._esperar(quieto, ESPERA_IMPORTAR_S, f"ver cambiar las velas de {contrato}")
        except Detenido as e:
            raise Corte(f"{e}; ventanas: {', '.join(self._gui.ventanas().values())}") from e
        cambiados = sorted(n for n in antes.keys() | previo.keys() if antes.get(n) != previo.get(n))
        if ajenos := [n for n in cambiados if not any(d in n for d in rueda.dias)]:
            raise Corte(f"también cambiaron otras ruedas: {', '.join(ajenos[:5])}")
        try:
            self._gui.aceptar_importado(set(ventanas), self._sangria)
        except ErrorGui as e:
            raise Corte(f"la importación de {contrato} cambió las velas, pero: {e}") from e
        if len(self._gui.ventanas()) <= len(ventanas) + 1:
            self._gui.cerrar_historial()
        self._sin_ventanas_nuevas(ventanas)
        hecha.touch()
        self.comprobar()
        return "importada; falta controlarla por lectura"

    @staticmethod
    def _foto_velas(carpeta: Path) -> dict[str, tuple[int, int]]:
        return {
            str(p.relative_to(carpeta)): (p.stat().st_mtime_ns, p.stat().st_size)
            for p in carpeta.rglob("*")
            if p.is_file()
        }

    def _sin_ventanas_nuevas(self, antes: Container[int], espera: bool = True) -> None:
        """Una ventana ajena tiene tiempo para cerrarse; un aviso de NinjaTrader corta siempre."""
        fin = self._ahora() + (ESPERA_VENTANA_S if espera else 0)
        avisado = False
        while nuevas := {h: v for h, v in self._gui.ventanas().items() if h not in antes}:
            # Un título podría traer un número de cuenta.
            titulos = ", ".join(re.sub(r"\w*\d{4,}\w*", "…", v) for v in nuevas.values())
            try:
                avisos = self._gui.avisos(set(self._gui.ventanas()) - set(nuevas))
            except Exception as e:  # noqa: BLE001 - pudo ser un aviso que alguien cerró
                raise Corte(f"apareció una ventana y no se pudo leer: {titulos}") from e
            if avisos:
                raise Corte(f"NinjaTrader avisó: {'; '.join(avisos)}")
            if self._ahora() >= fin:
                raise Corte(f"quedó abierta una ventana; cerrala sin aceptar: {titulos}")
            if not avisado:
                avisado = True
                self._anotar(f"  apareció una ventana, espero que se cierre: {titulos}")
            self._dormir(2.0)

    def _marca(self, nombre: str) -> Path:
        return self._marcas / nombre

    def _marca_encendida(self, cual: Estrategia) -> Path:
        return self._marca(f"encender-{cual}.intentada")

    def _fuera_de_hora(self, todo_el_plan: bool = False) -> str | None:
        return por_que_no_ahora(datetime.fromtimestamp(self._ahora(), UTC), todo_el_plan)

    def _son_las_encendidas(self, filas: Sequence[Fila], activas: int) -> bool:
        prendidas = [f for f in filas if f.activa]
        return len(prendidas) == activas and all(
            f.cual in ENCENDIDO and f.cuenta_correcta and self._marca_encendida(f.cual).exists()
            for f in prendidas
        )

    def _exigir_controlada(self, cual: Estrategia) -> None:
        """MES y MYM: la marca la pone el control por lectura de la rueda importada, no el RPA."""
        if cual in RECONSTRUIDAS and not self._marca(f"controlada-{RECONSTRUIDAS[cual]}").exists():
            raise Corte(f"los datos importados de {RECONSTRUIDAS[cual]} no pasaron todavía el control")

    def _encender(self, cual: Estrategia) -> str:
        carga = CARTERA[cual]
        if motivo := self._fuera_de_hora():
            raise Corte(motivo)
        self.comprobar()
        if not self._lista(Conexion.SIMULACION) or self._abierta(Conexion.REPRODUCCION):
            raise Corte("tiene que estar conectada Simulación, y ninguna otra")
        self._sin_descarga()
        self._sin_backtest(LIMITE_BACKTEST_S)
        fila = self._fila(cual)
        if fila is None or not self._marca(f"cargada-{cual}").exists():
            raise Corte(f"{cual} no está cargada por el RPA")
        self._exigir_controlada(cual)
        self._exigir_anteriores(cual)
        buena = self._marca(f"buena-{cual}")
        if fila.activa:
            if not buena.exists():
                raise Corte(f"{cual} está encendida, pero no completó sus 15 minutos de control")
            self._exigir_sana(cual)
            return "ya estaba encendida y opera"
        marca = self._marca_encendida(cual)
        if marca.exists():
            raise Corte(f"{cual} ya se encendió una vez y está apagada; no se repite sin revisarla")
        # Caídas corre en tres índices con la misma cuenta: solo la primera la encuentra sin usar.
        primera = all(CARTERA[p].cuenta != carga.cuenta for p in ENCENDIDO[: ENCENDIDO.index(cual)])
        if primera and (usada := self._gui.cuenta_usada(carga.cuenta, EFECTIVO_DEMO, self._sangria)):
            raise Corte(f"{carga.cuenta} no está como recién creada: {usada}")
        self.comprobar()
        posicion = self._demo.cantidad(cual)
        ventanas = self._gui.ventanas()
        self._marcas.mkdir(parents=True, exist_ok=True)
        marca.touch(exist_ok=False)
        desde = self._ahora()
        try:
            self._gui.encender(cual)
        except CambioInesperado as e:
            raise Corte(str(e)) from e
        except Exception:
            marca.unlink()  # falló antes de tocar la casilla
            raise
        try:
            return self._vigilar(cual, desde, posicion, set(ventanas))
        except Exception as e:  # noqa: BLE001 - ya se tocó la casilla: nada se repite
            if isinstance(e, Detenido) and not isinstance(e, SinLeer):
                raise
            raise Corte(f"{cual} se encendió, pero no se pudo controlar: {e}") from e

    def _vigilar(self, cual: Estrategia, desde: float, posicion: int, ventanas: set[int]) -> str:
        """Con la casilla ya pulsada, un aviso o una ventana nueva corta en el acto."""
        buena = self._marca(f"buena-{cual}")
        self._dormir(2.0)
        self._controlar(cual, activa=False)
        control = self._ahora()

        def en_vivo() -> bool:
            nonlocal control
            eventos = self._demo.desde(cual, posicion)
            if malos := [e for e in eventos if e.startswith(("no opera", "deja de operar", "detenida"))]:
                raise Corte(f"{cual}: {malos[0]}")
            self._sin_ventanas_nuevas(ventanas, espera=False)
            viva = any(e.startswith("inicio en vivo") for e in eventos)
            if self._ahora() - control >= CONTROL_FILAS_S:
                self._controlar(cual, activa=viva)
                self._exigir_anteriores(cual)
                control = self._ahora()
            return viva

        self._esperar(en_vivo, ESPERA_EN_VIVO_S, f"que {cual} empiece a operar; no se encienden las demás")
        self._anotar(f"  {cual}: inicio en vivo; se la mira {MINUTOS_BUENOS_S / 60:.0f} minutos")
        bueno: float | None = None
        distinta: float | None = None

        def estable() -> bool:
            """Quince minutos seguidos operando y con la cuenta igual a la estrategia."""
            nonlocal bueno, distinta
            en_vivo()
            ahora = self._ahora()
            estado = self._demo.estado(cual)
            if escrito(estado) <= desde:
                if estado and bueno is not None:
                    raise Corte(f"{cual}: el estado volvió atrás")
                return False
            self._exigir_estado(cual, estado, self._ahora())
            if ahora - escrito(estado) > ESTADO_VIEJO_S:
                raise Corte(f"{cual} no actualiza su estado desde {estado.get('escrito')}")
            if not _iguales(estado):
                bueno = None
                distinta = ahora if distinta is None else distinta
                if ahora - distinta >= ESPERA_IGUAL_S:
                    raise Corte(
                        f"{cual}: la cuenta y la estrategia llevan 3 minutos con posiciones distintas"
                    )
                return False
            distinta = None
            bueno = ahora if bueno is None else bueno
            return ahora - bueno >= MINUTOS_BUENOS_S

        self._esperar(estable, LIMITE_ESTABLE_S, f"ver estable a {cual}; no se encienden las demás")
        self._sin_ventanas_nuevas(ventanas, espera=False)
        self._controlar(cual, activa=True)
        self._exigir_anteriores(cual)
        buena.touch()
        return "encendida; 15 minutos operando con la cuenta igual a la estrategia"

    def _controlar(self, cual: Estrategia, activa: bool) -> None:
        """Nada ajeno encendido y, si corresponde, la propia activada. Tolera una lectura fallida."""
        fin = self._ahora() + ESPERA_LECTURA_S
        while True:
            try:
                self.comprobar()
                fila = self._fila(cual)
                break
            except Exception as e:  # noqa: BLE001 - cargando velas, la pantalla también falla con errores COM
                if isinstance(e, Ocupada) or (isinstance(e, Corte) and not isinstance(e, SinLeer)):
                    raise
                if self._ahora() >= fin:
                    raise Corte(f"no se puede leer la lista de estrategias: {e}") from e
                self._dormir(5.0)
        if activa and (fila is None or not fila.activa):
            raise Corte(f"{cual} no figura activada")

    def _exigir_anteriores(self, cual: Estrategia) -> None:
        """Las que se encendieron antes siguen activadas, con su control completo y operando."""
        for previa in ENCENDIDO[: ENCENDIDO.index(cual)]:
            self._controlar(previa, activa=True)
            if not self._marca(f"buena-{previa}").exists():
                raise Corte(f"{previa} no completó sus 15 minutos de control")
            self._exigir_sana(previa)

    @staticmethod
    def _exigir_estado(cual: Estrategia, estado: dict[str, str], ahora: float) -> None:
        carga = CARTERA[cual]
        if escrito(estado) > ahora + 60:
            raise Corte(f"{cual}: el estado tiene una hora futura, {estado.get('escrito')}")
        if estado.get("opera") != "si":
            raise Corte(f"{cual} no opera: {estado.get('motivo') or 'sin motivo'}")
        if not carga.es_instrumento(estado.get("contrato", "")):
            raise Corte(f"{cual} está en el contrato {estado.get('contrato')}")
        if estado.get("contratos") != str(carga.contratos):
            raise Corte(f"{cual} tiene {estado.get('contratos')} contratos")

    def _exigir_sana(self, cual: Estrategia) -> None:
        """Opera, escribe su estado y la cuenta la sigue. Una orden en curso puede tardar en verse."""

        def sana() -> bool:
            estado = self._demo.estado(cual)
            if not estado:
                return False
            self._exigir_estado(cual, estado, self._ahora())
            if self._ahora() - escrito(estado) > ESTADO_VIEJO_S:
                raise Corte(f"{cual} no actualiza su estado desde {estado.get('escrito')}")
            return _iguales(estado)

        self._esperar(sana, ESPERA_IGUAL_S, f"ver bien a {cual}, que ya estaba encendida")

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
            if self._marca_corrida(corrida).exists():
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
            with self._marca_corrida(corrida).open("x", encoding="utf-8") as f:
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

    def _marca_corrida(self, corrida: Corrida) -> Path:
        return self._marcas / f"corrida-{corrida}.intentada"

    def _sin_backtest(self, limite_s: float) -> None:
        if self._analizador.corriendo(self._ahora(), limite_s):
            raise Detenido("ya hay un backtest corriendo")
