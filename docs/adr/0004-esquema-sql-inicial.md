# 0004 · Esquema SQL inicial (migración 0001)

**Estado:** Aceptado · **Fecha:** 2026-12-21

## Contexto
`docs/04` §1 lista tablas y columnas clave pero no tipos, restricciones ni roles. El contrato del bus v1.0.0 (`docs/adr/0003`) no trae algunos datos que la base necesita (`instrument` en señales/trades, PnL en USD) y `docs/05` §5 exige registrar cada intento de backtest con su resultado.

## Decisión
René aprobó (21/12/2026) S1–S4, S6 y S7. S5 se implementó como se propuso y queda pendiente de su confirmación.

| # | Tema | Decisión |
|---|---|---|
| S1 | Enumerados | `text` + `CHECK` con los valores de A7; se cambian con migraciones nuevas, sin `ALTER TYPE` |
| S2 | Tipos | Precios `numeric(10,2)`, USD `numeric(12,2)`, `timestamptz` UTC, UUID nativo, sin extensiones |
| S3 (D1) | `instrument` en `signals`/`trades` | NOT NULL + FK a `instruments`; Go lo completa desde el `day_config` del día |
| S4 (D2) | `pnl_gross`/`pnl_net` | Los calcula Go: (exit−entry)·signo·(tick_value/tick_size)·1 contrato; `CHECK pnl_net = pnl_gross − fees` |
| S5 (D3) | FK a `strategy_versions` | Go da de alta la versión al verla por primera vez; `params` y `git_sha` nullable |
| S6 | Registro de intentos | Tabla `backtest_runs` aparte (una fila por intento); no columnas en `strategy_versions` |
| S7 | Roles | `admin` dueño, `ingest` SELECT/INSERT/UPDATE sin DELETE, `app_ro` SELECT; sin contraseñas; refresh de `mv_daily_metrics` por función SECURITY DEFINER |

## Consecuencias
- La ingesta debe cargar `signals` antes que `trades` (o diferir la FK en la transacción).
- `fills.fill_id` es el id de ejecución del productor (texto) para que la ingesta sea idempotente; hoy no hay productor de fills.
- El `down` de 0001 elimina los roles, que son globales del clúster.
