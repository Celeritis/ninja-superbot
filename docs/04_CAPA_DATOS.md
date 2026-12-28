# 04 · Capa de datos y análisis — v0.10

> **Cambios v0.10:** `GET /api/day-config` para reconstruir el `day_config` del día y leer el calendario (§4); un día sin calendario cargado no se opera (§3); resultado de una operación revisada a mano (§2). **Pendiente de implementar**; dónde se guarda esa revisión espera aprobación. Ver `docs/adr/0015`.
>
> **Cambios v0.9.4:** al arrancar, NT8 también reenvía las velas de la sesión en curso y de la anterior (§2). Sin migración. Ver `docs/adr/0014`.
>
> **Cambios v0.9.3:** la contraseña de PostgreSQL del core va en Credential Manager; `superbot-core db rotate` la genera y la guarda (§6). Sin migración.
>
> **Cambios v0.9.2:** aviso `BUS_STALLED` cuando un lote de velas frena a los posteriores (§2). Sin migración.
>
> **Cambios v0.9.1:** un lote de velas rechazado no frena a los posteriores; sello nuevo al reingestar a mano (§2). Sin migración.
>
> **Cambios v0.9:** correcciones de `bars_1m` tras un corte (§2). Sin migración. Ver `docs/adr/0011`.
>
> **Cambios v0.8:** el core publica `bus/day_state.json` (contrato v1.3.0, §2) y suma `superbot-core risk ack` para levantar `EQUITY_FLOOR`. Sin migración. Ver `docs/adr/0010`.
>
> **Cambios v0.7:** API local (§4): `POST /api/events` con token en Credential Manager, sobre `bus_schema/api_event.schema.json` (contrato v1.2.0) y `DAY_CONFIG` ⇒ `sessions`; `GET /api/live` por SSE sin token; la vuelta a `state_reason = null` reinicia la deduplicación (§2). Ver `docs/adr/0007`.
>
> **Cambios v0.6:** el core registra en `system_events` cada cambio de `heartbeat.state_reason` (contrato v1.1.0). Ver `docs/adr/0006`.

| Componente | Lenguaje | Responsabilidad |
|---|---|---|
| Bot de trading | C# | Escribe en `bus/` |
| Bot RPA | Python | No toca la base; reporta eventos por `POST /api/events` |
| **superbot-core** | Go | **Único escritor**: ingesta de `bus/`, noticias, métricas, API, sirve el dashboard |
| Dashboard | SvelteKit | Análisis + estado en vivo (SSE) |
| Base | PostgreSQL 17 | Historial |

```
NT8 ──bus/──► superbot-core (Go) ──► PostgreSQL
Python RPA ──/api/events──►  │  ▲ news fetcher
                             ▼
               Dashboard (127.0.0.1:8080)
```

## 1. Esquema lógico
Implementado en `db/migrations/0001_init.up.sql` (fuente de verdad del DDL). Enumerados como `text` + `CHECK` con los valores del contrato del bus (`docs/03` §3, A7); precios `numeric(10,2)`, USD `numeric(12,2)`.

| Tabla | Columnas clave |
|---|---|
| `strategy_versions` | `version PK (semver), git_sha, params jsonb, created_at` — Go da de alta la fila al ver una versión nueva en el bus; `git_sha` y `params` pueden ser null |
| `backtest_runs` | `id PK, strategy_version FK, params jsonb, data_from, data_to, n_trades, expectancy_r, t_stat, dsr, passed, created_at` — un intento por fila, incluidos los descartados (`docs/05` §5); N = configuraciones distintas evaluadas sobre los mismos datos, sin contar las filas con `"role": "neighbor"` en `params` (`docs/05` §2.1 y §5) |
| `instruments` | `symbol PK (nombre NT8 "MES MM-YY"), root, expiry, tick_size, tick_value` — Go hace upsert al verlo por primera vez |
| `sessions` | `session_date, instrument (PK compuesta), pdh, pdl, pdc, onh, onl, gap, atr14, orh, orl, orw, mode, skip_reason` |
| `signals` | `signal_id uuid PK, ts, session_date (ET), instrument FK, direction, taken, reject_reason, filters jsonb, run_mode, strategy_version FK` — `taken` ⇔ `reject_reason` null; `instrument` lo completa Go desde el `day_config` del día |
| `trades` | `trade_uuid uuid PK, signal_id FK UNIQUE, instrument FK, side, entry_ts, entry_px, exit_ts, exit_px, stop_px, target_px, r_pts, pnl_gross, fees, pnl_net, mae, mfe, slippage_ticks, exit_reason, run_mode, strategy_version` — FK `(signal_id, run_mode, strategy_version)` diferible; `pnl_gross` lo calcula Go: (exit−entry)·signo·(tick_value/tick_size)·1 contrato; `pnl_net = pnl_gross − fees` |
| `fills` | `fill_id PK (id de ejecución del productor), trade_uuid FK, ts, px, qty, order_type` |
| `bars_1m` | `instrument, ts (PK compuesta), o, h, l, c, v` + índice BRIN en `ts` (`ts` = inicio de la vela) |
| `econ_events` | `id PK, ts_utc, country, name, impact, actual, forecast, previous, source` — UNIQUE `(source, ts_utc, country, name)` |
| `news_headlines` | `id PK, ts_utc, source, title, url UNIQUE, tags text[]` (GIN) |
| `session_events` | `session_date, event_id FK` (relación día ↔ evento) |
| `system_events` | `id PK, ts, component, level, code, message, payload jsonb` |
| `mv_daily_metrics` | vista materializada por `(session_date, run_mode, strategy_version)`: señales, tomadas, trades, wins, losses, pnl_net, sum_r, avg_r. R = `pnl_net / (r_pts · tick_value / tick_size)`. Refresh en EOD con `refresh_daily_metrics()` |

`run_mode ∈ {backtest, sim, live}` · todo `timestamptz` en UTC.

## 2. Reglas de ingesta
- Idempotencia: `INSERT … ON CONFLICT (pk) DO UPDATE` sobre `trade_uuid`, `signal_id`, `(instrument, ts)`, `fill_id`; `econ_events` sobre `(source, ts_utc, country, name)`, `news_headlines` sobre `url`.
- Upsert con `… DO UPDATE … WHERE (cols) IS DISTINCT FROM EXCLUDED`: reprocesar un lote no reescribe filas. `sessions` sobre `(session_date, instrument)`.
- Un worker, `fsnotify` + barrido de respaldo. Orden por barrido: `day_config` → `bars_1m` → `signals` → `trades`. Una transacción por archivo (todo o nada).
- Archivo procesado ⇒ `bus/archive/AAAA-MM-DD/` (fecha UTC de proceso) **solo tras el commit**; si el rename falla se reprocesa sin duplicar. Archivo inválido (esquema, o `CHECK`/tipo en la base) ⇒ `bus/rejected/` + `system_events` (`core.ingest`, `BUS_INVALID`).
- Dependencia faltante (trade sin su señal, señal sin `sessions` para su fecha ET) ⇒ el archivo queda en `bus/` y se reintenta en cada barrido; un único `system_events` `BUS_PENDING` por archivo y por ejecución del proceso (un reinicio vuelve a avisar).
- `day_config.json` (del RPA, lo lee NT) no se mueve: se valida y hace upsert de `sessions(session_date, instrument, mode)`. `signals.instrument` sale de `sessions` por `session_date` (fecha ET de `ts`); `trades.instrument`, de su señal. Inválido ⇒ `BUS_INVALID`, sin moverlo.
- El RPA guarda su propio historial en una instancia PostgreSQL aparte (no es la base del core) y además envía cada `day_config` por `POST /api/events` con `code = DAY_CONFIG` (§4). Go lo valida contra `day_config.schema.json` y hace el mismo upsert de `sessions`/`instruments` que con el archivo, en la misma transacción que la fila de `system_events`. Sin chequeo de "día actual": el RPA puede reenviar días pasados para completar `sessions`. Archivo y API sobre el mismo día convergen (mismo upsert).
- Un upsert de señal que cambie `run_mode`/`strategy_version` de una señal ya referenciada por un trade viola la FK ⇒ lote a `bus/rejected/`. Valores con más de 2 decimales en columnas `numeric(…,2)` sin `multipleOf` en el esquema (`fees`, `r_pts`, `mae`, `mfe`) ⇒ inválido, sin redondeo silencioso. Un lote que modifica filas existentes de `trades`/`signals` se aplica y deja `system_events` `BUS_OVERWRITE` (WARN). Archivos > 64 MiB ⇒ inválidos; los mensajes derivados del archivo se truncan a 256 caracteres.
- `instruments`: alta automática solo para MES (`tick_size` 0.25, `tick_value` 1.25 USD, `expiry` = 3.er viernes del mes del símbolo). Ver `docs/adr/0005`.
- Backtests del Strategy Analyzer: exportar CSV ⇒ importar con `run_mode='backtest'`.
- `heartbeat.json` no se persiste fila por fila: cuando `state_reason` cambia a un valor no nulo, Go inserta en `system_events` (`ts = heartbeat.ts`, `component='nt8'`, `code=state_reason`, `message=state_detail` o el código si es null, `payload` = heartbeat completo). `level`: `CRITICAL` para `EQUITY_FLOOR`; `ERROR` para `CONFIG_INVALID`, `ORDER_REJECTED`, `DISCONNECTED`; `WARN` para el resto de `LOCKED`; `INFO` para el resto de `DONE`. Deduplicación: mientras el proceso corre, compara con el último `state_reason` observado en el mismo día ET; la vuelta a `null` observada reinicia la comparación, así `MANUAL_LOCK` → `RESUME` → `MANUAL_LOCK` deja dos filas. Sin estado en memoria para ese día (arranque del core o día ET nuevo), compara con el último evento `component='nt8'` del día ET en la base y no inserta si el `code` es igual (sin duplicados tras reinicios). La vuelta a `null` no genera fila; la registra el RPA por `/api/events`. Un `heartbeat.json` inválido no reemplaza al último válido y deja un único `system_events` (`core.live`, `HEARTBEAT_INVALID`, `ERROR`) por racha de archivos inválidos.
- **`day_state.json` (core → NT):** se reescribe (tmp → rename) al arrancar, tras cada lote de `signals`/`trades`, ante cada `state_reason` registrado y cada 5 s. Primero se toma `ts`; después se asienta el `heartbeat.json` actual (si es inválido o la base falla, no se publica), se listan `bus/`, `bus/rejected/` y otra vez `bus/`, y por último una única lectura consistente de la base; si PostgreSQL no responde no se reescribe y el `ts` envejece.
  - Por `run_mode` (`sim`, `live`): `long_taken`/`short_taken` = `signals` con `taken` del día ET; `unresolved_today` = las que no tienen fila en `trades`; `winner` y `realized_pnl_usd` salen de `trades.pnl_net`, con el día de `signals.session_date`.
  - `week_pnl_before_today_usd`: suma de `pnl_net` desde el lunes ET hasta ayer; cada señal tomada sin trade resta 1R = `filters.stop_pts` × `tick_value / tick_size` (5 USD por punto en MES).
  - `lock_reason`: el más grave de los eventos `component='nt8'` vigentes: `DAILY_LOSS`, `ORDER_REJECTED` y `DISCONNECTED` del día ET; `WEEKLY_LOSS` desde el lunes ET; `EQUITY_FLOOR` posterior al último `RISK_ACK`, sin límite de antigüedad.
  - `complete = false` si quedan lotes de `signals`/`trades` en `bus/`, o si hay en `bus/rejected/` alguno de la semana ET (por el sello del nombre, también en `<nombre>.1.csv`; sin sello cuenta siempre). Se resuelve corrigiendo y reingestando el lote, o retirándolo a mano de la carpeta tras revisarlo; lo mismo para un trade que queda en `bus/` sin su señal. Un lote de hoy se retira recién terminado el día ET: antes devolvería cupo.
- `bars_1m` admite correcciones: tras un corte o un arranque, NT8 reenvía velas en un lote nuevo (`docs/02` §7.1) y vale la del lote con sello más reciente. Si un lote de `bars_1m` falla, los posteriores del mismo tipo esperan al siguiente barrido, para que uno viejo no pise la corrección. Uno rechazado ya salió de `bus/` y no los frena. Si el freno dura 2 minutos o más, un único `system_events` `BUS_STALLED` (`core.ingest`, `ERROR`) por cada freno (se repite si el lote vuelve a trabarse o el core reinicia), con el lote trabado y cuántos esperan. Para reingestar velas a mano, usar un sello nuevo: con el original pisarían correcciones ya aplicadas.
- `EQUITY_FLOOR` tiene su propia deduplicación, contra la base: una sola fila hasta el próximo `RISK_ACK`, sin importar el día ni los reinicios del core. Así no se renueva a medianoche y un bloqueo posterior al ack siempre queda registrado.
- `superbot-core risk ack`: exige la estrategia deshabilitada (si hay un heartbeat de menos de 60 s con `EQUITY_FLOOR`, falla y lo dice). Registra `system_events` (`component='core.risk'`, `code='RISK_ACK'`, `WARN`) y levanta `EQUITY_FLOOR`. Es manual, tras la revisión que pide `docs/02` §7. No levanta los demás bloqueos; si el equity sigue bajo el piso, NT8 vuelve a bloquear. Un heartbeat con `ts` anterior o igual al último ack se ignora: es el archivo que dejó la estrategia detenida.
- **Resultado revisado a mano** (`docs/03` §4.5): lo guarda `superbot-core trade resolve`, que llama el acceso directo "Revisar operación". Sin confirmar solo muestra el cálculo; al confirmar lo registra con un `system_events` (`core.risk`, `TRADE_RESOLVED`, `WARN`). Sin argumentos lista las señales tomadas sin trade ni resultado, de cualquier fecha, en `sim` o `live`, nunca `backtest`; es de solo lectura y la usan el acceso directo y el RPA. Al guardar, el core repite las validaciones de `docs/03` §4.5 y solo acepta una señal de esa lista. Reintentar con los mismos datos no duplica; con otros datos, falla, salvo que se pida corregir de forma explícita, lo que conserva el valor anterior y deja otro evento. Para `unresolved_today`, `winner`, `realized_pnl_usd` y la semana equivale a un trade cerrado. Si después llega el trade de NT8, vale ese y no se suman los dos. **La tabla no está definida:** `trades` exige `mae`, `mfe` y `slippage_ticks`, que no se conocen y no se inventan. Opciones en `docs/adr/0015`.
- Señales rechazadas se guardan siempre (permiten simular filtros alternativos sin NT8).

## 3. Noticias
- Calendario económico: proveedor con licencia, a definir en F1c; respaldo CSV manual. Alimenta `day_config.mode` y `news_block_windows`.
  - Cada carga registra en `system_events` (`core.news`, `CALENDAR_LOADED`, `INFO`) las fechas ET que cubre (`payload.dates_et`), en la misma transacción que `econ_events`. Así se distingue un día sin eventos de uno sin calendario: el segundo no se opera (`docs/03` §4.4).
- Titulares: RSS de fuentes que lo permitan; tags por palabra clave. Solo análisis en el MVP.

## 4. API (Go, 127.0.0.1)
| Método | Ruta | Uso |
|---|---|---|
| GET | `/api/live` (SSE) | heartbeat y estado |
| GET | `/api/trades?from&to&run_mode` | listado |
| GET | `/api/metrics/daily` | métricas diarias |
| GET | `/api/metrics/breakdown?by=weekday\|orw_q\|news\|vwap_side` | cortes |
| GET | `/api/equity?run_mode` | curva + drawdown |
| POST | `/api/events` | eventos del RPA (token local) |
| GET | `/api/day-config?date_et` | `day_config` registrado y calendario del día (token local) |

Reglas comunes (ver `docs/adr/0007`):
- Escucha solo en una IP literal de loopback (`--listen`, por defecto `127.0.0.1:8080`); cualquier otra dirección ⇒ el proceso no arranca. Header `Host` distinto de `127.0.0.1:<puerto>`/`localhost:<puerto>` ⇒ 403 (anti DNS rebinding). Header `Origin` presente y distinto de `http://<host permitido>` ⇒ 403. Respuestas con `Cache-Control: no-store` y `X-Content-Type-Options: nosniff`.
- **Token:** credencial genérica de Windows Credential Manager `superbot/core-api`, usuario `rpa`, 32 bytes aleatorios en base64url (43 caracteres), blob UTF-16LE como lo escribe `keyring`. Lo crean `superbot-core token init` / `token rotate` (rotar ⇒ reiniciar core y RPA); nunca se pasa por flag, variable de entorno ni log. El core y el RPA corren con la misma cuenta de Windows (Credential Manager es por usuario). Sin token válido el core no arranca.

`POST /api/events`
- `Authorization: Bearer <token>` (comparación en tiempo constante), `Content-Type: application/json`, cuerpo ≤ 64 KiB, sin header `Origin` (un POST desde un navegador ⇒ 403). Auth fallida ⇒ 401 y como mucho un `system_events` `core.api`/`AUTH_FAILED` (`WARN`) y un log `WARN` por minuto (el resto en `DEBUG`), sin el token.
- Cuerpo según `bus_schema/api_event.schema.json`: `event_id` (UUID v4), `ts` (UTC `Z`, ≤ 5 min en el futuro), `component` (`rpa` o `rpa.<módulo>`; el RPA no puede escribir como `nt8` ni `core.*`), `level`, `code`, `message` (≤ 256), `payload` (objeto o null).
- Se guarda en `system_events` con `payload = {"event_id": …, "data": <payload>}`. Idempotente sin columna nueva: un reintento con el mismo `event_id`, `component` y `ts` devuelve 200 `{"id":…,"duplicate":true}` sin insertar; mismo trío con otro `code`/`level`/`message`/`payload` ⇒ 409. Alta ⇒ 201 `{"id":…,"duplicate":false}`.
- `code = DAY_CONFIG`: `payload` es un `day_config` completo y se aplica como indica §2.
- Errores: 400 JSON mal formado · 401 · 403 Host/Origin · 413 · 415 · 422 fuera de esquema (lista `errors`) o violación de la base · 500 sin detalle interno.

`GET /api/day-config?date_et=AAAA-MM-DD`
- Mismo token y mismas reglas de `Host` que `POST /api/events`; con header `Origin` ⇒ 403. El RPA llama sin proxy ni redirecciones. Solo lectura.
- `{"day_config": <objeto o null>, "calendar": <objeto o null>}`. `day_config` es el `DAY_CONFIG` de esa fecha con mayor `ts` en `system_events` (desempate por `id`); si alguno es `NO_TRADE`, el último de ellos. `calendar` es null si ninguna carga cubre el día; si no, `{"no_trade": bool, "news_block_windows": [...]}`, calculado con las reglas de `docs/02` §1; las ventanas solapadas se unen.
- Errores: 400 fecha inválida · 401 · 403 · 500 sin detalle interno. El RPA trata cualquier error como "sin respuesta", nunca como "sin registro".

`GET /api/live` (SSE, sin token: el `EventSource` del navegador no envía cabeceras y el puerto es loopback)
- Fuente: `bus/heartbeat.json` (fsnotify + sondeo de 2 s), validado contra `heartbeat.schema.json`.
- `event: heartbeat`, `data` = `{"heartbeat": <último válido o null>, "received_at", "age_s", "stale", "server_ts"}`; `stale` = sin heartbeat o `age_s` > 60 (umbral del watchdog, `docs/03` §4). Se envía al conectar, en cada heartbeat nuevo y cada 15 s con `age_s` recalculado. Máximo 16 clientes simultáneos (503).

## 5. Dashboard (MVP)
1. En vivo · 2. Curva de capital + DD por `run_mode` · 3. Distribución de R + expectativa móvil 20 · 4. Calendario térmico · 5. Cortes · 6. Backtest vs vivo.

## 6. Seguridad y operación
- Postgres en `localhost`, `scram-sha-256`; roles creados por la migración 0001, sin contraseña en el SQL (la de `ingest` la pone `superbot-core db rotate`):
  - `admin`: dueño de todos los objetos.
  - `ingest`: SELECT/INSERT/UPDATE (sin DELETE) + `EXECUTE refresh_daily_metrics()` (SECURITY DEFINER, porque el REFRESH exige ser dueño).
  - `app_ro`: SELECT.
- **Contraseña de `ingest`:** credencial genérica de Windows Credential Manager `superbot/postgres` (usuario `ingest`), de la cuenta de Windows que corre el core. En Windows, sin esa credencial el core no arranca.
  - `superbot-core db rotate` genera 32 bytes al azar, los guarda en `superbot/postgres.next`, cambia la contraseña del rol, comprueba que la nueva entra y recién ahí reemplaza `superbot/postgres`. Si se interrumpe, volver a ejecutarlo lo resuelve. Al servidor le llega el verificador SCRAM, no la contraseña. Hay que reiniciar el core.
  - La primera vez entra con `PGPASSWORD` o `pgpass.conf`; después hay que borrar esa contraseña provisoria.
  - Recuperación, si PostgreSQL rechaza la contraseña guardada: como superusuario, `\password ingest` con una provisoria; `cmdkey /delete:superbot/postgres`; `superbot-core db rotate` con la provisoria en `PGPASSWORD`.
  - Fuera de Windows (desarrollo y CI), pgx usa `PGPASSWORD` o `pgpass`.
- La migración 0001 se ejecuta como superusuario (crea roles y hace `SET ROLE admin`). Su `down` elimina también los roles, que son globales del clúster.
- Backup nocturno `pg_dump -Fc` en ventana 17–18 ET, cifrado y copiado fuera; restauración de prueba mensual.
- Migraciones `golang-migrate` en `/db/migrations`.

## 7. Repo (`Celeritis/ninja-superbot`)
```
ninja-superbot/
├─ CLAUDE.md           (reglas para Claude Code y mapa del repo)
├─ .claude/            (agents, skills, commands, settings locales)
├─ .github/            (CI, CODEOWNERS, dependabot, templates)
├─ nt8/                (C#: Strategies/ + Strategies/Modules/ + tests/ xUnit)
├─ orchestrator/       (Python: RPA, watchdog, ATI, Telegram)
├─ core/               (Go: ingest, news, metrics, api)
│  └─ web/             (SvelteKit → build embebido)
├─ db/migrations/
├─ bus_schema/
├─ docs/               (00–05 + adr/)
└─ scripts/            (deploy NT8, utilidades)
```
Los tests viven dentro de cada componente (no hay `tests/` raíz).
