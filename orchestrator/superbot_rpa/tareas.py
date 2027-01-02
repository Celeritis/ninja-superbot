"""Lista cerrada de tareas. Lo que no está acá, el RPA no lo puede hacer."""

from enum import StrEnum
from pathlib import Path
from typing import Annotated, Literal, Self

from pydantic import BaseModel, ConfigDict, Field, model_validator

from .cartera_demo import ENCENDIDO, MINIMO_ENCENDIDO, Estrategia
from .corridas import Corrida
from .ruedas import Contrato


class Conexion(StrEnum):
    SIMULACION = "Simulación"
    REPRODUCCION = "Reproducción"


class Pedido(StrEnum):
    PRUEBA = "prueba"
    M1 = "m1"


class _Tarea(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)


class Conectar(_Tarea):
    tipo: Literal["conectar"]
    conexion: Conexion


class Desconectar(_Tarea):
    tipo: Literal["desconectar"]
    conexion: Conexion


class Historial(_Tarea):
    tipo: Literal["historial"]
    pedido: Pedido


class Pantalla(StrEnum):
    CUENTAS = "cuentas"
    ESTRATEGIAS = "estrategias"


class Medir(_Tarea):
    """Abre el diálogo de alta, anota sus controles y lo cierra sin aceptar."""

    tipo: Literal["medir"]
    pantalla: Pantalla


class Cuenta(StrEnum):
    C1 = "SimCartera1"
    C2 = "SimCartera2"
    C3 = "SimCartera3"


class CrearCuenta(_Tarea):
    """Una de las tres cuentas simuladas de la cartera demo, con USD 100.000."""

    tipo: Literal["crear_cuenta"]
    cuenta: Cuenta


class VerificarCuentas(_Tarea):
    tipo: Literal["verificar_cuentas"]


class CargarEstrategia(_Tarea):
    """Agrega una estrategia de la cartera demo, apagada, en su cuenta simulada."""

    tipo: Literal["cargar_estrategia"]
    estrategia: Estrategia


class EnsayarCarga(_Tarea):
    """Completa y relee el alta de una estrategia como `cargar_estrategia`, pero cancela."""

    tipo: Literal["ensayar_carga"]
    estrategia: Estrategia


class Encender(_Tarea):
    """Activa una estrategia ya cargada. Única vez: ver la excepción del ADR 0018."""

    tipo: Literal["encender"]
    estrategia: Estrategia


class ImportarRueda(_Tarea):
    """Importa una rueda reconstruida, pedida por René el 01/01/2027. Una sola vez cada una."""

    tipo: Literal["importar_rueda"]
    contrato: Contrato


class Compilar(_Tarea):
    tipo: Literal["compilar"]


class Backtest(_Tarea):
    tipo: Literal["backtest"]
    corrida: Corrida


Tarea = Annotated[
    Conectar
    | Desconectar
    | Historial
    | Medir
    | CrearCuenta
    | VerificarCuentas
    | CargarEstrategia
    | EnsayarCarga
    | Encender
    | ImportarRueda
    | Compilar
    | Backtest,
    Field(discriminator="tipo"),
]


class Plan(_Tarea):
    nombre: str = Field(min_length=1, max_length=80)
    tareas: tuple[Tarea, ...] = Field(min_length=1, max_length=20)
    # Una tarea fallida se anota y se sigue, salvo las corridas de la cartera, que se omiten.
    seguir: bool = False

    @property
    def enciende(self) -> bool:
        return any(isinstance(t, Encender) for t in self.tareas)

    @model_validator(mode="after")
    def _encendido_cerrado(self) -> Self:
        """Encender va en orden, al menos las tres de MNQ y cortando en el primer fallo.

        Antes solo puede ir la preparación completa: conectar, mirar las cuentas y cargar esas mismas.
        """
        if self.enciende:
            orden = tuple(t.estrategia for t in self.tareas if isinstance(t, Encender))
            previas = self.tareas[: -len(orden)]
            preparacion = (
                Conectar(tipo="conectar", conexion=Conexion.SIMULACION),
                VerificarCuentas(tipo="verificar_cuentas"),
                *(CargarEstrategia(tipo="cargar_estrategia", estrategia=c) for c in orden),
            )
            if (
                len(orden) < MINIMO_ENCENDIDO
                or orden != ENCENDIDO[: len(orden)]
                or not all(isinstance(t, Encender) for t in self.tareas[-len(orden) :])
                or previas not in ((), preparacion)
                or self.seguir
            ):
                raise ValueError("un plan de encendido lleva solo la cartera, en orden y sin seguir")
        return self


def leer_plan(ruta: Path) -> Plan:
    return Plan.model_validate_json(ruta.read_text(encoding="utf-8"))
