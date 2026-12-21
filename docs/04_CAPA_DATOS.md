# 04 · Capa de datos y análisis — v0.3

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
| Tabla | Columnas clave |
|---|---|
| `strategy_versions` | `version PK, git_sha, params jsonb, created_at` |
| `instruments` | `symbol PK, root, expiry, tick_size, tick_value` |
| `sessions` | `session_date, instrument (PK compuesta), pdh, pdl, pdc, onh, onl, gap, atr14, orh, orl, orw, mode, skip_reason` |
| `signals` | `signal_id PK, ts, session_date, direction, taken, reject_reason, filters jsonb, strategy_version, run_mode` |
| `trades` | `trade_uuid PK, signal_id FK, side, entry_ts, entry_px, exit_ts, exit_px, stop_px, target_px, r_pts, pnl_gross, fees, pnl_net, mae, mfe, slippage_ticks, exit_reason, run_mode, strategy_version` |
| `fills` | `fill_id PK, trade_uuid FK, ts, px, qty, order_type` |
| `bars_1m` | `instrument, ts (PK compuesta), o, h, l, c, v` + índice BRIN en `ts` |
| `econ_events` | `id PK, ts_utc, country, name, impact, actual, forecast, previous, source` |
| `news_headlines` | `id PK, ts_utc, source, title, url UNIQUE, tags text[]` |
| `session_events` | `session_date, event_id` (relación día ↔ evento) |
| `system_events` | `id PK, ts, component, level, code, message, payload jsonb` |
| `mv_daily_metrics` | vista materializada; refresh en EOD |

`run_mode ∈ {backtest, sim, live}` · todo `timestamptz` en UTC.

## 2. Reglas de ingesta
- Idempotencia: `INSERT … ON CONFLICT (pk) DO UPDATE` sobre `trade_uuid`, `signal_id`, `(instrument, ts)`.
- Archivo procesado ⇒ `bus/archive/AAAA-MM-DD/`. Archivo inválido ⇒ `bus/rejected/` + `system_events`.
- Backtests del Strategy Analyzer: exportar CSV ⇒ importar con `run_mode='backtest'`.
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
- Postgres en `localhost`, `scram-sha-256`; roles `ingest` (RW), `app_ro` (RO), `admin`.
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
