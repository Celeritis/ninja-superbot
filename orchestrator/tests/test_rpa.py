from collections.abc import Callable
from datetime import datetime
from pathlib import Path

import pytest
from pydantic import ValidationError

from superbot_rpa.ejecutor import Detenido, Ejecutor
from superbot_rpa.nt_control import PERMITIDAS, Menu
from superbot_rpa.nt_log import RegistroDescarga, RegistroNt
from superbot_rpa.tareas import Plan, leer_plan

INICIO = datetime(2027, 1, 1, 13, 0, 0)


class Mundo:
    """Doble de NinjaTrader: cada clic escribe en los registros lo que escribe el programa real."""

    def __init__(self, raiz: Path) -> None:
        self.log = raiz / "log"
        self.log.mkdir()
        self.nt = self.log / "log.20270101.00000.txt"
        self.nt.write_text("", encoding="utf-8")
        self.bajada = raiz / "descarga.log"
        self.dll = raiz / "c.dll"
        self.dll.write_text("a")
        self.clics: list[str] = []
        self.activas: list[bool] = [False]
        self.al_clic: Callable[[str], None] = lambda _: None
        self.reloj = datetime.now().timestamp()
        self.notas: list[str] = []
        self.ejecutor = Ejecutor(
            self,
            RegistroNt(self.log, INICIO),
            RegistroDescarga(self.bajada),
            self.dll,
            self.notas.append,
            ahora=lambda: self.reloj,
            dormir=self._dormir,
        )

    def _dormir(self, s: float) -> None:
        self.reloj += s

    def conexion(self, nombre: str, pri: str, pre: str | None = None, hora: str = "13:30:00") -> None:
        with self.nt.open("a", encoding="utf-8") as f:
            f.write(f"2027-01-01 {hora}:493|1|2|{nombre}: Primary connection={pri}, ")
            f.write(f"Price feed={pre or pri}\n")

    def bajar(self, *mensajes: str) -> None:
        with self.bajada.open("a", encoding="utf-8", newline="") as f:
            f.writelines(f"2027-01-01T16:37:07Z {m}\r\n" for m in mensajes)

    def estrategias_activas(self) -> list[bool]:
        return self.activas

    def elegir(self, menu: Menu, texto: str) -> None:
        assert (menu, texto) in PERMITIDAS
        self.clics.append(texto)
        self.al_clic(texto)

    def desconectar(self, conexion: str) -> None:
        self.elegir(Menu.CONEXIONES, conexion)

    def compilar(self) -> None:
        self.clics.append("F5")
        self.al_clic("F5")

    def captura(self, destino: Path) -> None: ...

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
    assert len(m.clics) == 1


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
    assert "terminada, 1 tramos nuevos, 1 con problemas" in m.notas[-1]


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
