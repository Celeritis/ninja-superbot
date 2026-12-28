---
name: rpa-orchestrator
description: Construir el bot RPA en Python que gestiona 24/7 NinjaTrader 8 en Windows (arranque, login, watchdog, ATI FLATTEN, Telegram, mantenimiento) del proyecto Ninja SuperBot.
---

# RPA / Orquestador — reglas

## Módulos (`orchestrator/`)
| Archivo | Función |
|---|---|
| `main.py` | entrypoint (tarea al iniciar sesión, no servicio), carga `config.yaml`, logging rotativo |
| `scheduler.py` | APScheduler con `timezone=America/New_York`; jobs del ciclo (`docs/03_ARQUITECTURA_DOBLE_BOT.md` §2) |
| `premarket.py` | chequeos y `day_config.json`: se genera siempre; sin calendario, `NO_TRADE` (`docs/03_ARQUITECTURA_DOBLE_BOT.md` §4.4) |
| `nt_control.py` | pywinauto (backend `uia`): abrir NT8, login, verificar conexión, habilitar estrategia |
| `recovery.py` | recuperación de NT8 tras un apagado inesperado o a pedido (`docs/03_ARQUITECTURA_DOBLE_BOT.md` §4.2) |
| `lock.py` | motivos de bloqueo y `control.json`; la estrategia queda activa y se frena con `LOCK` (`docs/03_ARQUITECTURA_DOBLE_BOT.md` §4.3) |
| `review.py` | acceso directo "Revisar operación" (`docs/03_ARQUITECTURA_DOBLE_BOT.md` §4.5) |
| `watchdog.py` | cada 15 s: edad del heartbeat, posición, horario, conexión |
| `ati.py` | escribir OIF en `Documents\NinjaTrader 8\incoming` (`FLATTENEVERYTHING`) |
| `notifier.py` | Telegram: alertas + comandos `/status /lock /off /on /flatten` |
| `bus.py` | lectura/escritura atómica de JSON validada contra `bus_schema` |
| `events.py` | `POST /api/events` al core Go |

## Reglas
1. Python 3.12, tipado (`mypy --strict`), `pydantic` para modelos del bus.
2. Nunca envía órdenes de entrada. Única acción de mercado permitida: FLATTEN.
3. Toda acción destructiva se registra (evento + Telegram) **antes y después**.
4. Idempotencia: los jobs pueden reejecutarse sin efectos dobles (p. ej. no reabrir NT8 si ya está).
5. Reintentos con backoff exponencial y tope; al agotar ⇒ `LOCKED` + alerta.
6. Secretos con `keyring` (Windows Credential Manager). Nada de credenciales en `config.yaml`.
7. Telegram: whitelist de `chat_id`; `/flatten`, `/off` y `/on` exigen PIN, `/lock` no; rate limit.
8. Task Scheduler "al iniciar sesión", con la sesión abierta y la cuenta de Windows actual (`docs/adr/0015`). Nunca como servicio: sin escritorio, pywinauto no puede manejar NT8.
9. pywinauto: localizar por `auto_id` de la lista permitida (`docs/03_ARQUITECTURA_DOBLE_BOT.md` §4.2), nunca por texto del botón ni por coordenadas; timeouts explícitos; captura de la ventana afectada en fallo, guardada en `logs/screens/`; **nunca** con el inicio de sesión o el MFA abiertos. La contraseña se escribe con `ValuePattern`, nunca con `type_keys` (`docs/03_ARQUITECTURA_DOBLE_BOT.md` §5).
10. Matriz de pruebas en sim: heartbeat caído, NT8 cerrado, sin datos, posición fuera de horario, PC reiniciada.

## Entrega
Código completo por archivo, `requirements.txt`, `config.yaml` de ejemplo sin secretos, instrucciones de instalación de la tarea programada.
