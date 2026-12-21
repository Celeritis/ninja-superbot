# 0007 · API local del core: eventos del RPA, token y estado en vivo

**Estado:** Aceptado · **Fecha:** 2026-12-21

## Contexto
`docs/04` §4 lista `POST /api/events` (eventos del RPA, token local) y `GET /api/live` (SSE) sin definir el sobre, la autenticación, la idempotencia ni la difusión del heartbeat. Además quedaban dos pendientes:

1. El RPA guarda su propio historial en una instancia PostgreSQL aparte (René, 21/12/2026). `sessions` del core depende de `day_config.json`, que el RPA reescribe cada día: si el core estuvo caído, el día no queda en `sessions` y las señales de ese día quedan pendientes. El RPA no puede escribir en la base del core (D5).
2. La regla de deduplicación de `state_reason` de `docs/04` v0.6 ("no insertar si el `code` es igual al último `nt8` del día") pierde el segundo lock de una secuencia `MANUAL_LOCK` → `RESUME` → `MANUAL_LOCK`.

## Decisión
René aprobó el diseño y las decisiones 1–4 (21/12/2026):

| # | Tema | Decisión |
|---|---|---|
| — | Superficie | `net/http` de la stdlib en una IP literal de loopback (`--listen`, por defecto `127.0.0.1:8080`; otra dirección ⇒ no arranca). Host permitido (anti DNS rebinding), POST sin `Origin` (anti CSRF), cuerpo ≤ 64 KiB, timeouts de lectura y escritura |
| — | Token | Credencial genérica de Credential Manager `superbot/core-api`, usuario `rpa`, 32 bytes aleatorios en base64url, blob UTF-16LE (`keyring.get_password("superbot/core-api", "rpa")`). Lo crean `superbot-core token init\|rotate` (`danieljoos/wincred`). Sin token válido el core no arranca. Core y RPA con la misma cuenta de Windows. `Authorization: Bearer`, comparación en tiempo constante; ni flag ni variable de entorno |
| — | Idempotencia | Sin migración: `event_id` va en `system_events.payload`, el reintento se detecta por `(component, ts, payload->>'event_id')` con el índice `(component, ts)` y un advisory lock por `event_id`. Reintento idéntico (`code`, `level`, `message`, `payload`) ⇒ 200 `duplicate`; mismo trío con otro contenido ⇒ 409 |
| — | `DAY_CONFIG` | `payload` = `day_config` completo, validado con el mismo `Registry` y aplicado con el mismo upsert que la ingesta, en la misma transacción que el evento. Sin chequeo de "hoy" para reenviar historial |
| 1 | Esquema del sobre | `bus_schema/api_event.schema.json`, aditivo; todos los esquemas pasan a 1.2.0. CI lo valida y el RPA genera su modelo pydantic desde ahí |
| 2 | `/api/live` | Sin token: el `EventSource` del navegador no envía cabeceras, el puerto es loopback con Host verificado y cualquier proceso local ya puede leer `heartbeat.json` |
| 3 | Deduplicación de `state_reason` | En memoria, la vuelta a `null` reinicia la comparación; la base solo se consulta sin estado para el día ET (arranque o día nuevo) |
| 4 | Documentación | `docs/04` v0.7 (§2, §4), `docs/03` v0.6, este ADR, D18 |

`component` del sobre restringido a `^rpa(\.[a-z_]+)*$`: el RPA no puede registrar eventos como `nt8` ni `core.*`. Un heartbeat inválido no reemplaza al último válido y deja un `HEARTBEAT_INVALID` por racha.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Token por variable de entorno o archivo | Simple, multiplataforma | Viola "secretos en Credential Manager"; queda en el entorno del servicio o en disco |
| El core autogenera el token al arrancar | Sin paso manual | Un core que arranca con otra cuenta crea un token que el RPA no ve; fallo silencioso |
| mTLS o named pipe con ACL | Autenticación del proceso | Complejidad desproporcionada para loopback; el RPA usa HTTP simple |
| Columna `event_id` UNIQUE en `system_events` | Idempotencia por índice | Migración nueva para un volumen bajo de eventos |
| RPA escribe `sessions` directo en la base del core | Sin API | Viola D5 |
| Sobre documentado solo en `docs/04` | Sin cambio de contrato | Ni CI ni el RPA pueden validarlo |
| Token también en `/api/live` | Defensa en profundidad | `EventSource` no manda cabeceras; obligaría a token en la URL (queda en logs) |

## Consecuencias
- (+) El RPA reconstruye `sessions` de cualquier día sin tocar la base del core; Go sigue siendo el único escritor.
- (+) Los reintentos del RPA no duplican; los conflictos se ven (409).
- (−) Rotar el token exige reiniciar core y RPA.
- (−) Fuera de Windows el binario no arranca (sin Credential Manager); los tests usan dobles.
- Riesgo: la dedup por `(component, ts, event_id)` asume que el RPA reenvía el mismo `ts` en cada reintento; documentado en el esquema.
- Riesgo aceptado: si `MANUAL_LOCK` → null → `MANUAL_LOCK` ocurre con el core caído, el segundo lock no queda en `system_events` (la vuelta a null no se persiste); el RPA registra el `RESUME` y el `LOCK` por su lado.
- `/api/live` admite `Origin` ausente o el propio; un proceso local puede ocupar los 16 lugares (solo afecta la vista, el watchdog lee el archivo).
- Pendiente: `orchestrator/events.py` (cliente, modelo desde el esquema, reintentos con backoff) en el PR del RPA.

## Referencias
- `docs/04` v0.7 §2 y §4; `docs/03` v0.6 §3 y §5; `bus_schema/api_event.schema.json` 1.2.0.
- `core/internal/api`, `core/internal/live`, `core/internal/token`, `core/internal/db/events.go`.
