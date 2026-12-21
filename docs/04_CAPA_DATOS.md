# 04 · Capa de datos y análisis — v0.6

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
| `backtest_runs` | `id PK, strategy_version FK, params jsonb, data_from, data_to, n_trades, expectancy_r, t_stat, dsr, passed, created_at` — un intento por fila, incluidos los descartados (`docs/05` §5); N = intentos sobre el mismo rango de datos |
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
- Un upsert de señal que cambie `run_mode`/`strategy_version` de una señal ya referenciada por un trade viola la FK ⇒ lote a `bus/rejected/`. Valores con más de 2 decimales en columnas `numeric(…,2)` sin `multipleOf` en el esquema (`fees`, `r_pts`, `mae`, `mfe`) ⇒ inválido, sin redondeo silencioso. Un lote que modifica filas existentes de `trades`/`signals` se aplica y deja `system_events` `BUS_OVERWRITE` (WARN). Archivos > 64 MiB ⇒ inválidos; los mensajes derivados del archivo se truncan a 256 caracteres.
- `instruments`: alta automática solo para MES (`tick_size` 0.25, `tick_value` 1.25 USD, `expiry` = 3.er viernes del mes del símbolo). Ver `docs/adr/0005`.
- Backtests del Strategy Analyzer: exportar CSV ⇒ importar con `run_mode='backtest'`.
- `heartbeat.json` no se persiste fila por fila: cuando `state_reason` cambia a un valor no nulo, Go inserta en `system_events` (`ts = heartbeat.ts`, `component='nt8'`, `code=state_reason`, `message=state_detail` o el código si es null, `payload` = heartbeat completo). `level`: `CRITICAL` para `EQUITY_FLOOR`; `ERROR` para `CONFIG_INVALID`, `ORDER_REJECTED`, `DISCONNECTED`; `WARN` para el resto de `LOCKED`; `INFO` para el resto de `DONE`. Sin duplicados tras reinicios: antes de insertar, Go compara con el último evento `component='nt8'` del mismo día ET en la base y no inserta si el `code` es igual. La vuelta a `state_reason = null` (p. ej. `RESUME`) no genera fila; la registra el RPA por `/api/events`.
- Señales rechazadas se guardan siempre (permiten simular filtros alternativos sin NT8).

## 3. Noticias
- Calendario económico: proveedor con licencia, a definir en F1c; respaldo CSV manual. Alimenta `day_config.mode`.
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

## 5. Dashboard (MVP)
1. En vivo · 2. Curva de capital + DD por `run_mode` · 3. Distribución de R + expectativa móvil 20 · 4. Calendario térmico · 5. Cortes · 6. Backtest vs vivo.

## 6. Seguridad y operación
- Postgres en `localhost`, `scram-sha-256`; roles creados por la migración 0001, sin contraseña en el SQL (se asigna desde Credential Manager):
  - `admin`: dueño de todos los objetos.
  - `ingest`: SELECT/INSERT/UPDATE (sin DELETE) + `EXECUTE refresh_daily_metrics()` (SECURITY DEFINER, porque el REFRESH exige ser dueño).
  - `app_ro`: SELECT.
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
