# 0009 · Estrategia OrbVwapMes: motor puro y lecturas de la spec

**Estado:** Aceptado · **Fecha:** 2026-12-21

## Contexto
F1a implementa `OrbVwapMes` (docs/02). La spec dejaba abiertos puntos que cambian el resultado del backtest o el riesgo: resolución de la gestión intra-trade, lectura del time stop, qué es un "ganador", redondeo del bracket a tick, cómo se evalúa el espacio ≥ 1R y de dónde sale el PnL semanal en vivo. Además, la lógica tenía que poder testearse sin NinjaTrader (D10).

## Decisión
René aprobó el diseño y las decisiones 1–5 el 21/12/2026.

**Estructura.** Toda la lógica vive en módulos puros (`OrbEngine`, `SignalORB`, `VwapCalc`, `PreMarketLevels`, `RiskGuard`, `TradeManager`). `OrbEngine` recibe eventos (vela 5m, vela 1m, tick, fills, rechazos, desconexión, `control.json`) con horas ET y UTC, y devuelve comandos (`Enter`, `MoveStop`, `Exit`) y filas para `IBusWriter`. `OrbVwapMes.cs` solo traduce NT8 ↔ motor.

| # | Tema | Decisión |
|---|---|---|
| 1 | Gestión intra-trade | Break-even, time stop y MAE/MFE sobre una serie de 1 tick (BIP 2). Entradas y salidas se envían a esa serie, así que en histórico stop/target se resuelven con ticks (docs/05 §2) |
| 2 | Time stop | Al cumplirse `TimeStopMin` desde el fill, sale si el PnL actual es < 0,5R (pseudocódigo §10) |
| 3 | Ganador | PnL neto en USD > 0 (después de comisiones) ⇒ `DONE`/`WINNER` |
| 4 | Redondeo | Stop hacia arriba al tick y reacotado a `StopMax` (tope eliminado por el ADR 0012); target = `floor(TargetR × stopTicks)` |
| 5 | PnL semanal en vivo | Pendiente: campo nuevo en `day_config` calculado por el core (contrato v1.3.0, a proponer). Hasta entonces el motor acumula la semana con lo que procesa: exacto en backtest, parcial en vivo |

**Lecturas de la spec aplicadas** (docs/02 v0.5): el OR se cierra con la vela 09:45 antes de evaluar señal (la primera señal posible es 09:50); la vela 5m se procesa cuando el VWAP incluye la 1m de la misma hora; espacio ≥ 1R por señal desde el cierre al nivel más cercano en la dirección (sin nivel = sin límite; sin niveles previos ⇒ `FILTER_FAIL`); orden de rechazo `OUTSIDE_WINDOW → MAX_TRADES → DIRECTION_DONE → NEWS_BLOCK → VWAP_SIDE → VWAP_SLOPE → ROOM`; `day_config` se lee a partir de las 09:30 ET; variante B ⇒ `CONFIG_INVALID` en F1a.

**Robustez (revisión de riesgo).** Un veredicto de día (`NO_TRADE`, `CONFIG_INVALID`, ganador, cupo, ventana) que llega con `LOCKED` activo queda como estado previo, así que un `RESUME` no lo saltea. Un `LOCKED` solo escala a un motivo más grave. Las salidas rechazadas se reintentan en el próximo tick o vela 1m. En sim/vivo el histórico no abre entradas (las órdenes ahí son virtuales). `ConnectionLossHandling = KeepRunning` para no perder un `LOCKED` al reconectar.

## Consecuencias
- La lógica de la spec queda cubierta por tests xUnit sin NT8; la Strategy se valida en Playback (hilo local).
- Backtest más lento por la serie de 1 tick.
- Abiertos (no bloquean F1a): los `LOCKED` y el PnL del día viven en memoria y se pierden si NT8 reinicia; el backtest necesita una fuente por día de ventanas de noticias y días `NO_TRADE` (CSV de `econ_events`) y slippage de 1 tick configurado (F2).
