"""Lista cerrada de tareas. Lo que no está acá, el RPA no lo puede hacer."""

from enum import StrEnum
from pathlib import Path
from typing import Annotated, Literal, Self

from pydantic import BaseModel, ConfigDict, Field, model_validator

from .cartera_demo import ENCENDIDO, Estrategia
from .corridas import Corrida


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


class Encender(_Tarea):
    """Activa una estrategia ya cargada. Única vez: ver la excepción del ADR 0018."""

    tipo: Literal["encender"]
    estrategia: Estrategia


class ImportarRueda(_Tarea):
    """Importa la única rueda reconstruida de MES, pedida por René el 01/01/2027. Una sola vez."""

    tipo: Literal["importar_rueda"]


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
        """Encender va solo, en orden, completo y cortando en el primer fallo."""
        if self.enciende:
            orden = tuple(t.estrategia if isinstance(t, Encender) else None for t in self.tareas)
            if orden != ENCENDIDO or self.seguir:
                raise ValueError(
                    "un plan de encendido lleva solo las tres estrategias, en orden y sin seguir"
                )
        return self


def leer_plan(ruta: Path) -> Plan:
    return Plan.model_validate_json(ruta.read_text(encoding="utf-8"))
