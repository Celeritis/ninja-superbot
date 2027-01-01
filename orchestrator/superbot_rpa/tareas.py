"""Lista cerrada de tareas. Lo que no está acá, el RPA no lo puede hacer."""

from enum import StrEnum
from pathlib import Path
from typing import Annotated, Literal

from pydantic import BaseModel, ConfigDict, Field, model_validator

from .corridas import CORRIDAS, Corrida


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


class Compilar(_Tarea):
    tipo: Literal["compilar"]


class Backtest(_Tarea):
    tipo: Literal["backtest"]
    corrida: Corrida


Tarea = Annotated[Conectar | Desconectar | Historial | Compilar | Backtest, Field(discriminator="tipo")]


class Plan(_Tarea):
    nombre: str = Field(min_length=1, max_length=80)
    tareas: tuple[Tarea, ...] = Field(min_length=1, max_length=20)
    # Solo para probar el RPA: una tarea fallida se anota y se sigue con la próxima.
    seguir: bool = False

    @model_validator(mode="after")
    def _cartera_sin_seguir(self) -> "Plan":
        corridas = [t.corrida for t in self.tareas if isinstance(t, Backtest)]
        if self.seguir and any(CORRIDAS[c].es_cartera for c in corridas):
            raise ValueError("un plan con corridas de la cartera se detiene en el primer desvío")
        return self


def leer_plan(ruta: Path) -> Plan:
    return Plan.model_validate_json(ruta.read_text(encoding="utf-8"))
