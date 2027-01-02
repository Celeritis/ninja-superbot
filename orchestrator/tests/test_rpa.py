import itertools
import os
from collections.abc import Callable
from datetime import UTC, datetime, timedelta
from hashlib import sha256
from pathlib import Path
from types import SimpleNamespace
from typing import Any, cast

import pytest
from pydantic import ValidationError

from superbot_rpa.cartera_demo import (
    CARTERA,
    DESDE,
    ENCENDIDO,
    Estrategia,
    Fila,
    por_que_no_ahora,
    reconocer,
)
from superbot_rpa.corridas import (
    COMISION,
    CORRIDAS,
    HORARIO,
    PRIMERA,
    ULTIMA,
    Configuracion,
    Corrida,
    diferencias,
)
from superbot_rpa.ejecutor import Corte, Detenido, Ejecutor
from superbot_rpa.nt_altas import ALTAS, CUENTAS_DEMO, entero, es_dolar
from superbot_rpa.nt_control import PERMITIDAS, CambioInesperado, ErrorGui, Menu, Reaccion
from superbot_rpa.nt_estrategias import GuiEstrategias
from superbot_rpa.nt_importar import _IMPORTADO, _LISTAS, la_unica
from superbot_rpa.nt_log import RegistroAnalizador, RegistroDescarga, RegistroIlegible, RegistroNt
from superbot_rpa.ruedas import RUEDAS, Contrato, Rueda
from superbot_rpa.tareas import Cuenta, Plan, leer_plan

INICIO = datetime(2027, 1, 1, 13, 0, 0)


class Mundo:
    """Doble de NinjaTrader: cada clic escribe en los registros lo que escribe el programa real."""

    def __init__(self, raiz: Path) -> None:
        self.log = raiz / "log"
        self.log.mkdir()
        self.nt = self.log / "log.20270101.00000.txt"
        self.nt.write_text("", encoding="utf-8")
        self.corridas = raiz / "strategyanalyzerlogs"
        self.corridas.mkdir()
        self.bajada = raiz / "descarga.log"
        self.dll = raiz / "c.dll"
        self.dll.write_text("a")
        self.clics: list[str] = []
        self.activas: list[bool] = [False]
        self.antes_del_raton: Callable[[], None] = lambda: None
        self.dialogos: list[str] = []
        self.quieto: list[float] = []
        self.dormidas: Callable[[], None] = lambda: None
        self.ilegible = False
        self.creadas: set[str] = set()
        self.analizador = self.cambia = False
        self.al_clic: Callable[[str], None] = lambda _: None
        self.reloj = datetime.now().timestamp()
        self.notas: list[str] = []
        self.ejecutor = Ejecutor(
            self,
            RegistroNt(self.log, INICIO),
            RegistroDescarga(self.bajada),
            RegistroAnalizador(self.corridas),
            self.dll,
            self.notas.append,
            ahora=lambda: self.reloj,
            dormir=self._dormir,
            carpeta_registro=raiz,
            marcas=raiz / "marcas",
            demo=raiz,
            ruedas=(raiz, raiz / "velas", raiz),
        )
        self.filas: list[Fila] = []
        self.usada: str | None = None
        self.relee = True
        self.aviso = ""
        self.malos: list[str] = []
        self.arranca = self.termina = True
        self.abiertas = {1: "cc"}

    def _dormir(self, s: float) -> None:
        self.reloj += s
        self.dormidas()

    def conexion(self, nombre: str, pri: str, pre: str | None = None, hora: str = "13:30:00") -> None:
        with self.nt.open("a", encoding="utf-8") as f:
            f.write(f"2027-01-01 {hora}:493|1|2|{nombre}: Primary connection={pri}, ")
            f.write(f"Price feed={pre or pri}\n")

    def bajar(self, *mensajes: str) -> None:
        with self.bajada.open("a", encoding="utf-8", newline="") as f:
            f.writelines(f"2027-01-01T16:37:07Z {m}\r\n" for m in mensajes)

    def estrategias_activas(self) -> list[bool]:
        if self.ilegible:
            raise ErrorGui("la lista no cierra")
        return self.activas + [f.activa for f in self.filas]

    def filas_estrategias(self) -> list[Fila]:
        return list(self.filas)

    def cuenta_usada(self, nombre: str, efectivo: int, anotar: Callable[[str], None]) -> str | None:
        return self.usada

    def cargar(
        self, cual: Estrategia, anotar: Callable[[str], None], verificada: Callable[[], None] | None
    ) -> None:
        self.clics.append(f"{'cargar' if verificada else 'ensayar'} {cual}")
        if self.relee and verificada:
            verificada()
        self.al_clic(cual)

    def importar(self, archivo: Path, anotar: Callable[[str], None], por_aceptar: Callable[[], None]) -> None:
        self.clics.append(f"importar {archivo.name}")
        if self.relee:
            por_aceptar()
        self.al_clic("importar")

    def aceptar_importado(self, antes: set[int], anotar: Callable[[str], None]) -> None:
        if self.aviso:
            raise CambioInesperado(self.aviso)

    def cerrar_historial(self) -> None:
        self.clics.append("cerrar")

    def encender(self, cual: Estrategia) -> None:
        self.clics.append(f"encender {cual}")
        self.al_clic(cual)

    def bloqueadas(self) -> list[str]:
        return self.dialogos

    def abrir_editor(self) -> None:
        pass

    def analizador_abierto(self) -> bool:
        return self.analizador

    def elegir(self, menu: Menu, texto: str, raton: Reaccion | None = None) -> None:
        assert (menu, texto) in PERMITIDAS
        if raton is not None:
            self.antes_del_raton()
            if raton():
                return
        self.clics.append(f"{texto} (ratón)" if raton else texto)
        self.al_clic(self.clics[-1])

    def conectar(self, conexion: str, raton: Reaccion | None = None, teclado: bool = False) -> str:
        self.elegir(Menu.CONEXIONES, conexion, raton)
        if teclado:
            self.clics[-1] = f"{conexion} (teclado)"
        return "se pulsó"

    def desconectar(self, conexion: str, raton: Reaccion | None = None) -> str:
        self.elegir(Menu.CONEXIONES, conexion, raton)
        return "submenú=False"

    def compilar(self) -> None:
        self.clics.append("F5")
        self.al_clic("F5")

    def preparar_backtest(self, config: Configuracion) -> None:
        self.clics.append("preparar")

    def diferencias_backtest(self, config: Configuracion) -> list[str]:
        return self.malos

    def ejecutar_backtest(self) -> None:
        self.clics.append("Ejecute")
        if self.arranca:
            (self.corridas / "@@@X_0.cs").write_text("")
        if self.termina:
            (self.corridas / "@@@X_01.xml").write_text("")
        self.al_clic("Ejecute")

    def medir(self, pantalla: str, anotar: Callable[[str], None]) -> None:
        self.clics.append(f"medir {pantalla}")
        anotar("diálogo: Window")
        if self.cambia:
            raise CambioInesperado("la lista pasó de 0 a 1 filas")

    def cuentas_demo(self, anotar: Callable[[str], None]) -> set[str]:
        return self.creadas

    def crear_cuenta(self, nombre: str, efectivo: int, anotar: Callable[[str], None]) -> None:
        self.clics.append(f"crear {nombre} {efectivo}")
        self.al_clic(nombre)

    def quietud(self) -> float:
        return self.quieto.pop(0) if self.quieto else 60.0

    def avisos(self, antes: set[int]) -> list[str]:
        return [v for h, v in self.ventanas().items() if h not in antes and v.startswith("Aviso")]

    def ventanas(self) -> dict[int, str]:
        return self.abiertas

    def correr(self, *tareas: dict[str, str]) -> None:
        self.ejecutor.correr(Plan.model_validate({"nombre": "t", "tareas": tareas}))


@pytest.fixture
def m(tmp_path: Path) -> Mundo:
    return Mundo(tmp_path)


CONECTAR = {"tipo": "conectar", "conexion": "Simulación"}
DESCONECTAR = {"tipo": "desconectar", "conexion": "Simulación"}
HISTORIAL = {"tipo": "historial", "pedido": "prueba"}


def test_conecta_y_espera_las_dos_partes(m: Mundo) -> None:
    def clic(_: str) -> None:
        m.conexion("Simulación", "Connecting")
        m.conexion("Simulación", "Connected")

    m.al_clic = clic
    m.correr(CONECTAR)
    assert m.clics == ["Simulación"]


def test_no_pulsa_si_ya_esta_conectada(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.correr(CONECTAR)
    assert m.clics == []


def test_estado_mixto_no_es_conectada_y_no_se_pulsa(m: Mundo) -> None:
    m.conexion("Simulación", "Connected", "Connection lost")
    with pytest.raises(Detenido, match="está abierta"):
        m.correr(CONECTAR)
    assert m.clics == []


def test_no_conecta_con_reproduccion_abierta(m: Mundo) -> None:
    m.conexion("Reproducción", "Connected")
    with pytest.raises(Detenido, match="Reproducción"):
        m.correr(CONECTAR)
    assert m.clics == []


def test_fallo_de_acceso_no_reintenta(m: Mundo) -> None:
    def clic(_: str) -> None:
        m.conexion("Simulación", "Connecting")
        with m.nt.open("a", encoding="utf-8") as f:
            f.write("2027-01-01 13:31:00:591|0|2|Simulación:  (Logon failed)\n")
        m.conexion("Simulación", "Disconnected")

    m.al_clic = clic
    with pytest.raises(Detenido, match="fallo de acceso"):
        m.correr(CONECTAR)
    assert len(m.clics) == 1


def test_sin_respuesta_se_detiene(m: Mundo) -> None:
    with pytest.raises(Detenido, match="60 s"):
        m.correr(CONECTAR)
    assert m.clics == ["Simulación", "Simulación (ratón)", "Simulación (teclado)"]


def test_el_raton_entra_solo_si_no_hubo_reaccion(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.al_clic = lambda t: m.conexion("Simulación", "Disconnected") if "ratón" in t else None
    m.correr(DESCONECTAR)
    assert m.clics == ["Simulación", "Simulación (ratón)"]


def test_reaccion_lenta_no_se_pulsa_dos_veces(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.al_clic = lambda _: m.conexion("Simulación", "Disconnecting")
    with pytest.raises(Detenido, match="60 s"):
        m.correr(DESCONECTAR)
    assert m.clics == ["Simulación"]


def test_no_repite_el_clic_si_se_activo_una_estrategia(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.al_clic = lambda _: m.activas.append(True)
    with pytest.raises(Corte):
        m.correr(DESCONECTAR)
    assert m.clics == ["Simulación"]


def test_reaccion_justo_antes_del_raton_no_se_revierte(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.antes_del_raton = lambda: m.conexion("Simulación", "Disconnected")
    m.correr(DESCONECTAR)
    assert m.clics == ["Simulación"]


def _seguir(m: Mundo, *tareas: dict[str, str]) -> int:
    return m.ejecutor.correr(Plan.model_validate({"nombre": "t", "seguir": True, "tareas": tareas}))


def test_plan_de_prueba_sigue_tras_un_fallo(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.al_clic = lambda t: m.bajar("INICIO pedido_prueba.txt | 1 tramos", "FIN") if "historial" in t else None
    assert _seguir(m, {"tipo": "compilar"}, HISTORIAL) == 1
    assert any("compilar: FALLÓ" in n for n in m.notas)
    assert "historial: BIEN" in m.notas[-1]


def test_plan_de_prueba_corta_si_falta_seguridad(m: Mundo) -> None:
    m.al_clic = lambda _: m.activas.append(True)
    with pytest.raises(Corte):
        _seguir(m, {"tipo": "compilar"}, CONECTAR, CONECTAR)
    assert m.clics == ["F5"]


def test_plan_de_prueba_corta_con_un_dialogo(m: Mundo) -> None:
    m.al_clic = lambda _: m.dialogos.append("Centro de Control")
    with pytest.raises(Corte, match="diálogo"):
        _seguir(m, {"tipo": "compilar"}, CONECTAR)
    assert m.clics == ["F5"]


def test_plan_de_prueba_corta_si_no_puede_leer(m: Mundo) -> None:
    m.ilegible = True
    with pytest.raises(Corte, match="no se pudo comprobar"):
        _seguir(m, CONECTAR, CONECTAR)
    assert m.clics == []


def test_plan_de_prueba_corta_si_el_backtest_no_termina(m: Mundo) -> None:
    m.termina = False
    with pytest.raises(Corte, match="termine"):
        _seguir(m, {"tipo": "backtest", "corrida": "ejemplo"}, {"tipo": "compilar"})
    assert "F5" not in m.clics


def test_fallo_de_acceso_previo_no_se_reintenta(m: Mundo) -> None:
    with m.nt.open("a", encoding="utf-8") as f:
        f.write("2027-01-01 13:31:00:591|0|2|Simulación:  (Logon failed)\n")
    m.conexion("Simulación", "Disconnected")
    with pytest.raises(Corte, match="fallo de acceso"):
        m.correr(CONECTAR)
    assert m.clics == []


def test_la_cartera_se_omite_tras_un_fallo(m: Mundo) -> None:
    assert _seguir(m, {"tipo": "compilar"}, C1, {"tipo": "medir", "pantalla": "cuentas"}) == 2
    assert m.clics == ["F5", "medir cuentas"]
    assert not (m.dll.parent / "marcas").exists()


def test_medir_que_cambia_algo_corta(m: Mundo) -> None:
    m.cambia = True
    with pytest.raises(Corte, match="0 a 1"):
        _seguir(m, {"tipo": "medir", "pantalla": "cuentas"}, CONECTAR)
    assert m.clics == ["medir cuentas"]


def test_medir_con_ventana_abierta_corta(m: Mundo) -> None:
    m.ventanas = lambda: {1: "cc", 2: "Nueva estrategia"} if m.clics else {1: "cc"}  # type: ignore[method-assign]
    with pytest.raises(Corte, match="Nueva estrategia"):
        _seguir(m, {"tipo": "medir", "pantalla": "estrategias"}, CONECTAR)
    assert m.clics == ["medir estrategias"]


def test_despues_de_la_cartera_si_puede_seguir(m: Mundo) -> None:
    def clic(texto: str) -> None:
        if texto == "Ejecute":
            _registro(m)
        if texto.startswith("Reproducción"):
            m.conexion("Reproducción", "Connected")

    m.al_clic = clic
    assert _seguir(m, C1, CONECTAR, {"tipo": "conectar", "conexion": "Reproducción"}) == 1


@pytest.mark.parametrize("tarea", [DESCONECTAR, {"tipo": "compilar"}])
def test_no_interrumpe_un_backtest(m: Mundo, tarea: dict[str, str]) -> None:
    m.conexion("Simulación", "Connected")
    (m.corridas / "@@@X_0.cs").write_text("")
    with pytest.raises(Detenido, match="ya hay un backtest"):
        m.correr(tarea)
    assert m.clics == []


def test_eventos_anteriores_al_arranque_no_cuentan(m: Mundo) -> None:
    m.conexion("Reproducción", "Connected", hora="12:00:00")
    m.ejecutor.comprobar()
    assert RegistroNt(m.log, INICIO).eventos() == []


@pytest.mark.parametrize("tarea", [CONECTAR, DESCONECTAR, HISTORIAL, {"tipo": "compilar"}])
def test_estrategia_activa_bloquea_todo(m: Mundo, tarea: dict[str, str]) -> None:
    m.activas = [False, True]
    with pytest.raises(Detenido, match="estrategia activada"):
        m.correr(tarea)
    assert m.clics == []


def test_conexion_desconocida_bloquea(m: Mundo) -> None:
    m.conexion("Mi cuenta real", "Connected")
    with pytest.raises(Detenido, match="no es de prueba"):
        m.correr(CONECTAR)
    assert m.clics == []


def test_historial_completo(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.al_clic = lambda _: m.bajar("INICIO pedido_prueba.txt | 8 tramos", "OK a | 5 | b", "VACIO c", "FIN")
    m.correr(HISTORIAL)
    assert "terminada, 1 tramos nuevos, 1 vacíos" in m.notas[-1]


def test_historial_detenido_es_error(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.al_clic = lambda _: m.bajar("INICIO pedido_prueba.txt | 8 tramos", "DETENIDO por el usuario")
    with pytest.raises(Detenido, match="terminó mal"):
        m.correr(HISTORIAL)


@pytest.mark.parametrize("tarea", [HISTORIAL, DESCONECTAR, {"tipo": "compilar"}])
def test_no_interrumpe_una_descarga(m: Mundo, tarea: dict[str, str]) -> None:
    m.conexion("Simulación", "Connected")
    m.bajar("INICIO pedido_m1.txt | 214 tramos", "OK a")
    with pytest.raises(Detenido, match="descarga en curso"):
        m.correr(tarea)
    assert m.clics == []


def test_descarga_muerta_no_bloquea(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.bajar("INICIO pedido_m1.txt | 214 tramos")
    m.reloj += 3600
    m.al_clic = lambda _: m.conexion("Simulación", "Disconnected")
    m.correr(DESCONECTAR)
    assert m.clics == ["Simulación"]


def test_linea_a_medio_escribir_no_cuenta(m: Mundo) -> None:
    m.bajada.write_bytes(b"2027-01-01T16:37:07Z INICIO p.txt | 8 tramos\r\n2027-01-01T16:37:07Z FI")
    assert RegistroDescarga(m.bajada).cantidad() == 1


def test_descarga_con_fallos_no_es_exito(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.al_clic = lambda _: m.bajar("INICIO pedido_prueba.txt | 8 tramos", "FALLO x", "FIN")
    with pytest.raises(Detenido, match="incompleta"):
        m.correr(HISTORIAL)


def test_sin_registro_no_se_pulsa_nada(m: Mundo) -> None:
    m.nt.unlink()
    with pytest.raises(RegistroIlegible):
        m.correr(CONECTAR)
    assert m.clics == []


def test_formato_desconocido_no_se_ignora(m: Mundo) -> None:
    m.nt.write_text("2027-01-01 13:30:00|Simulación: Primary connection=Connected\n", encoding="utf-8")
    with pytest.raises(RegistroIlegible):
        m.ejecutor.comprobar()


def test_corrida_fallida_no_se_repite(m: Mundo) -> None:
    m.arranca = m.termina = False
    with pytest.raises(Detenido, match="ver arrancar"):
        m.correr(C1)
    m.clics.clear()
    m.arranca = m.termina = True
    with pytest.raises(Detenido, match="ya se intentó"):
        m.correr(C1)
    assert m.clics == []


def test_no_ejecuta_encima_de_otro_backtest(m: Mundo) -> None:
    (m.corridas / "@@@X_0.cs").write_text("")
    with pytest.raises(Detenido, match="ya hay un backtest"):
        m.correr(C1)
    assert "Ejecute" not in m.clics


def test_compila_cuando_la_dll_se_estabiliza(m: Mundo) -> None:
    m.al_clic = lambda _: os.utime(m.dll, (1, 1))
    m.correr({"tipo": "compilar"})
    assert m.notas[-1].endswith("compilado")


def test_compilar_exige_dll_nueva(m: Mundo) -> None:
    with pytest.raises(Detenido, match="compilar"):
        m.correr({"tipo": "compilar"})


@pytest.mark.parametrize(
    "tarea",
    [
        {"tipo": "conectar", "conexion": "Mi cuenta real"},
        {"tipo": "activar"},
        {"tipo": "historial", "pedido": "ticks"},
        {"tipo": "compilar", "extra": "x"},
    ],
)
def test_lista_cerrada(tarea: dict[str, str]) -> None:
    with pytest.raises(ValidationError):
        Plan.model_validate({"nombre": "t", "tareas": [tarea]})


def test_planes_versionados_son_validos() -> None:
    for ruta in (Path(__file__).parent.parent / "planes").glob("*.json"):
        leer_plan(ruta)


ENCABEZADO = (
    "# instrumento={i};union=UseGlobalSettings/MergeBackAdjusted;horario=" + HORARIO + ";"
    "primera={p};ultima={u};contratos=7;comision=True/" + COMISION + ";"
    "deslizamiento=1;limiteAlTocar=True;detalle=\r\nutc,lado,cantidad,precio,orden\r\n"
)
C1 = {"tipo": "backtest", "corrida": "1"}


def _registro(
    m: Mundo, instrumento: str = "MNQ DEC25", ultima: str = ULTIMA, primera: str = PRIMERA["MNQ"]
) -> None:
    ruta = m.dll.parent / "CarteraRuptura_MNQ_20270101_171530_123.csv"
    ruta.write_text(ENCABEZADO.format(i=instrumento, u=ultima, p=primera), encoding="utf-8")


def test_backtest_de_ejemplo(m: Mundo) -> None:
    m.correr({"tipo": "backtest", "corrida": "ejemplo"})
    assert m.clics == ["preparar", "Ejecute"]


def test_backtest_no_ejecuta_si_la_pantalla_no_coincide(m: Mundo) -> None:
    m.malos = ["Slippage: 0"]
    with pytest.raises(Detenido, match="no coincide: Slippage"):
        m.correr(C1)
    assert "Ejecute" not in m.clics


def test_compilar_y_probar_exige_un_analizador_nuevo(m: Mundo) -> None:
    m.analizador = True
    with pytest.raises(Detenido, match="cerrá el Analizador"):
        m.correr({"tipo": "compilar"}, {"tipo": "backtest", "corrida": "demo-1"})
    assert m.clics == []


def test_medir_solo_anota(m: Mundo) -> None:
    m.correr({"tipo": "medir", "pantalla": "cuentas"}, {"tipo": "medir", "pantalla": "estrategias"})
    assert m.clics == ["medir cuentas", "medir estrategias"]
    assert "  diálogo: Window" in m.notas


@pytest.mark.parametrize(
    ("pantalla", "texto", "sirve"),
    [
        ("cuentas", "Remover cuenta", False),
        ("cuentas", "Conectar cuenta", False),
        ("cuentas", "Agregar fondos de simulación", False),
        ("cuentas", "Restablecer cuenta de simulación", False),
        ("estrategias", "Nueva estrategia...", True),
        ("estrategias", "Estrategia nueva...", True),
        ("cuentas", "Añadir cuenta de simulación", True),
        ("estrategias", "Activar", False),
        ("estrategias", "Cerrar estrategia", False),
    ],
)
def test_entradas_de_alta(pantalla: str, texto: str, sirve: bool) -> None:
    assert bool(ALTAS[pantalla].entrada.match(texto)) is sirve


CREAR = {"tipo": "crear_cuenta", "cuenta": "SimCartera1"}


def test_cuentas_del_plan_y_de_la_pantalla_son_las_mismas() -> None:
    assert {c.value for c in Cuenta} == set(CUENTAS_DEMO)
    with pytest.raises(ValidationError):
        Plan.model_validate({"nombre": "t", "tareas": [{"tipo": "crear_cuenta", "cuenta": "Sim101"}]})


def test_sin_simulacion_no_crea_cuentas(m: Mundo) -> None:
    with pytest.raises(Detenido, match="no está conectada"):
        m.correr(CREAR)
    assert m.clics == []


@pytest.mark.parametrize(
    ("moneda", "sirve"),
    [
        ("Dólar", True),
        ("Dólar estadounidense", True),
        ("US Dollar", True),
        ("UsDollar", True),
        ("USD", True),
        ("Dólar canadiense", False),
        ("Dólar australiano", False),
        ("AUD dollar", False),
        ("Euro", False),
        ("", False),
    ],
)
def test_solo_dolar_estadounidense(moneda: str, sirve: bool) -> None:
    assert es_dolar(moneda) is sirve


def test_no_crea_la_misma_cuenta_dos_veces(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")
    m.correr(CREAR)
    with pytest.raises(Detenido, match="ya se intentó"):
        m.correr(CREAR)
    m.creadas = {"SimCartera1"}
    m.correr(CREAR)
    assert m.clics == ["crear SimCartera1 100000"]


def test_cuenta_que_falla_antes_de_aceptar_se_puede_repetir(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")

    def clic(_: str) -> None:
        raise ErrorGui("la moneda no es dólar")

    m.al_clic = clic
    with pytest.raises(ErrorGui):
        m.correr(CREAR)
    m.al_clic = lambda _: None
    m.correr(CREAR)
    assert len(m.clics) == 2


def test_cuenta_con_resultado_dudoso_corta_y_no_se_repite(m: Mundo) -> None:
    m.conexion("Simulación", "Connected")

    def clic(_: str) -> None:
        raise CambioInesperado("no se sabe si se creó")

    m.al_clic = clic
    with pytest.raises(Corte):
        _seguir(m, CREAR, CREAR)
    with pytest.raises(Detenido, match="ya se intentó"):
        m.correr(CREAR)


def test_verificar_exige_las_tres(m: Mundo) -> None:
    m.creadas = {"SimCartera1", "SimCartera3"}
    with pytest.raises(Detenido, match="SimCartera2"):
        m.correr({"tipo": "verificar_cuentas"})


@pytest.mark.parametrize(
    ("texto", "valor"),
    [
        ("100000", 100000),
        ("100.000", 100000),
        ("100.000,00", 100000),
        ("$100,000.00", 100000),
        ("100000,00", 100000),
        ("10000", 10000),
        ("1.000.000", 1000000),
        ("0", 0),
        ("", None),
        ("abc", None),
    ],
)
def test_entero(texto: str, valor: int | None) -> None:
    assert entero(texto) == valor


def test_lectura_pasajera_se_repite_antes_de_ejecutar(m: Mundo) -> None:
    m.malos = ["comisión: no está en pantalla"]
    m.dormidas = lambda: m.malos.clear()
    m.correr({"tipo": "backtest", "corrida": "ejemplo"})
    assert m.clics == ["preparar", "preparar", "Ejecute"]


def test_backtest_cartera_controla_el_registro(m: Mundo) -> None:
    m.al_clic = lambda _: _registro(m)
    m.correr(C1)
    assert "CarteraRuptura_MNQ" in m.notas[-1]


def test_backtest_cancelado_se_detecta(m: Mundo) -> None:
    m.al_clic = lambda _: _registro(m, ultima="2022-01-03T10:00:00Z")
    with pytest.raises(Detenido, match="ultima=2022"):
        m.correr(C1)


def test_historia_incompleta_se_detecta(m: Mundo) -> None:
    m.al_clic = lambda _: _registro(m, primera="2022-01-03T10:00:00Z")
    with pytest.raises(Detenido, match="primera=2022"):
        m.correr(C1)


def test_backtest_no_se_repite(m: Mundo) -> None:
    _registro(m)
    with pytest.raises(Detenido, match="no se repite"):
        m.correr(C1)
    assert m.clics == []


def test_backtest_sin_arranque_visible_se_detiene(m: Mundo) -> None:
    m.arranca = m.termina = False
    with pytest.raises(Detenido, match="ver arrancar"):
        m.correr(C1)


def test_backtest_sin_fin_se_detiene(m: Mundo) -> None:
    m.termina = False
    with pytest.raises(Detenido, match="que termine"):
        m.correr({"tipo": "backtest", "corrida": "ejemplo"})


def test_ventana_inesperada_se_informa(m: Mundo) -> None:
    def clic(_: str) -> None:
        m.abiertas = {1: "otro título", 2: "Error"}

    m.al_clic = clic
    with pytest.raises(Detenido, match="inesperada"):
        m.correr({"tipo": "backtest", "corrida": "ejemplo"})


def test_configuracion_de_las_seis_corridas() -> None:
    cartera = [CORRIDAS[Corrida(str(n))] for n in range(1, 7)]
    tabla = [(c.estrategia, c.simbolo, c.contratos, c.bolsa) for c in cartera]
    assert tabla == [
        ("CarteraRuptura", "MNQ", 7, None),
        ("CarteraRuidoDia", "MNQ", 4, None),
        ("CarteraCaidas", "MNQ", 3, "NewYork"),
        ("CarteraCaidas", "MES", 4, "NewYork"),
        ("CarteraCaidas", "MYM", 6, "NewYork"),
        ("CarteraCaidas", "NKD", 1, "Tokyo"),
    ]


def test_instrumento_de_otro_vencimiento_no_sirve(m: Mundo) -> None:
    _registro(m, instrumento="MNQ MAR26")
    archivo = next(m.dll.parent.glob("Cartera*.csv"))
    assert diferencias(archivo, CORRIDAS[Corrida.C1]) == ["instrumento=MNQ MAR26"]


def test_la_repeticion_demo_solo_cambia_la_carpeta() -> None:
    for version, n in itertools.product(("demo", "demo2"), range(1, 7)):
        original, demo = CORRIDAS[Corrida(str(n))], CORRIDAS[Corrida(f"{version}-{n}")]
        assert demo.carpeta == f"{original.carpeta}-{version}"
        distintos = {(a, b) for a, b in zip(original.ajustes, demo.ajustes, strict=True) if a != b}
        assert [b.valor for _, b in distintos] == [demo.carpeta]


def test_la_marca_original_no_bloquea_la_repeticion(m: Mundo) -> None:
    m.arranca = m.termina = False
    for corrida in ("1", "demo-1"):
        with pytest.raises(Detenido, match="ver arrancar"):
            m.correr({"tipo": "backtest", "corrida": corrida})
    assert m.clics.count("Ejecute") == 2


RUIDO, RUPTURA, CAIDAS, *_ = ENCENDIDO
ENCENDER = [{"tipo": "encender", "estrategia": str(c)} for c in ENCENDIDO[:3]]


def _cargadas(m: Mundo) -> None:
    m.activas = []
    marcas = m.bajada.parent / "marcas"
    marcas.mkdir(exist_ok=True)
    for c in CARTERA:
        (marcas / f"cargada-{c}").touch()
    m.filas = [Fila(c, True, False) for c in CARTERA]


class Demo:
    """Lo que escriben las estrategias encendidas, una vez por minuto."""

    def __init__(self, m: Mundo) -> None:
        self.m = m
        self.evento = "inicio en vivo; estrategia 0; cuenta 0"
        self.cambios: dict[str, str] = {}
        self.mudas: set[str] = set()
        _cargadas(m)
        m.conexion("Simulación", "Connected")
        m.reloj = (DESDE + timedelta(minutes=1)).timestamp()
        m.al_clic = self.encendida
        m.dormidas = self.minuto

    def encendida(self, texto: str) -> None:
        cual = Estrategia(texto)
        self.m.filas = [Fila(f.cual, True, f.activa or f.cual is cual) for f in self.m.filas]
        with (self.m.bajada.parent / f"eventos_{cual}.csv").open("a") as f:
            f.write(f"2027-01-03T23:02:00Z,{self.evento}\n")

    def minuto(self) -> None:
        for f in self.m.filas:
            if f.cual and f.activa and f.cual not in self.mudas:
                carga = CARTERA[f.cual]
                estado = {
                    "contrato": f"{carga.simbolo} MAR27",
                    "escrito": datetime.fromtimestamp(self.m.reloj, UTC).strftime("%Y-%m-%dT%H:%M:%SZ"),
                    "opera": "si",
                    "motivo": "",
                    "estrategia": "0",
                    "cuenta": "0",
                    "contratos": str(carga.contratos),
                } | self.cambios
                ruta = self.m.bajada.parent / f"estado_{f.cual}.txt"
                ruta.write_text("".join(f"{k}={v}\n" for k, v in estado.items()))


def test_enciende_las_tres_de_a_una_con_quince_minutos(m: Mundo) -> None:
    Demo(m)
    inicio = m.reloj
    m.correr(*ENCENDER)
    assert m.clics == [f"encender {c}" for c in ENCENDIDO[:3]]
    assert m.reloj - inicio >= 3 * 900
    # Repetir el arranque no vuelve a tocar nada.
    m.correr(*ENCENDER)
    assert len(m.clics) == 3


@pytest.mark.parametrize(
    "cambio",
    [
        {"opera": "no", "motivo": "falta historia"},
        {"cuenta": "4"},
        {"contratos": "1"},
        {"contrato": "MNQ DEC26"},
    ],
)
def test_si_una_no_queda_bien_no_sigue(m: Mundo, cambio: dict[str, str]) -> None:
    Demo(m).cambios = cambio
    with pytest.raises(Corte):
        m.correr(*ENCENDER)
    assert m.clics == [f"encender {RUIDO}"]


@pytest.mark.parametrize("evento", ["no opera: falta historia", "otra cosa"])
def test_sin_inicio_en_vivo_no_sigue(m: Mundo, evento: str) -> None:
    Demo(m).evento = evento
    with pytest.raises(Detenido, match="no opera: falta|600 s"):
        m.correr(*ENCENDER)
    assert len(m.clics) == 1


def test_diferencia_pasajera_reinicia_los_quince_minutos(m: Mundo) -> None:
    demo = Demo(m)
    inicio = m.reloj
    minuto = m.dormidas

    def dormida() -> None:
        demo.cambios = {"cuenta": "4"} if 600 < m.reloj - inicio < 700 else {}
        minuto()

    m.dormidas = dormida
    m.correr(*ENCENDER)
    assert m.reloj - inicio >= 700 + 3 * 900


def test_la_anterior_que_deja_de_escribir_frena(m: Mundo) -> None:
    demo = Demo(m)

    def clic(texto: str) -> None:
        demo.encendida(texto)
        if texto == RUPTURA:
            demo.mudas.add(RUIDO)

    m.al_clic = clic
    with pytest.raises(Corte, match="RuidoDia_MNQ no actualiza"):
        m.correr(*ENCENDER)
    assert m.clics[-1] == f"encender {RUPTURA}"


def test_la_anterior_apagada_frena(m: Mundo) -> None:
    demo = Demo(m)

    def clic(texto: str) -> None:
        demo.encendida(texto)
        if texto == RUPTURA:
            m.filas[0] = Fila(RUIDO, True, False)

    m.al_clic = clic
    with pytest.raises(Corte, match="RuidoDia_MNQ no figura activada"):
        m.correr(*ENCENDER)
    assert m.clics[-1] == f"encender {RUPTURA}"


def test_relanzar_tras_un_fallo_no_enciende_la_siguiente(m: Mundo) -> None:
    demo = Demo(m)
    demo.cambios = {"cuenta": "4"}
    with pytest.raises(Corte):
        m.correr(*ENCENDER)
    demo.cambios = {}
    demo.minuto()
    with pytest.raises(Corte, match="no completó sus 15 minutos"):
        m.correr(*ENCENDER)
    assert len(m.clics) == 1


def test_si_se_enciende_otra_fila_corta_enseguida(m: Mundo) -> None:
    demo = Demo(m)
    inicio = m.reloj
    m.al_clic = lambda _: demo.encendida(Estrategia.CAIDAS_MES)
    with pytest.raises(Corte, match="activada"):
        m.correr(*ENCENDER)
    assert m.reloj - inicio < 10


def test_lectura_pasajera_no_frena_el_control(m: Mundo) -> None:
    demo = Demo(m)
    minuto = m.dormidas
    veces = itertools.count()

    def dormida() -> None:
        m.ilegible = bool(demo.m.clics) and next(veces) % 200 == 100
        minuto()

    m.dormidas = dormida
    m.correr(*ENCENDER)
    assert len(m.clics) == 3


@pytest.mark.parametrize("cambio", [{"cuenta": ""}, {"escrito": "2027-01-03T23:59:00Z"}])
def test_estado_dudoso_frena(m: Mundo, cambio: dict[str, str]) -> None:
    Demo(m).cambios = cambio
    with pytest.raises(Corte, match="no se entiende|futura"):
        m.correr(*ENCENDER)


def test_enciende_las_cinco_si_el_plan_las_trae(m: Mundo) -> None:
    Demo(m)
    usadas: list[str] = []

    def usada(nombre: str, *_: object) -> str | None:
        usadas.append(nombre)
        return None

    m.cuenta_usada = usada  # type: ignore[method-assign,assignment]
    m.correr(*ENCENDER)
    # Las tres de MNQ ya andaban: el plan de cinco suma solo las otras dos, con sus datos controlados.
    cinco = [{"tipo": "encender", "estrategia": str(c)} for c in ENCENDIDO]
    with pytest.raises(Corte, match="no pasaron todavía el control"):
        m.correr(*cinco)
    assert len(m.clics) == 3
    for contrato in Contrato:
        (m.bajada.parent / "marcas" / f"controlada-{contrato}").touch()
    m.correr(*cinco)
    assert m.clics == [f"encender {c}" for c in ENCENDIDO]
    assert usadas == ["SimCartera2", "SimCartera1", "SimCartera3"]


def test_una_activa_que_no_encendio_el_rpa_frena(m: Mundo) -> None:
    Demo(m)
    m.filas[3] = Fila(Estrategia.CAIDAS_MES, True, True)
    with pytest.raises(Corte, match="activada"):
        m.correr(*ENCENDER)
    assert m.clics == []


def test_encendida_y_apagada_despues_no_se_repite(m: Mundo) -> None:
    Demo(m)
    m.correr(*ENCENDER)
    _cargadas(m)
    with pytest.raises(Corte, match="ya se encendió"):
        m.correr(*ENCENDER)
    assert len(m.clics) == 3


def test_cuenta_usada_impide_encender(m: Mundo) -> None:
    Demo(m)
    m.usada = "PnL realizado: 35"
    with pytest.raises(Corte, match="recién creada"):
        m.correr(*ENCENDER)
    assert m.clics == []


def test_fallo_antes_de_la_casilla_se_puede_repetir(m: Mundo) -> None:
    demo = Demo(m)

    def falla(_: str) -> None:
        raise ErrorGui("deshabilitada")

    m.al_clic = falla
    with pytest.raises(ErrorGui):
        m.correr(*ENCENDER)
    m.al_clic = demo.encendida
    m.correr(*ENCENDER)
    # Tres intentos fallidos y después una sola vez cada una.
    assert m.clics == [f"encender {c}" for c in (RUIDO, RUIDO, RUIDO, *ENCENDIDO[:3])]


@pytest.mark.parametrize("filas", [[], [Fila(RUIDO, False, False)], [Fila(RUIDO, True, False)] * 2])
def test_fila_ausente_ajena_o_repetida_no_se_enciende(m: Mundo, filas: list[Fila]) -> None:
    Demo(m)
    m.filas = filas
    with pytest.raises(Corte):
        m.correr(*ENCENDER)
    assert m.clics == []


@pytest.mark.parametrize(
    ("utc", "sirve"),
    [
        ("2027-01-02T23:30:00+00:00", False),
        ("2027-01-03T22:59:00+00:00", False),
        ("2027-01-03T23:00:00+00:00", True),
        ("2027-01-04T20:59:00+00:00", True),
        ("2027-01-04T21:30:00+00:00", False),
        ("2027-01-04T23:10:00+00:00", True),
        ("2027-01-08T21:00:00+00:00", False),
        ("2027-01-10T23:30:00+00:00", False),
    ],
)
def test_ventana_de_encendido(utc: str, sirve: bool) -> None:
    assert (por_que_no_ahora(datetime.fromisoformat(utc)) is None) is sirve


@pytest.mark.parametrize(
    "tareas", [ENCENDER[:1], ENCENDER[::-1], [CONECTAR, *ENCENDER], [*ENCENDER[:2], ENCENDER[1]]]
)
def test_plan_de_encendido_cerrado(tareas: list[dict[str, str]]) -> None:
    with pytest.raises(ValidationError):
        Plan.model_validate({"nombre": "t", "tareas": tareas})
    with pytest.raises(ValidationError):
        Plan.model_validate({"nombre": "t", "tareas": ENCENDER, "seguir": True})


def test_el_plan_no_empieza_si_no_entra_antes_del_cierre() -> None:
    tarde = datetime(2027, 1, 4, 18, 0, tzinfo=UTC)
    assert por_que_no_ahora(tarde) is None
    assert por_que_no_ahora(tarde, todo_el_plan=True) is not None


CARGAR = {"tipo": "cargar_estrategia", "estrategia": str(RUIDO)}


def _para_cargar(m: Mundo) -> None:
    m.activas = []
    m.conexion("Simulación", "Connected")
    m.creadas = set(CUENTAS_DEMO)
    m.al_clic = lambda c: m.filas.append(Fila(Estrategia(c), True, False))


def test_carga_una_vez(m: Mundo) -> None:
    _para_cargar(m)
    m.correr(CARGAR)
    m.correr(CARGAR)
    assert m.clics == [f"cargar {RUIDO}"]
    m.filas = []  # NinjaTrader perdió la fila al cerrarse
    m.correr(CARGAR)
    assert len(m.clics) == 2


def test_fila_que_no_cargo_el_rpa_no_se_da_por_buena(m: Mundo) -> None:
    _para_cargar(m)
    m.filas = [Fila(RUIDO, True, False)]
    with pytest.raises(Corte, match="no comprobó"):
        m.correr(CARGAR)


def test_carga_aceptada_y_no_vista_no_se_repite(m: Mundo) -> None:
    _para_cargar(m)
    m.al_clic = lambda _: None
    for _ in range(2):
        with pytest.raises(Corte):
            m.correr(CARGAR)
    assert len(m.clics) == 1


@pytest.mark.parametrize(
    "fila", [None, Fila(None, False, False), Fila(RUIDO, False, False), Fila(RUIDO, True, True)]
)
def test_carga_que_no_queda_como_se_esperaba_corta(m: Mundo, fila: Fila | None) -> None:
    _para_cargar(m)
    m.al_clic = lambda _: m.filas.extend([fila] if fila else [])
    with pytest.raises(Corte):
        m.correr(CARGAR)


def test_reconoce_filas() -> None:
    celdas = {"Estrategia": "CarteraCaidas", "Instrumento": "MES MAR27", "Cuenta": "SimCartera3"}
    assert reconocer(celdas, False) == Fila(Estrategia.CAIDAS_MES, True, False)
    assert reconocer(celdas | {"Cuenta": "Otra"}, False) == Fila(Estrategia.CAIDAS_MES, False, False)
    assert reconocer(celdas | {"Instrumento": "MES DEC26"}, False).cual is None


def test_cartera_cumple_lo_pedido() -> None:
    assert [(c.simbolo, c.contratos, c.cuenta, c.dias) for c in CARTERA.values()] == [
        ("MNQ", 4, "SimCartera2", 80),
        ("MNQ", 7, "SimCartera1", 200),
        ("MNQ", 3, "SimCartera3", 420),
        ("MES", 4, "SimCartera3", 420),
        ("MYM", 6, "SimCartera3", 420),
    ]
    assert all(str(k) == f"{c.estrategia}_{c.simbolo}" for k, c in CARTERA.items())


def test_fila_aceptada_y_no_anotada_se_confirma(m: Mundo) -> None:
    """01/01/2027: Ruptura se aceptó y la lectura de la lista falló después."""
    _para_cargar(m)
    clic = m.al_clic

    def ilegible(texto: str) -> None:
        clic(texto)
        m.ilegible = True

    m.al_clic = ilegible
    with pytest.raises(Corte):
        m.correr(CARGAR)
    m.ilegible = False
    m.correr(CARGAR)
    assert len(m.clics) == 1
    assert (m.bajada.parent / "marcas" / f"cargada-{RUIDO}").exists()


def test_alta_que_se_cerro_sin_releer_no_se_confirma(m: Mundo) -> None:
    _para_cargar(m)
    clic = m.al_clic

    def se_cerro(texto: str) -> None:
        clic(texto)
        raise CambioInesperado("la ventana de alta se cerró antes de tiempo")

    m.relee = False
    m.al_clic = se_cerro
    with pytest.raises(Corte):
        m.correr(CARGAR)
    with pytest.raises(Corte, match="no comprobó"):
        m.correr(CARGAR)


class Nodo:
    def __init__(self, auto_id: str, tipo: str, valor: str = "", *hijos: "Nodo") -> None:
        self.element_info = SimpleNamespace(automation_id=auto_id, control_type=tipo)
        self.valor, self.hijos = valor, hijos
        self.padre: Nodo | None = None
        for h in hijos:
            h.padre = self

    def parent(self) -> "Nodo | None":
        return self.padre

    def descendants(self) -> "list[Nodo]":
        return [n for h in self.hijos for n in (h, *h.descendants())]


class GuiFalsa(GuiEstrategias):
    def __init__(self, grilla: Nodo) -> None:
        self.grilla = grilla

    def estrategias_activas(self) -> list[bool]:
        ids = ((n, n.element_info.automation_id) for n in self.grilla.descendants())
        return [n.valor == "True" for n, auto_id in ids if "Activado" in auto_id]

    def _centro(self) -> Any:
        return None

    @staticmethod
    def _uno(raiz: Any, *, control_type: str | None = None, **criterio: str) -> Any:
        return GuiFalsa.raiz

    @staticmethod
    def _valor(d: Any) -> str:
        return str(d.valor)

    def _prendida(self, celda: Any) -> bool:
        return bool(celda.valor == "True")

    raiz: Any = None


def _renglon(estrategia: str, instrumento: str, cuenta: str, activa: str) -> Nodo:
    celdas = {"Estrategia": estrategia, "Instrumento": instrumento, "Cuenta": cuenta, "Activado": activa}
    return Nodo("", "DataItem", "", *(Nodo(f"RecordRow0_{k}", "Custom", v) for k, v in celdas.items()))


def test_dos_filas_con_el_mismo_numero_no_se_mezclan() -> None:
    """NinjaTrader numera RecordRow0 a todas las filas."""
    grilla = Nodo(
        "grdStrategies",
        "Custom",
        "",
        _renglon("CarteraRuidoDia", "MNQ MAR27", "SimCartera2", "False"),
        _renglon("CarteraRuptura", "MNQ MAR27", "SimCartera1", "True"),
        _renglon("CarteraCaidas", "MES MAR27", "SimCartera1", "False"),
    )
    GuiFalsa.raiz = grilla
    assert GuiFalsa(grilla).filas_estrategias() == [
        Fila(RUIDO, True, False),
        Fila(RUPTURA, True, True),
        Fila(Estrategia.CAIDAS_MES, False, False),
    ]


IMPORTAR = {"tipo": "importar_rueda", "contrato": "MES 03-27"}


@pytest.fixture(autouse=True)
def _rueda_de_prueba(monkeypatch: pytest.MonkeyPatch) -> None:
    huella = sha256(b"velas").hexdigest()
    monkeypatch.setitem(
        cast(dict[Contrato, Rueda], RUEDAS), Contrato.MES, Rueda(("20261217", "20261218"), huella)
    )


def _para_importar(m: Mundo) -> Path:
    raiz = m.bajada.parent
    (raiz / "MES 03-27.Last.txt").write_text("velas")
    velas = raiz / "velas" / "MES 03-27"
    velas.mkdir(parents=True)
    (velas / "20261216.Last.ncd").write_text("a")
    return velas


def test_importa_una_sola_vez(m: Mundo) -> None:
    velas = _para_importar(m)

    def clic(_: str) -> None:
        (velas / "20261218.ncd").write_text("x")

    m.al_clic = clic
    m.correr(IMPORTAR)
    m.correr(IMPORTAR)
    assert m.clics == ["importar MES 03-27.Last.txt", "cerrar"]


@pytest.mark.parametrize("archivo", [None, "20261230.Last.ncd", "20261216.Last.ncd"])
def test_importacion_dudosa_corta_y_no_se_repite(m: Mundo, archivo: str | None) -> None:
    velas = _para_importar(m)
    m.al_clic = lambda _: None if archivo is None else _escribir(velas / archivo)
    for _ in range(2):
        with pytest.raises(Corte):
            m.correr(IMPORTAR)
    assert len(m.clics) == 1


def _escribir(ruta: Path) -> None:
    ruta.write_text("otra cosa")


@pytest.mark.parametrize("borra", [False, True])
def test_importacion_que_toca_otra_rueda_avisa(m: Mundo, borra: bool) -> None:
    velas = _para_importar(m)

    def clic(_: str) -> None:
        otra = velas / "20261216.Last.ncd"
        if borra:
            otra.unlink()
        else:
            _escribir(otra)
        _escribir(velas / "20261218.Last.ncd")

    m.al_clic = clic
    with pytest.raises(Corte, match="otras ruedas"):
        m.correr(IMPORTAR)
    copias = list(m.bajada.parent.glob("velas_MES 03-27_*/20261216.Last.ncd"))
    assert [c.read_text() for c in copias] == ["a"]


@pytest.mark.parametrize(
    ("texto", "sirve"),
    [
        ("2520 registros de datos MES 03-27 importado con éxito", True),
        ("2.520 registros de datos 2.520 importado con éxito.", True),
        ("Importación de datos históricos. Por favor, compruebe el registro de errores adicionales", False),
    ],
)
def test_aviso_de_importacion(texto: str, sirve: bool) -> None:
    assert bool(_IMPORTADO.search(texto)) is sirve


def test_importacion_con_otro_aviso_corta(m: Mundo) -> None:
    velas = _para_importar(m)
    m.al_clic = lambda _: _escribir(velas / "20261218.Last.ncd")
    m.aviso = "compruebe el registro"
    for _ in range(2):
        with pytest.raises(Corte):
            m.correr(IMPORTAR)
    assert len(m.clics) == 1


def test_no_importa_un_archivo_cambiado(m: Mundo) -> None:
    _para_importar(m)
    (m.bajada.parent / "MES 03-27.Last.txt").write_text("otras")
    with pytest.raises(Detenido, match="no es el que se controló"):
        m.correr(IMPORTAR)
    assert m.clics == []


@pytest.mark.parametrize(
    ("lista", "opciones", "elegida"),
    [
        (
            "FormatSelector",
            [
                "NinjaTrader.NinjaScript.ImportTypes.TextImportTypeBeginningOfBar",
                "NinjaTrader.NinjaScript.ImportTypes.TextImportType",
                "NinjaTrader.NinjaScript.ImportTypes.TickDataImportType",
            ],
            1,
        ),
        ("DataTypeSelector", ["Ask", "Bid", "Last"], 2),
    ],
)
def test_opciones_de_importar(lista: str, opciones: list[str], elegida: int) -> None:
    assert la_unica(opciones, _LISTAS[lista]) == opciones[elegida]
    with pytest.raises(ErrorGui):
        la_unica(["otra"], _LISTAS[lista])


# --- Una persona mueve el mouse o escribe mientras corre


def test_estorbo_en_la_carga_se_repite_sin_duplicar(m: Mundo) -> None:
    _para_cargar(m)
    m.relee = False

    def estorbo(c: str) -> None:
        m.relee = True
        m.al_clic = lambda c: m.filas.append(Fila(Estrategia(c), True, False))
        raise ErrorGui("alguien movió el ratón")

    m.al_clic = estorbo
    m.correr(CARGAR)
    assert m.clics == [f"cargar {RUIDO}"] * 2
    assert m.filas == [Fila(RUIDO, True, False)]


def test_espera_la_calma_antes_de_empezar(m: Mundo) -> None:
    _para_cargar(m)
    m.quieto = [0.5] * 30
    antes = m.reloj
    m.correr(CARGAR)
    assert m.reloj - antes >= 30
    assert any("alguien está usando" in n for n in m.notas)


def test_sin_calma_no_toca_nada(m: Mundo) -> None:
    _para_cargar(m)
    m.quietud = lambda: 0.0  # type: ignore[method-assign]
    with pytest.raises(Detenido, match="media hora"):
        m.correr(CARGAR)
    assert m.clics == []


def test_dialogo_de_una_persona_se_espera(m: Mundo) -> None:
    _para_cargar(m)

    def abre(_: str) -> None:
        m.al_clic = lambda c: m.filas.append(Fila(Estrategia(c), True, False))
        m.dialogos = ["cc"]
        cierre = m.reloj + 20
        m.dormidas = lambda: m.dialogos.clear() if m.reloj >= cierre else None
        raise ErrorGui("otra cosa tapa la lista")

    m.al_clic = abre
    antes = m.reloj
    m.correr(CARGAR)
    assert m.clics == [f"cargar {RUIDO}"] * 2
    assert m.reloj - antes >= 20


def test_aceptada_con_duda_lo_resuelve_la_lista(m: Mundo) -> None:
    _para_cargar(m)

    def duda(c: str) -> None:
        m.filas.append(Fila(Estrategia(c), True, False))
        raise CambioInesperado("no se sabe si se cargó")

    m.al_clic = duda
    m.correr(CARGAR)
    assert m.clics == [f"cargar {RUIDO}"]

    m.filas.clear()

    def nada(_: str) -> None:
        raise CambioInesperado("no se sabe si se cargó")

    m.al_clic = nada
    with pytest.raises(Corte, match="no aparece"):
        m.correr(CARGAR)
    assert len(m.clics) == 2


ENSAYO = {"tipo": "ensayar_carga", "estrategia": str(RUIDO)}


def test_el_ensayo_no_deja_nada(m: Mundo) -> None:
    _para_cargar(m)
    m.al_clic = lambda _: None
    m.correr(ENSAYO)
    assert m.clics == [f"ensayar {RUIDO}"]
    assert not (m.bajada.parent / "marcas").exists()
    m.al_clic = lambda c: m.filas.append(Fila(Estrategia(c), True, False))
    with pytest.raises(Corte, match="cambió durante"):
        m.correr(ENSAYO)


def _plan_completo() -> list[dict[str, str]]:
    cargas = [{"tipo": "cargar_estrategia", "estrategia": str(c)} for c in ENCENDIDO[:3]]
    return [CONECTAR, {"tipo": "verificar_cuentas"}, *cargas, *ENCENDER]


def test_un_arranque_repone_lo_que_falta_y_espera_las_20(m: Mundo) -> None:
    demo = Demo(m)
    m.creadas = set(CUENTAS_DEMO)
    m.reloj = (DESDE - timedelta(minutes=25)).timestamp()
    perdida = m.filas.pop(1)
    encendidas: list[float] = []

    def clic(texto: str) -> None:
        if m.clics[-1].startswith("cargar"):
            m.filas.append(perdida)
            return
        encendidas.append(m.reloj)
        demo.encendida(texto)

    m.al_clic = clic
    m.correr(*_plan_completo())
    assert m.clics == [f"cargar {perdida.cual}", *(f"encender {c}" for c in ENCENDIDO[:3])]
    assert encendidas[0] >= DESDE.timestamp()


def test_el_arranque_unico_no_se_adelanta_de_mas(m: Mundo) -> None:
    Demo(m)
    m.reloj = (DESDE - timedelta(hours=5)).timestamp()
    with pytest.raises(Corte, match="fuera de la autorización"):
        m.correr(*_plan_completo())
    assert m.clics == []


def test_con_una_encendida_no_se_carga_otra(m: Mundo) -> None:
    Demo(m)
    m.creadas = set(CUENTAS_DEMO)
    m.correr(*ENCENDER)
    m.clics.clear()
    m.filas = [f for f in m.filas if f.cual is not RUPTURA]
    with pytest.raises(Corte, match="ya hay una estrategia encendida"):
        m.correr(*_plan_completo())
    assert m.clics == []


def test_la_preparacion_va_completa_o_no_va() -> None:
    plan = _plan_completo()
    Plan.model_validate({"nombre": "t", "tareas": plan})
    for malo in (plan[1:], plan[:4] + plan[5:], [*ENCENDER, *plan[:5]], [*plan, CARGAR]):
        with pytest.raises(ValidationError):
            Plan.model_validate({"nombre": "t", "tareas": malo})


def test_un_aviso_al_encender_corta_aunque_alguien_lo_cierre(m: Mundo) -> None:
    demo = Demo(m)

    def lo_cierran() -> None:
        demo.minuto()
        if m.reloj > DESDE.timestamp() + 75:
            m.dialogos.clear()

    def clic(texto: str) -> None:
        demo.encendida(texto)
        m.dialogos = ["cc"]
        m.dormidas = lo_cierran

    m.al_clic = clic
    with pytest.raises(Corte, match="diálogo abierto"):
        m.correr(*ENCENDER)
    assert m.clics == [f"encender {RUIDO}"]


def test_una_ventana_durante_el_control_corta_en_el_acto(m: Mundo) -> None:
    demo = Demo(m)

    def clic(texto: str) -> None:
        demo.encendida(texto)
        m.abiertas = {1: "cc", 2: "Cuenta 12345678"}

    m.al_clic = clic
    antes = m.reloj
    with pytest.raises(Corte, match="quedó abierta una ventana.*Cuenta …"):
        m.correr(*ENCENDER)
    assert m.reloj - antes < 30


@pytest.mark.parametrize("tarea", [CARGAR, ENSAYO])
def test_alta_aceptada_por_una_persona_corta(m: Mundo, tarea: dict[str, str]) -> None:
    _para_cargar(m)
    m.relee = False

    def acepto_otro(_: str) -> None:
        m.filas.append(Fila(None, False, False))
        raise ErrorGui("el diálogo ya no está")

    m.al_clic = acepto_otro
    with pytest.raises(Corte, match="cambió sin que"):
        m.correr(tarea)
    assert len(m.clics) == 1


def test_un_aviso_de_ninjatrader_no_se_espera(m: Mundo) -> None:
    _para_cargar(m)

    def avisa(c: str) -> None:
        m.filas.append(Fila(Estrategia(c), True, False))
        m.abiertas = {1: "cc", 2: "Aviso: sin permiso"}

    m.al_clic = avisa
    with pytest.raises(Corte, match="NinjaTrader avisó"):
        m.correr(CARGAR)


def test_el_control_que_falta_se_sabe_antes_de_encender(m: Mundo) -> None:
    Demo(m)
    m.creadas = set(CUENTAS_DEMO)
    cinco = [{"tipo": t, "estrategia": str(c)} for t in ("cargar_estrategia", "encender") for c in ENCENDIDO]
    with pytest.raises(Corte, match="no pasaron todavía el control"):
        m.correr(CONECTAR, {"tipo": "verificar_cuentas"}, *cinco)
    assert m.clics == []


@pytest.mark.parametrize("tarea", [CARGAR, ENSAYO])
def test_alta_abierta_que_una_persona_acepta_despues(m: Mundo, tarea: dict[str, str]) -> None:
    _para_cargar(m)
    m.relee = False

    def queda_abierta(_: str) -> None:
        m.abiertas = {1: "cc", 2: "Estrategias"}
        raise ErrorGui("no se pudo cancelar")

    def la_aceptan() -> None:
        if 2 in m.abiertas:
            m.abiertas = {1: "cc"}
            m.filas.append(Fila(RUIDO, True, False))

    m.al_clic, m.dormidas = queda_abierta, la_aceptan
    with pytest.raises(Corte, match="cambió sin que"):
        m.correr(tarea)
    assert len(m.clics) == 1


def test_ventana_que_no_se_puede_leer_corta(m: Mundo) -> None:
    _para_cargar(m)

    def avisos(antes: set[int]) -> list[str]:
        if antes:
            raise ErrorGui("se cerró")
        return []

    def clic(c: str) -> None:
        m.filas.append(Fila(Estrategia(c), True, False))
        m.abiertas = {1: "cc", 2: "Error"}

    m.avisos, m.al_clic = avisos, clic  # type: ignore[method-assign]
    with pytest.raises(Corte, match="no se pudo leer: Error"):
        m.correr(CARGAR)


def test_un_aviso_ya_abierto_impide_empezar(m: Mundo) -> None:
    Demo(m)
    m.abiertas = {1: "cc", 2: "Aviso: conexión perdida"}
    with pytest.raises(Corte, match="conexión perdida"):
        m.correr(*ENCENDER)
    assert m.clics == []
