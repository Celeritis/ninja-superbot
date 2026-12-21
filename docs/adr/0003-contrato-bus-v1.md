# 0003 · Contrato del bus v1.0.0

**Estado:** Aceptado · **Fecha:** 2026-12-21

## Contexto
`docs/03` §3 lista los campos de los 6 mensajes del bus, pero no sus tipos, unidades ni formatos. Sin eso, C#, Python y Go pueden interpretar distinto el mismo archivo. Además, `signals.csv` no traía `run_mode` ni `strategy_version`, que la tabla `signals` de `docs/04` sí exige.

## Decisión
René aprobó (21/12/2026) las siguientes resoluciones, materializadas en `bus_schema/*.schema.json` v1.0.0:

| # | Tema | Decisión |
|---|---|---|
| A1 | `day_config.version` | Versión semver del contrato (`1.x.y`); NT rechaza un major distinto |
| A2 | `bars_1m.ts` | Inicio de la vela; NT8 sella al cierre ⇒ el productor resta 1 min |
| A3 | `instrument` | Nombre NT8 con vencimiento (`MES 03-27`) |
| A4 | `signal_id`, `trade_uuid` | UUID v4 |
| A5 | Unidades | `daily_pnl` USD neto, realizado + no realizado; `mae`/`mfe` en puntos, ≥ 0 |
| A6 | `strategy_version` | Semver `X.Y.Z` |
| A7 | Enums | `exit_reason`: `STOP, TARGET, BREAKEVEN, TIME_STOP, VWAP_TRAIL, FLAT_EOD, RISK_FLATTEN, MANUAL`. `reject_reason`: `NEWS_BLOCK, VWAP_SIDE, VWAP_SLOPE, ROOM, DIRECTION_DONE, MAX_TRADES, OUTSIDE_WINDOW, LOCKED` (los filtros de día no generan señales) |
| A8 | `filters_json` | Objeto cerrado: `close, orh, orl, vwap, vwap_slope, room_r, stop_pts, in_news_block` |
| A9 | `signals.csv` | Suma `run_mode` y `strategy_version`; `docs/03` §3 pasa a v0.3 |

Convenciones comunes: Draft 2020-12, `additionalProperties: false`, `ts` UTC solo con `Z` y como máximo milisegundos, `signals.ts` en minuto múltiplo de 5, `instrument` solo con vencimientos trimestrales (03, 06, 09, 12), precios MES `multipleOf 0.25`, CSV descripto como una fila ya tipada (vacío = `null`).

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| `bars_1m.ts` al cierre (convención NT8) | Sin conversión en el productor | Choca con la convención SQL/dashboard; riesgo de look-ahead al unir con señales |
| IDs deterministas (`fecha-hora-dirección`) | Legibles | Colisionan entre backtest y sim del mismo día |
| Inferir `run_mode` de señales desde `trades`/`heartbeat` | Sin cambio de spec | Frágil: señales rechazadas no tienen trade; en backtest no hay heartbeat |

## Consecuencias
- (+) Contrato validable en CI (`check-jsonschema`) y por cada consumidor.
- (+) Señales rechazadas quedan atribuibles a versión y modo, como pide `docs/04` §2.
- (−) Validaciones entre campos (inicio < fin de ventana, `h ≥ max(o,c)`, `exit_ts ≥ entry_ts`) quedan del lado del consumidor.
- Productores y consumidores se adaptan en PRs separados, después del merge.
