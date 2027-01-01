"""Punto de entrada. Lo arranca René: un arranque = un plan."""

import argparse
import os
import sys
import time
from datetime import datetime
from pathlib import Path

import psutil

from .corridas import CORRIDAS
from .ejecutor import Detenido, Ejecutor
from .nt_control import ErrorGui, GuiUia
from .nt_log import RegistroDescarga, RegistroNt
from .tareas import Backtest, leer_plan

DOCUMENTOS = Path.home() / "Documents" / "NinjaTrader 8"
DESCARGA = Path(r"C:\NiSuperbotRPA\work\nt8-historial\descarga.log")
SALIDA = Path(r"C:\NiSuperbotRPA\work\rpa-nt8\salida")


def _ninjatrader() -> psutil.Process:
    hallados = [p for p in psutil.process_iter(["name"]) if p.info["name"] == "NinjaTrader.exe"]
    if len(hallados) != 1:
        raise Detenido(f"se esperaba un NinjaTrader abierto y hay {len(hallados)}")
    return hallados[0]


def _tomar_cerrojo(ruta: Path) -> None:
    """Un solo RPA a la vez. Un cerrojo de un proceso muerto se reemplaza."""
    try:
        with ruta.open("x", encoding="ascii") as f:
            f.write(str(os.getpid()))
    except FileExistsError:
        texto = ruta.read_text(encoding="ascii").strip()
        if not texto.isdigit() or psutil.pid_exists(int(texto)):
            raise Detenido(f"ya hay otro RPA corriendo (si no es así, borrá {ruta})") from None
        ruta.unlink()
        _tomar_cerrojo(ruta)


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
        if input("No toques NinjaTrader mientras corre. Escribí SI: ").strip().upper() != "SI":
            print("Cancelado: no se tocó nada.")
            return 2

    cerrojo = SALIDA / "rpa.lock"
    gui: GuiUia | None = None
    tomado = False
    try:
        _tomar_cerrojo(cerrojo)
        tomado = True
        proceso = _ninjatrader()
        gui = GuiUia(proceso.pid, solo_lectura=revisar)
        ejecutor = Ejecutor(
            gui,
            RegistroNt(DOCUMENTOS / "log", datetime.fromtimestamp(proceso.create_time())),
            RegistroDescarga(DESCARGA),
            DOCUMENTOS / "bin" / "Custom" / "NinjaTrader.Custom.dll",
            anotar,
        )
        try:
            ejecutor.comprobar()
            anotar("comprobación inicial correcta: ninguna estrategia activada")
        except ErrorGui as e:
            if not revisar:
                raise
            anotar(f"sin comprobar las estrategias: {e}")
        if revisar:
            for tarea in plan.tareas:
                if isinstance(tarea, Backtest):
                    malos = gui.diferencias_backtest(CORRIDAS[tarea.corrida])
                    anotar(f"backtest {tarea.corrida}, falta ajustar: {'; '.join(malos) or 'nada'}")
        else:
            time.sleep(1)
            ejecutor.correr(plan)
        anotar("TERMINADO")
        return 0
    except (Detenido, ErrorGui) as e:
        anotar(f"DETENIDO: {e}")
    except Exception as e:  # noqa: BLE001 - tope del programa: se informa y no se sigue
        anotar(f"DETENIDO por un error inesperado: {type(e).__name__}: {e}")
    finally:
        if tomado:
            cerrojo.unlink(missing_ok=True)
    if gui is not None and not revisar:
        try:
            gui.captura(SALIDA / "logs" / "screens" / f"{sello}.png")
        except Exception as e:  # noqa: BLE001 - la captura es un extra
            anotar(f"sin captura de pantalla: {type(e).__name__}")
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
