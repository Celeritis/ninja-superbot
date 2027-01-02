"""Punto de entrada. Lo arranca René: un arranque = un plan."""

import argparse
import os
import sys
from collections.abc import Callable
from datetime import datetime
from pathlib import Path

import psutil

from .corridas import CORRIDAS
from .ejecutor import Detenido, Ejecutor, SinLeer
from .nt_control import ErrorGui
from .nt_estrategias import GuiEstrategias
from .nt_log import RegistroAnalizador, RegistroDescarga, RegistroIlegible, RegistroNt
from .tareas import Backtest, Plan, leer_plan

DOCUMENTOS = Path.home() / "Documents" / "NinjaTrader 8"
DESCARGA = Path(r"C:\NiSuperbotRPA\work\nt8-historial\descarga.log")
SALIDA = Path(r"C:\NiSuperbotRPA\work\rpa-nt8\salida")


def _ninjatrader() -> psutil.Process:
    hallados = [p for p in psutil.process_iter(["name"]) if p.info["name"] == "NinjaTrader.exe"]
    if len(hallados) != 1:
        raise Detenido(f"se esperaba un NinjaTrader abierto y hay {len(hallados)}")
    return hallados[0]


def _tomar_cerrojo(ruta: Path) -> None:
    """Un solo RPA a la vez. Un cerrojo viejo no se pisa solo: dos arranques podrían quedar adentro."""
    try:
        with ruta.open("x", encoding="ascii") as f:
            f.write(str(os.getpid()))
    except FileExistsError:
        raise Detenido(f"ya hay otro RPA corriendo (si no es así, borrá {ruta})") from None


def _revisar(gui: GuiEstrategias, ejecutor: Ejecutor, plan: Plan, anotar: Callable[[str], None]) -> int:
    """Lee y compara sin tocar la pantalla. 0 = todo leído; 3 = algo no se pudo leer."""
    ejecutor.comprobar_conexiones()
    anotar("conexiones: correctas")
    completa = True
    ejecutor.enciende = plan.enciende
    try:
        ejecutor.comprobar()
        anotar("estrategias: correctas")
        for fila in gui.filas_estrategias():
            cuenta = "correcta" if fila.cuenta_correcta else "distinta"
            anotar(f"  fila: {fila.cual or 'ajena'}, cuenta {cuenta}, activa={fila.activa}")
    except (SinLeer, ErrorGui) as e:
        completa = False
        anotar(f"estrategias: sin comprobar, {e}")
    for tarea in plan.tareas:
        if isinstance(tarea, Backtest):
            try:
                malos = gui.diferencias_backtest(CORRIDAS[tarea.corrida])
                anotar(f"backtest {tarea.corrida}, falta ajustar: {'; '.join(malos) or 'nada'}")
            except ErrorGui as e:
                completa = False
                anotar(f"backtest {tarea.corrida}: no se pudo leer, {e}")
    anotar("REVISIÓN COMPLETA" if completa else "REVISIÓN INCOMPLETA")
    return 0 if completa else 3


def main() -> int:
    opciones = argparse.ArgumentParser(prog="superbot_rpa", description=__doc__)
    opciones.add_argument("plan", type=Path)
    opciones.add_argument("--revisar", action="store_true", help="solo lectura: no toca la pantalla")
    args = opciones.parse_args()
    revisar: bool = args.revisar

    plan = leer_plan(args.plan)
    SALIDA.mkdir(parents=True, exist_ok=True)
    sello = datetime.now().strftime("%Y%m%d-%H%M%S")
    bitacora = SALIDA / f"{sello}.txt"

    def anotar(texto: str) -> None:
        linea = f"{datetime.now():%H:%M:%S} {texto}"
        print(linea, flush=True)
        with bitacora.open("a", encoding="utf-8") as f:
            f.write(linea + "\n")

    print(f"Plan: {plan.nombre}")
    for numero, tarea in enumerate(plan.tareas, 1):
        detalle = ", ".join(str(v) for v in tarea.model_dump(mode="json", exclude={"tipo"}).values())
        print(f"  {numero}. {tarea.tipo} {detalle}")

    if not revisar:
        if not sys.stdin.isatty():
            print("Este programa se arranca a mano, desde una ventana.")
            return 2
        if (
            input("Podés mover el mouse, pero no hagas clic ni escribas en NinjaTrader. Escribí SI: ")
            .strip()
            .upper()
            != "SI"
        ):
            print("Cancelado: no se tocó nada.")
            return 2

    cerrojo = SALIDA / "rpa.lock"
    tomado = False
    try:
        _tomar_cerrojo(cerrojo)
        tomado = True
        proceso = _ninjatrader()
        gui = GuiEstrategias(proceso.pid, solo_lectura=revisar)
        ejecutor = Ejecutor(
            gui,
            RegistroNt(DOCUMENTOS / "log", datetime.fromtimestamp(proceso.create_time())),
            RegistroDescarga(DESCARGA),
            RegistroAnalizador(DOCUMENTOS / "strategyanalyzerlogs"),
            DOCUMENTOS / "bin" / "Custom" / "NinjaTrader.Custom.dll",
            anotar,
        )
        if revisar:
            return _revisar(gui, ejecutor, plan, anotar)
        fallos = ejecutor.correr(plan)
        anotar(f"TERMINADO: {len(plan.tareas) - fallos} de {len(plan.tareas)} tareas sin fallos")
        return 1 if fallos else 0
    except (Detenido, ErrorGui, RegistroIlegible) as e:
        anotar(f"DETENIDO: {e}")
    except KeyboardInterrupt:
        anotar("DETENIDO por el usuario; lo que NinjaTrader esté haciendo sigue en marcha")
    except Exception as e:  # noqa: BLE001 - tope del programa: se informa y no se sigue
        anotar(f"DETENIDO por un error inesperado: {type(e).__name__}: {e}")
    finally:
        if tomado:
            cerrojo.unlink(missing_ok=True)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
