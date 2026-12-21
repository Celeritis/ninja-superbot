# 02 · Estrategia ORB + VWAP — Especificación v0.6

> **Cambios v0.6:** el "Conectando" inicial de NT8 al activar la estrategia no es una desconexión (§7). Sin cambios de valores.

> **Cambios v0.5:** precisiones aprobadas para F1a, sin cambiar valores de §9: el OR se cierra con la vela de 09:45 antes de evaluar señal (§2); el espacio se evalúa por señal (§3); ganador = PnL neto > 0 (§5); redondeo a tick del bracket y time stop por PnL actual (§6). Ver `docs/adr/0009`.

> **Cambios v0.4:** el "no se puede leer" de §1 admite hasta 3 reintentos de I/O de 50 ms ante archivo en uso; el contenido inválido sigue sin reintento. Con `NewsBlockSource = DayConfig` (sim/vivo), un `day_config.json` ausente también deja el día sin operar (§1, §9). Los montos de `day_config` solo pueden endurecer los límites de RiskGuard (§7). Ver `docs/adr/0008`.

> **Cambios v0.3:** configuración inválida ⇒ día sin operar (fail-closed). Afecta §1 y §9. Ver `docs/adr/0006`.

> **Cambios v0.2:** nuevo parámetro `NewsBlockWindows` (bloqueo de entradas alrededor de datos macro de las 10:00 ET: ISM, JOLTS, confianza del consumidor, etc.). Afecta §1, §3, §5, §9 y §10.

## 1. Pre-market (automático)
Calcular antes de 9:30 ET: PDH, PDL, PDC (RTH previa), ONH, ONL (18:00–9:30 ET), gap = open − PDC, ATR(14) diario.
Leer `day_config.json`:
- `mode`: `TRADE` / `NO_TRADE`. FOMC ⇒ `NO_TRADE`.
- `news_block_windows`: lista de ventanas ET del día, p. ej. `["09:58-10:05"]`. La arma el core a partir de `econ_events` (eventos de impacto alto dentro de 9:45–11:00 ET). Lista vacía = sin bloqueos.

**Configuración inválida ⇒ día sin operar (fail-closed).** Si `day_config.json` existe pero no se puede leer, no es JSON válido, no cumple `bus_schema/day_config.schema.json` trae un major de `version` distinto o un `date_et` distinto del día de sesión ET actual (archivo viejo), o si alguna ventana de noticias (de `day_config` o del parámetro `NewsBlockWindows` cuando se usa) tiene formato inválido, inicio ≥ fin o se solapa con otra, la estrategia pasa a `DONE` desde `PRE_MARKET` y no abre entradas en todo el día. El motivo se publica en `heartbeat.state_reason = CONFIG_INVALID` con el detalle en `state_detail` (contrato v1.1.0) y en el log de NT8. Con `NewsBlockSource = DayConfig` (sim/vivo), un `day_config.json` **ausente** también pasa a `DONE` + `CONFIG_INVALID` (así no se pierde un `NO_TRADE` de FOMC si el RPA no llegó a escribirlo); el directorio del bus inexistente cuenta como configuración inválida. No hay reintento (salvo hasta 3 reintentos de I/O de 50 ms si el archivo está en uso por el rename del RPA, `docs/adr/0008`) ni valor por defecto de reemplazo: una configuración presente pero rota nunca habilita operar.

## 2. Opening Range
- Velas 5 min de 9:30 a 9:45 ET (3 velas) ⇒ ORH, ORL, ORmid, ORw. El OR se cierra con la vela que cierra 09:45 **antes** de evaluar señal con esa misma vela; la primera señal posible es la de 09:50. Si falta una de las 3 velas ⇒ `DONE` (`FILTER_FAIL`).

## 3. Filtros (todos deben pasar)
| Filtro | Regla | Parámetro |
|---|---|---|
| Ancho | `ORwMin ≤ ORw ≤ ORwMax` | 4 / 14 pts |
| Modo | `day_config.mode == TRADE` | — |
| Espacio | distancia del cierre de la vela de señal al nivel más cercano (PDH/PDL/ONH/ONL) en la dirección del trade ≥ 1R (R = stop en puntos); sin nivel en esa dirección = sin límite. Se evalúa por señal (`reject_reason = ROOM`); sin niveles previos disponibles ⇒ `DONE` (`FILTER_FAIL`) | `RoomMinR = 1.0` |
| Noticias | la hora ET de **ejecución** de la entrada no cae dentro de ninguna ventana de `NewsBlockWindows` | `["09:58-10:05"]` cuando hay dato de 10:00 |

El filtro de noticias se evalúa en cada señal (no descarta el día): una señal bloqueada se registra con `reject_reason = NEWS_BLOCK` y la estrategia sigue `ARMED` para señales posteriores.

## 4. VWAP
Propio, anclado 9:30 ET, sobre serie secundaria de 1 min: `Σ(TP·V)/ΣV`, TP = (H+L+C)/3.
Pendiente: `VWAP[0] − VWAP[3 barras 5m]`.

## 5. Entrada
- **Long:** cierre 5m > ORH ∧ Close > VWAP ∧ pendiente ≥ 0 ∧ espacio ≥ 1R ⇒ market en la apertura siguiente.
- **Short:** espejo con ORL.
- Ventana: 9:45–11:00 ET, **excluyendo** `NewsBlockWindows`.
  - Ejemplo: con `09:58-10:05`, la señal de la vela que cierra 10:00 (ejecución 10:00) se rechaza; la de la vela que cierra 10:05 (ejecución 10:05) se permite si sigue cumpliendo las condiciones.
- Posición abierta al iniciar una ventana de bloqueo: se mantiene con su stop y target (el bloqueo afecta solo nuevas entradas).
- Máx. 1 por dirección, 2 por día. Tras un ganador (PnL neto en USD > 0, después de comisiones) ⇒ `DONE`. Con ambas direcciones usadas o `MaxTradesDay` alcanzado ⇒ `DONE` (motivo `MAX_TRADES`).
- Variante B (backtest): stop order en ORH + 1 tick.

## 6. Salidas
| Regla | Valor |
|---|---|
| Stop inicial | `clamp(0.5 × ORw, 3, 6)` pts ($15–30), redondeado hacia arriba al tick y reacotado a `StopMax` |
| Target | 1,8R (`TargetR`), en ticks: `floor(1,8 × stopTicks)` |
| Break-even | a +1R ⇒ stop a entrada + 1 tick |
| Time stop | a los 60 min del fill, si el PnL actual es < +0,5R ⇒ salir (se evalúa en cada tick desde ese momento) |
| Flat forzado | 15:50 ET |

Variante B: trailing por VWAP en lugar de target fijo.

## 7. RiskGuard (cuenta $500)
- 1 contrato.
- Pérdida diaria máx. $50 ⇒ `LOCKED`.
- Pérdida semanal máx. $100 ⇒ `LOCKED` hasta lunes.
- Equity < $350 ⇒ `LOCKED` (motivo `EQUITY_FLOOR`), apagado total y revisión.
- Orden rechazada / desconexión de datos ⇒ flatten + `LOCKED`. El "Conectando" que NT8 informa al activar la estrategia, antes de la primera conexión, no cuenta como desconexión; un enlace caído, sí.
- `day_config` solo puede endurecer estos límites: pérdida diaria efectiva = `min(DailyLossUSD, daily_loss_usd)`, semanal = `min(WeeklyLossUSD, weekly_loss_usd)`, piso = `max(EquityFloorUSD, equity_floor_usd)`. Un monto más laxo que el parámetro se ignora.

## 8. Máquina de estados
```
PRE_MARKET → BUILDING_OR → FILTER_CHECK ─falla→ DONE
                                └─ok→ ARMED ⇄ IN_POSITION → DONE
* → LOCKED
```

## 9. Parámetros (`[NinjaScriptProperty]`)
`ORMinutes=15, ORwMin=4, ORwMax=14, StopFactor=0.5, StopMin=3, StopMax=6, TargetR=1.8, BEatR=1.0, TimeStopMin=60, LastEntryET=11:00, FlatET=15:50, MaxTradesDay=2, DailyLossUSD=50, WeeklyLossUSD=100, EquityFloorUSD=350, EntryMode={CloseConfirm,StopOrder}, ExitMode={FixedTarget,VwapTrail}, NewsBlockWindows="09:58-10:05", NewsBlockSource={DayConfig,Manual}`.

- `NewsBlockWindows`: string `HH:mm-HH:mm[;HH:mm-HH:mm…]` en ET. Valor usado solo si `NewsBlockSource = Manual` (backtest/Playback). Con `DayConfig`, si `day_config.json` no existe el día no se opera (§1). Ventanas semiabiertas `[inicio, fin)` sobre la hora ET de ejecución, sin espacios. Valor inválido ⇒ día sin operar (§1).
- `NewsBlockSource = DayConfig` (vivo/sim): se usan las ventanas de `day_config.news_block_windows`.
- En backtest, las ventanas por día se cargan desde un CSV exportado de `econ_events` para no sesgar el resultado.

## 10. Pseudocódigo
```
OnBarClose(5m):
  if state==ARMED && etTime in [LastORbar, LastEntryET]:
    if InNewsBlock(etExecTime): LogSignal(reject=NEWS_BLOCK); return
    if Close>ORH && Close>VWAP && vwapSlope>=0 && !longDone && roomLong>=R:
       EnterLong(1); SetStop(entry-stopPts); SetTarget(entry+TargetR*stopPts)
    elif Close<ORL && Close<VWAP && vwapSlope<=0 && !shortDone && roomShort>=R:
       EnterShort(1); ...
OnEachTick (en posición):
  if pnlPts >= BEatR*stopPts → mover stop a BE+1tick
  if minutesInTrade>=TimeStopMin && pnlPts<0.5*stopPts → Exit
  if dailyPnL <= -DailyLossUSD → Flatten; state=LOCKED
```
