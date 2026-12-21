# 0005 · Ingesta del core: lotes CSV, instrumento desde `sessions` y pendientes

**Estado:** Aceptado · **Fecha:** 2026-12-21

## Contexto
`core/internal/ingest` debe consumir `bus/` de forma idempotente y mover cada archivo a `bus/archive/AAAA-MM-DD/` solo tras el commit (docs/04 §2). Quedaban tres huecos:

1. `docs/03` §3 nombra `trades.csv`, `signals.csv` y `bars_1m.csv`. Si NT anexa filas a ese archivo mientras el core lo archiva, se pierden filas (hueco "atomicidad de CSV incrementales" del contrato v1.0.0).
2. `signals` y `trades` exigen `instrument` (D15), pero el bus no lo trae.
3. La FK a `instruments` exige la fila del contrato antes de la primera barra o señal.

## Decisión
René aprobó (21/12/2026):

| # | Tema | Decisión |
|---|---|---|
| I1 | Nombres de los CSV | El productor escribe lotes cerrados `<mensaje>_<YYYYMMDDTHHMMSSfffZ>.csv` con tmp → rename y nunca anexa. El core consume `^(trades\|signals\|bars_1m)(_[0-9TZ]+)?\.csv$`; el nombre sin sufijo se acepta como lote único |
| I2 | Instrumento | `day_config.json` no se mueve (lo usan RPA y NT). El core lo valida y hace upsert de `sessions(session_date, instrument, mode)`. `signals.instrument` = la fila de `sessions` de su fecha ET; `trades.instrument` = el de su señal. Sin `sessions` ⇒ el archivo queda pendiente |
| I3 | Alta de `instruments` | Solo raíz MES: `tick_size` 0.25, `tick_value` 1.25 USD, `expiry` = tercer viernes del mes del símbolo (CME). Cualquier otra raíz ⇒ archivo inválido |

Reglas de error: violación de esquema o de `CHECK`/tipo en la base ⇒ `bus/rejected/` + `system_events` `BUS_INVALID`. Dependencia faltante (FK) ⇒ el archivo queda en `bus/` y se reintenta en cada barrido, con un único `BUS_PENDING`.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Un `trades.csv` anexado y offset persistido por el core | Productor más simple | Requiere tabla de offsets (cambio de esquema); no se puede archivar hasta EOD; la rotación diaria es frágil |
| Instrumento por regla de roll calculada en Go | No depende de `day_config` | Duplica la lógica de roll del RPA y puede discrepar el día del roll |
| Rechazar señales sin `sessions` | Falla visible | Pierde datos válidos que llegan antes que el `day_config` |

## Consecuencias
- **Positivas:** el archivado no compite con el productor; reprocesar (reinicio, caída entre commit y rename) no genera duplicados; el instrumento del día tiene una sola fuente.
- **Negativas:** el productor C# debe generar un nombre por lote. Los backtests sin `day_config` quedan pendientes hasta que exista el importador del Strategy Analyzer (docs/04 §2).
- **Riesgos:** si un mismo día tiene dos filas de `sessions` (cambio de `instrument` en el `day_config`), las señales de ese día se rechazan como ambiguas, a propósito.

## Referencias
`docs/03` §3 v0.4 · `docs/04` §2 v0.5 · `docs/adr/0003` · `docs/adr/0004` · `core/internal/ingest`, `core/internal/db`.
