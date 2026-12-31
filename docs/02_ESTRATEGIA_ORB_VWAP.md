# 02 · Estrategia ORB + VWAP — Especificación v0.10

> **Cambios v0.10:** límites de riesgo para una cuenta de USD 25.000 y tope nuevo de USD 125 por operación, `MaxTradeRiskUSD` (§7, §7.2, §9). No cambian señales, filtros ni salidas. **Pendiente de implementar** en `nt8/`: el código conserva límites de USD 50, 100 y 350. Los dos primeros son más estrictos, pero **un piso de USD 350 no protege una cuenta de USD 25.000**: no se opera esa cuenta, ni en sim como evidencia, hasta implementar v0.10. Ver `docs/adr/0016`.

> **Cambios v0.9.2:** precios y órdenes que caen en el mismo incidente cuentan como un solo corte, y al arrancar se reenvían las velas de la sesión (§7.1). Si NT8 cierra la conexión y deshabilita la estrategia, la reactiva el RPA (`docs/03` §4.1). El conteo y el reenvío están en la estrategia 0.3.2; la reactivación, **pendiente de implementar**. Ver `docs/adr/0014`.

> **Cambios v0.9.1:** se define la salida `VwapTrail` (§6) y se agregan `BreakEvenOn` y `TimeStopOn` (§9) para las pruebas de F2 (`docs/05` §2.1). Los valores para sim/vivo no cambian. Ver `docs/adr/0013`.

> **Cambios v0.9:** el ancho del OR se mide contra el ATR(14) diario, no en puntos (§1, §3); el stop es medio rango, sin mínimo ni tope en puntos (§6); una entrada solo se envía si la pérdida posible con costos cabe en lo que resta del límite diario, del semanal y hasta el piso de equity (§7.2); no se opera si el costo supera 0,15R (§3). Cambia parámetros de §9. Aprobado por René el 22/12/2026; **pendiente de implementar** en `nt8/`: hasta entonces el código usa los valores de v0.8. Ver `docs/adr/0012`.

> **Cambios v0.8.4:** precisiones de §7.1 al implementarla: una contradicción con la cuenta se confirma con dos lecturas seguidas, una orden en transición no cuenta como contradicción, hasta 3 cierres seguros por día, una posición interna de NT8 desfasada bloquea a los 60 s, y en Playback se mantiene la regla anterior. Sin cambios de valores en §9.

> **Cambios v0.8.3:** precisión de §1 al implementarla: un arranque posterior a `LastEntryET` termina en `WINDOW_CLOSED`, no en `CONFIG_INVALID`. Sin cambios de valores.

> **Cambios v0.8.2:** de noche, la exigencia de velas dentro del corte rige solo con 5 minutos o más de mercado abierto (§7.1): el mantenimiento diario y los minutos sin operaciones no tienen velas y dejaban el día en pausa.

> **Cambios v0.8.1:** un `day_config.json` válido de un día anterior cuenta como ausente y se espera el de hoy, en lugar de anular el día (§1). Ver `docs/adr/0011`.

> **Cambios v0.8:** recuperación ante cortes (§7.1): un corte pausa y se verifica la cuenta, las órdenes y las velas antes de volver a operar, en lugar de bloquear el día; `day_state.json` y un `day_config.json` ausente se esperan hasta `LastEntryET` (§1). Sin cambios de valores en §9; las constantes nuevas de §7.1 son provisionales. Ver `docs/adr/0011`.

> **Cambios v0.7:** en sim/vivo el estado del día y de la semana se recupera de `day_state.json` antes de permitir entradas (§1); posición abierta al arrancar ⇒ cierre y `LOCKED`, y duración de cada bloqueo (§7); una señal que no se pudo escribir no se opera (§5). Sin cambios de valores en §9. Ver `docs/adr/0010`.

> **Cambios v0.6:** el "Conectando" inicial de NT8 al activar la estrategia no es una desconexión (§7). Sin cambios de valores.

> **Cambios v0.5:** precisiones aprobadas para F1a, sin cambiar valores de §9: el OR se cierra con la vela de 09:45 antes de evaluar señal (§2); el espacio se evalúa por señal (§3); ganador = PnL neto > 0 (§5); redondeo a tick del bracket y time stop por PnL actual (§6). Ver `docs/adr/0009`.

> **Cambios v0.4:** el "no se puede leer" de §1 admite hasta 3 reintentos de I/O de 50 ms ante archivo en uso; el contenido inválido sigue sin reintento. Con `NewsBlockSource = DayConfig` (sim/vivo), un `day_config.json` ausente también deja el día sin operar (§1, §9). Los montos de `day_config` solo pueden endurecer los límites de RiskGuard (§7). Ver `docs/adr/0008`.

> **Cambios v0.3:** configuración inválida ⇒ día sin operar (fail-closed). Afecta §1 y §9. Ver `docs/adr/0006`.

> **Cambios v0.2:** nuevo parámetro `NewsBlockWindows` (bloqueo de entradas alrededor de datos macro de las 10:00 ET: ISM, JOLTS, confianza del consumidor, etc.). Afecta §1, §3, §5, §9 y §10.

## 1. Pre-market (automático)
Calcular antes de 9:30 ET: PDH, PDL, PDC (RTH previa), ONH, ONL (18:00–9:30 ET), gap = open − PDC, ATR(14) diario.

**ATR(14) diario:** media simple del rango verdadero de las 14 RTH previas (09:30–16:00 ET), con datos hasta la RTH anterior, nunca de la de hoy. Rango verdadero = `max(H, C previo) − min(L, C previo)`, con el cierre de la RTH anterior; hacen falta 15 RTH previas. Las ruedas acortadas cuentan como una más. En un cambio de contrato, el cierre previo es el del mismo contrato o el de una serie ajustada: un salto de roll no es volatilidad. Si faltan RTH ⇒ `DONE` (`FILTER_FAIL`, `state_detail` con el motivo): sin ATR no se puede verificar el ancho.

Leer `day_config.json`:
- `mode`: `TRADE` / `NO_TRADE`. FOMC ⇒ `NO_TRADE`.
- `news_block_windows`: lista de ventanas ET del día, p. ej. `["09:58-10:05"]`. La arma el core a partir de `econ_events` (eventos de impacto alto dentro de 9:45–11:00 ET). Lista vacía = sin bloqueos.

**Configuración inválida ⇒ día sin operar (fail-closed).** Si `day_config.json` existe pero no se puede leer, no es JSON válido, no cumple `bus_schema/day_config.schema.json`, trae un major de `version` distinto o un `date_et` posterior al día de sesión ET actual, o si alguna ventana de noticias (de `day_config` o del parámetro `NewsBlockWindows` cuando se usa) tiene formato inválido, inicio ≥ fin o se solapa con otra, la estrategia pasa a `DONE` desde `PRE_MARKET` y no abre entradas en todo el día. El motivo se publica en `heartbeat.state_reason = CONFIG_INVALID` con el detalle en `state_detail` (contrato v1.1.0) y en el log de NT8. Con `NewsBlockSource = DayConfig` (sim/vivo), un `day_config.json` **ausente**, o válido en todo lo demás pero con un `date_et` anterior al día de sesión ET (el de ayer, que queda en el bus si el RPA no corrió), a las 09:30 ET no anula el día de inmediato: se vuelve a buscar cada 5 s, sin enviar entradas, hasta `LastEntryET`; de un archivo viejo no se usa ningún valor. Si para entonces no apareció el de hoy ⇒ `DONE` + `CONFIG_INVALID` (así no se pierde un `NO_TRADE` de FOMC si el RPA no llegó a escribirlo); el directorio del bus inexistente cuenta como configuración inválida. Un archivo inválido no se reintenta (salvo hasta 3 reintentos de I/O de 50 ms si el archivo está en uso por el rename del RPA, `docs/adr/0008`) ni valor por defecto de reemplazo: una configuración presente pero rota nunca habilita operar.

**Estado del día (`day_state.json`, solo sim/vivo).** Lo exige el tipo de cuenta, no un parámetro: toda cuenta que no sea backtest ni Playback lee el estado que publica el core al pasar a tiempo real y a las 09:30 ET de cada día. En esas cuentas, `NewsBlockSource = Manual` ⇒ `CONFIG_INVALID`. Hasta aplicar el estado no se envían entradas.
1. Escribe sus lotes pendientes y espera a que no queden `signals_*.csv` ni `trades_*.csv` en el bus.
2. Acepta solo un archivo con `ts` posterior a ese momento, `date_et` del día de sesión y `complete = true`. Si falta, está en uso o no cumple alguna de esas condiciones, sigue esperando.
3. Espera hasta `LastEntryET`, sin enviar entradas; mientras tanto el OR, el VWAP y los niveles se siguen calculando y `state` queda en `PRE_MARKET`; al aplicar los archivos se recorren los estados de §8 con el OR ya calculado. Si llega a esa hora sin lograrlo ⇒ `DONE` + `CONFIG_INVALID`, con el motivo en `state_detail`. Si la estrategia arranca después de `LastEntryET`, el día queda en `DONE` (`WINDOW_CLOSED`): no faltó ningún archivo. El estado se sigue leyendo, porque puede traer un bloqueo. A los 120 s de espera desde las 09:30 ET (o desde el arranque, si es posterior) deja un aviso en el log de NT8. Un archivo que no cumple `bus_schema/day_state.schema.json` o con otro major de `version` pasa a ese estado sin esperar.
4. El estado leído **solo endurece** el que haya en memoria: se queda con el bloqueo más grave, el máximo de cada contador y el menor PnL realizado del día; `lock_reason = null` no levanta un `LOCKED` ni un `DONE`. El PnL semanal previo es el del core. Luego aplica la primera condición que se cumpla: `lock_reason` no null ⇒ `LOCKED` con ese motivo; `unresolved_today > 0` sin un trade abierto propio ⇒ `LOCKED` (`ORDER_REJECTED`); `winner` ⇒ `DONE` (`WINNER`); cupo o ambas direcciones usadas ⇒ `DONE` (`MAX_TRADES`). Al final vuelve a evaluar RiskGuard.
5. Si el estado o `day_config` llegan después de las 09:30 ET, solo valen las velas de 5 min que cierran después de aplicarlos: no se persigue una señal anterior.

El día de sesión cambia por reloj ET (00:00), antes de emitir el heartbeat, y no con la primera vela: un heartbeat del día nuevo nunca lleva un bloqueo vencido del anterior.

Backtest y Playback no leen `day_state.json`: la semana se acumula en el motor. Playback usa un `BusDirectory` propio (`docs/03` §3).

## 2. Opening Range
- Velas 5 min de 9:30 a 9:45 ET (3 velas) ⇒ ORH, ORL, ORmid, ORw. El OR se cierra con la vela que cierra 09:45 **antes** de evaluar señal con esa misma vela; la primera señal posible es la de 09:50. Si falta una de las 3 velas ⇒ `DONE` (`FILTER_FAIL`), salvo que falte por un corte: ahí el veredicto espera a la verificación de §7.1.

## 3. Filtros (todos deben pasar)
| Filtro | Regla | Parámetro |
|---|---|---|
| Ancho | `ORw ≤ ORwMaxAtr × ATR(14)`; con `ORwMaxAtr = 0` no hay máximo, pero el ATR se exige igual | `ORwMaxAtr = 0,30` (provisional, ver §9) |
| Costo | `CostRtUSD ≤ MaxCostR × R`, con R en USD (stop × valor del punto) | `MaxCostR = 0,15`, `CostRtUSD = 4,40` ⇒ stop ≥ 6 pts |
| Presupuesto | la pérdida posible con costos cabe en el tope por operación y en lo que resta del día, de la semana y hasta el piso (§7.2) | `MaxTradeRiskUSD`, `DailyLossUSD`, `WeeklyLossUSD`, `EquityFloorUSD` |
| Modo | `day_config.mode == TRADE` | — |
| Espacio | distancia del cierre de la vela de señal al nivel más cercano (PDH/PDL/ONH/ONL) en la dirección del trade ≥ 1R (R = stop en puntos); sin nivel en esa dirección = sin límite. Se evalúa por señal (`reject_reason = ROOM`); sin niveles previos disponibles ⇒ `DONE` (`FILTER_FAIL`) | `RoomMinR = 1.0` |
| Noticias | la hora ET de **ejecución** de la entrada no cae dentro de ninguna ventana de `NewsBlockWindows` | `["09:58-10:05"]` cuando hay dato de 10:00 |

Ancho, costo y presupuesto dependen solo del OR y de los límites del día: se evalúan al cerrar el OR y, si fallan ⇒ `DONE` (`FILTER_FAIL`, con los valores en `state_detail`), sin señales. El mínimo de ancho en puntos deja de existir: lo reemplaza el filtro de costo.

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
- En sim/vivo, la señal tomada se escribe en el bus **antes** de enviar la orden. Si la escritura falla, no se envía la entrada, se descarta esa fila y no consume cupo; un fallo solo de `bars_1m` no la impide. Sin ese registro, un reinicio perdería el cupo usado.
- Variante B (backtest): stop order en ORH + 1 tick.

## 6. Salidas
| Regla | Valor |
|---|---|
| Stop inicial | `StopFactor × ORw` (0,5), redondeado hacia arriba al tick. Sin tope: si el riesgo no cabe, no se opera (§7.2); nunca se achica el stop |
| Target | 1,8R (`TargetR`), en ticks: `floor(1,8 × stopTicks)` |
| Break-even | a +1R ⇒ stop a entrada + 1 tick |
| Time stop | a los 60 min del fill, si el PnL actual es < +0,5R ⇒ salir (se evalúa en cada tick desde ese momento) |
| Flat forzado | 15:50 ET |

**Variante `ExitMode = VwapTrail`:** no hay target. Con cada vela de 5 min cerrada después del fill, si el cierre queda del lado contrario del VWAP (long: Close < VWAP; short: Close > VWAP) se sale a mercado en la apertura siguiente (`exit_reason = VWAP_TRAIL`). El VWAP incluye solo minutos cerrados hasta esa vela. La regla se activa con el primer cierre del lado favorable del VWAP; la vela de señal cuenta, así que en la estrategia rige desde el fill. El stop inicial, el break-even, el time stop y el flat de 15:50 rigen igual; si coinciden, el orden es stop, flat, time stop y VWAP. `target_px` va vacío. Solo para backtest y Playback: §7.1 exige un target activo, así que en sim/vivo ⇒ `CONFIG_INVALID` hasta adaptarla.

## 7. RiskGuard (cuenta de USD 25.000)
- 1 contrato.
- Riesgo máximo por operación, con costos: USD 125 (§7.2).
- Pérdida diaria máx. USD 250 ⇒ `LOCKED`.
- Presupuesto previo a la entrada: §7.2.
- Pérdida semanal máx. USD 500 ⇒ `LOCKED` hasta lunes.
- Equity < USD 22.500 ⇒ `LOCKED` (motivo `EQUITY_FLOOR`), apagado total y revisión.
- Orden rechazada ⇒ flatten + `LOCKED` (`ORDER_REJECTED`). Un corte de conexión o de datos sigue §7.1: solo bloquea (`DISCONNECTED`) si la verificación al volver falla.
- Un reinicio de NT8 no levanta bloqueos (§1): `DAILY_LOSS`, `ORDER_REJECTED` y `DISCONNECTED` duran el día ET; `WEEKLY_LOSS`, hasta el lunes; `EQUITY_FLOOR`, hasta que René corra `superbot-core risk ack` tras la revisión, con la estrategia deshabilitada, y la vuelva a habilitar; `MANUAL_LOCK`, hasta un `RESUME`.
- Posición abierta en la cuenta al arrancar ⇒ se cierra a mercado (`StartBehavior = WaitUntilFlatSynchronizeAccount`) y el día queda `LOCKED` (`ORDER_REJECTED`). Alcanza también a una posición manual en el mismo instrumento. Si a los 30 s con el enlace de órdenes conectado la cuenta no quedó flat, reintenta con la espera creciente de las salidas; agotados los intentos, `state_detail` pide FLATTEN por ATI. Rige esta regla y no la tabla de §7.1: durante esos 30 s solo actúa el cierre de NT8; después, la estrategia usa el cierre seguro de §7.1, que espera el estado terminal de la orden de NT8. Mientras tanto `heartbeat.position` informa la posición real de la cuenta.
- Equity no finito o ≤ 0 = **desconocido** (p. ej. antes de conectar la cuenta): no se envían entradas y no se emite `EQUITY_FLOOR`; con posición abierta y el enlace en `OK` ⇒ flatten + `LOCKED` (`DISCONNECTED`). Durante un corte y su verificación esta regla queda suspendida (§7.1). El piso se evalúa solo en tiempo real, conectado y con una lectura válida (en backtest, siempre).
- PnL semanal en sim/vivo = `week_pnl_before_today_usd` + PnL del día. Un trade sin cierre registrado cuenta como −1R.
- `day_config` solo puede endurecer estos límites: pérdida diaria efectiva = `min(DailyLossUSD, daily_loss_usd)`, semanal = `min(WeeklyLossUSD, weekly_loss_usd)`, piso = `max(EquityFloorUSD, equity_floor_usd)`. Un monto más laxo que el parámetro se ignora.

### 7.1 Cortes y recuperación (sim/vivo)
El estado del enlace se lleva aparte de la máquina de §8. Solo se envían entradas con el enlace en `OK`. Se vuelve a operar por **evidencia**, no por la duración del corte. No aplica a backtest.

```
CORTE ⇄ VERIFICANDO → OK → CORTE
             └─ la cuenta contradice al motor, o vence el plazo con posición o entrada pendiente → LOCKED
```

**Entrada en `CORTE`.** Es el estado inicial al pasar a tiempo real. Desde `OK` lo dispara cualquiera de estos signos, evaluados por reloj y otra vez justo antes de enviar cada entrada:
- órdenes o precios con un estado distinto de `Connected`;
- feed mudo: más de 90 s sin una vela de 1 min entre 09:30 y 16:00 ET, según el calendario de la plantilla de sesión (el contador se reinicia al volver a `OK`);
- más de 30 s sin que corra el temporizador de la estrategia (proceso o VM congelados), o una entrada por enviar con la hora real más de 30 s después del cierre de su vela de señal: esa entrada no se envía.

**Durante el corte.** Con el enlace de órdenes caído no se envía ninguna orden. Una salida pedida en ese lapso (`LOCK`, 15:50, time stop) queda anotada y se ejecuta al terminar la comprobación de cuenta y órdenes. RiskGuard no se evalúa sin precio o equity válidos; se evalúa en la primera lectura válida.

**Comprobaciones (`VERIFICANDO`)**, consultando la cuenta y no esperando eventos:
1. **Cuenta:** la posición real de la cuenta en el instrumento coincide con el motor en lado y cantidad.
2. **Órdenes:** sin posición, ninguna orden activa en el instrumento; con posición, exactamente un stop y un target activos, con el precio que tiene el motor.
3. **Velas:** las de 1 min se vuelven a pedir al proveedor y **reemplazan** a las del corte, incluidas la primera y la última, que pueden estar incompletas. Desde las 09:30 ET no falta ningún minuto (tampoco los de RTH de un día anterior, si el corte los abarcó) y el OR tiene sus 3 velas; de noche, si el tramo cortado abarca 5 minutos o más de mercado abierto (sin contar mantenimiento, fines de semana ni feriados), la respuesta trae al menos una vela de ese tramo. Si faltan, se vuelven a pedir cada 10 s.

Los pasos 1 y 2 dependen solo del enlace de **órdenes** y empiezan a los 15 s de que esté estable, aunque no haya precios. Volver a `OK` exige los tres pasos y 15 s seguidos con órdenes y precios `Connected`, el temporizador corriendo y, entre 09:30 y 16:00 ET, al menos un tick posterior al inicio del corte. Una excepción: con un trade retomado, la gestión del trade no espera a las velas, que solo condicionan nuevas entradas.

**Plazo de los pasos 1 y 2:** 60 s contados desde la primera vez que vuelve el enlace de órdenes. No se reinicia si vuelve a caer antes de completarlos: es el mismo corte. Se cumple al completar los pasos 1 y 2; si el enlace de órdenes cae después, antes de volver a `OK`, es un corte nuevo, con plazo nuevo. Suma al conteo solo si, después de caer órdenes o precios en el corte anterior, ambos volvieron a estar `Connected` en un mismo ciclo del temporizador; si el corte anterior fue por feed mudo, congelamiento o el `CORTE` inicial, la primera caída posterior no suma. Al perder la red, NT8 informa primero la caída de precios y ~2 s después la de órdenes, y eso es un solo corte. Vencido con posición o con una entrada sin confirmar en el motor ⇒ `LOCKED` (`DISCONNECTED`) aunque no haya enlace, y se cierra lo que haya en la cuenta en cuanto vuelva el de órdenes. Vencido con el motor plano y sin entradas pendientes no bloquea si la cuenta también está plana y sin órdenes: sigue sin operar y verificando.

**Corte solo de datos** (precios caídos o feed mudo, con el enlace de órdenes conectado) **y posición abierta:** los pasos 1 y 2 se repiten en cada ciclo del temporizador. Si coinciden, se mantiene el trade; si no, rige la tabla de abajo. El time stop a los `TimeStopMin` (sin precio, el PnL es desconocido ⇒ salir) y el cierre de `FlatET` corren por reloj.

**Recuperación de velas, sin look-ahead:**
- Del pedido solo se usan velas con cierre ET ≤ la hora ET del pedido. El minuto en curso se vuelve a pedir una vez cerrado, y `OK` exige que el último minuto cerrado esté recuperado. Cada minuto entra una sola vez al VWAP.
- Con las velas recuperadas se recalculan OR, VWAP, sus valores de 5 min para la pendiente, niveles y filtros de §3. Toda vela de 5 min con minutos del corte se arma con sus 5 velas de 1 min; no se usa la de la serie primaria. Si falta alguna, esa vela no genera señal.
- Solo generan señal las velas de 5 min que cierran después del rearme: una señal ocurrida durante el corte no se persigue ni se registra.
- Si un filtro de día falla con los datos corregidos ⇒ `DONE` (`FILTER_FAIL`); con un trade abierto, al quedar plano. El recálculo no cambia stop, target ni R de un trade abierto, ni el cupo, ni revierte un `DONE`.
- Las velas corregidas se reenvían a `bars_1m` en un lote nuevo.
- Al terminar la verificación inicial, tras cualquier arranque, se envían a `bars_1m` las velas cerradas de la sesión en curso y de la anterior, en un lote nuevo. La ingesta completa las que falten y corrige las que difieran (`docs/04` §2). No generan señales.

**Al terminar los pasos 1 y 2:**

| Motor / cuenta | Acción |
|---|---|
| Planos, sin órdenes activas | Sigue con las velas y rearma |
| Misma posición, con stop y target activos en su precio, y precio dentro del bracket | Evalúa RiskGuard; si supera un límite, cierra + `LOCKED` con ese motivo. Si no, **retoma el trade**: aplica break-even, time stop y `FlatET` con el precio actual |
| Misma posición, con stop y target activos en su precio, **sin precio válido** | Mantiene el trade con su bracket, repite los pasos 1 y 2 en cada ciclo y aplica `TimeStopMin` y `FlatET` por reloj. Con el primer precio válido rige la fila anterior |
| Había posición y la cuenta está plana, con la ejecución del stop o del target identificada | Registra el trade, cancela la orden sobrante y sigue con las reglas de §5 |
| Posición inversa, de otra cantidad, o posición con el motor plano | Cancela las órdenes, cierra lo que haya en la cuenta + `LOCKED` (`ORDER_REJECTED`) |
| Planos, con órdenes activas | Las cancela + `LOCKED` (`ORDER_REJECTED`) |
| Entrada enviada antes del corte sin confirmar | Cancela la orden, cierra si se ejecutó + `LOCKED` (`DISCONNECTED`) |
| **Cualquier otra combinación**: falta el stop o el target, precio distinto al del motor, órdenes duplicadas, precio válido fuera del bracket, cuenta plana sin ejecución identificada | Cancela las órdenes, cierra lo que haya + `LOCKED` (`DISCONNECTED`) |

**Precisiones de implementación:**
- Una contradicción cierra y bloquea si se repite en dos lecturas seguidas (~1 s): un fill puede estar a medio informar.
- Los pasos 1 y 2 se repiten en cada ciclo hasta volver a `OK`, también con el motor plano; con un trade retomado se detienen hasta que se cierra. Si una lectura posterior ya no confirma la cuenta, deja de estar comprobada y corre un plazo nuevo de 60 s.
- Con una orden en un estado de transición (enviada, cambiando, cancelándose, desconocida), o si la posición interna de NT8 no coincide con la del motor, no se da por comprobada la cuenta: se vuelve a leer hasta el plazo de 60 s. Vencido con posición o entrada pendiente en el motor, rige lo dicho para el plazo vencido; con el motor plano y una posición u orden en la cuenta ⇒ cierre seguro + `LOCKED` (`ORDER_REJECTED`).
- Una salida ya enviada se vuelve a pedir solo si en dos lecturas seguidas no figura activa ni ejecutada: la posición puede tardar en reflejar un fill. Se reenvía una sola vez por trade; si vuelve a perderse ⇒ cierre seguro + `LOCKED` (`DISCONNECTED`). Con el motor gestionando (trade retomado o enlace en `OK`), una salida sin rastro en 5 lecturas seguidas ⇒ lo mismo, sin reenvío.
- **Posición interna desfasada:** cuenta y motor planos, y la Strategy de NT8 conserva una posición. No se envían entradas; a los 60 s ⇒ `LOCKED` (`ORDER_REJECTED`) con el aviso de reiniciar la estrategia. Se vigila también con el enlace en `OK`, y el bloqueo no vence al cambiar de día mientras dure.
- Un precio fuera del bracket se confirma con dos ticks distintos.
- Una orden sobrante del bracket se cancela y se espera hasta 60 s; si sigue activa, rige la fila "Planos, con órdenes activas".
- Un trade cerrado sin ejecución identificada no se escribe en el bus y cuenta como −1R en el PnL del día.
- El cierre seguro usa la salida de la propia estrategia si su posición coincide con la de la cuenta, y si falla dos veces, una orden de la cuenta. Hasta 3 cierres seguros con órdenes de cierre por día ET, y 10 contando los que solo cancelan: si la posición o la orden reaparece otra vez, algo externo la abre y se pide FLATTEN por ATI. Ese pedido no vence al cambiar de día. El cierre no espera los 15 s de enlace estable, pero se da por terminado recién entonces: recién reconectada, la cuenta puede figurar plana sin estarlo.
- Playback no usa §7.1: su reloj no es el real. Ahí un corte sigue bloqueando el día.

**Cierre seguro.** Se pide cancelar las órdenes activas y se espera a que cada una quede en estado terminal; recién ahí se lee la posición de la cuenta y se cierra solo ese lado y cantidad. Con una orden sin estado terminal no se envía el cierre: se vuelve a consultar con la espera creciente de las salidas. La cancelación y el cierre comparten un único presupuesto de reintentos (48 s en total, que se pausan sin reiniciarse si cae el enlace); agotado, la estrategia no envía más órdenes y `state_detail` pide FLATTEN por ATI. A las 15:50 ET, una verificación en curso pasa directo al cierre seguro, sin esperar el resto del plazo. Si el enlace cae con las protecciones ya canceladas, el cierre es lo primero que se ejecuta al volver el de órdenes, sin esperar los 15 s. Una entrada que se llena después del `LOCKED` se cierra igual.

**Vivo.** Tras una caída del enlace de órdenes, retomar el trade queda deshabilitado (cierra + `LOCKED`) hasta comprobar con el bróker real qué pasa con el stop y el target con NT8 desconectado (`docs/adr/0011`, prueba 9). Un corte solo de datos, sin caída de órdenes, mantiene el trade.

**Cuándo termina el día:**
- Las velas no se completan antes de `LastEntryET` ⇒ `DONE` (`WINDOW_CLOSED`, `state_detail` = "Velas del corte sin recuperar"), sin bloqueo; con un trade abierto, al quedar plano: hasta entonces sigue `IN_POSITION` con toda la gestión de §6 y RiskGuard.
- Tercer corte contado entre 09:30 y `LastEntryET` del mismo día ET ⇒ `LOCKED` (`DISCONNECTED`); con un trade retomado, al quedar plano. El `CORTE` inicial no cuenta y el contador se pierde si NT8 reinicia.
- Fuera de esa ventana, un corte sin posición ni órdenes nunca bloquea por su duración.

**Corte largo:** NT8 deja de reintentar (~105 s en la prueba del 23/12/2026), cierra la conexión y deshabilita la estrategia. Desde ahí la estrategia no puede actuar: rige `docs/03` §4.1. Al reactivarla se aplican §1 y §7 como en cualquier arranque.

La recuperación nunca levanta un `LOCKED` ni un `DONE`. Tras un reinicio de NT8 rigen §1 y §7: el estado sale de `day_state.json` y una posición abierta se cierra. Cada corte deja en el log inicio, fin, signo que lo disparó y resultado.

En un trade retomado, MAE y MFE salen de los ticks recibidos, las velas de 1 min recuperadas y el precio de salida; si las velas no llegaron, se calculan con lo disponible y se avisa en el log. El slippage usa el precio real de ejecución.

Constantes provisionales, a calibrar con los cortes que registre F3; cambiarlas requiere aprobación: 90 s, 30 s, 15 s, 10 s, 60 s y 3 cortes. Los 48 s de reintentos y los 120 s del watchdog (`docs/03` §4) se cambian juntos.

### 7.2 Presupuesto de riesgo antes de entrar

```
pérdida posible = stop (pts) × valor del punto + CostRtUSD
resta del día   = pérdida diaria efectiva + PnL neto realizado del día
resta semanal   = pérdida semanal efectiva + PnL neto realizado de la semana, incluido hoy
resta al piso   = equity − piso efectivo
presupuesto     = el menor entre MaxTradeRiskUSD y los tres anteriores
```

Con pérdida posible > presupuesto no se envía la entrada. R sale del OR, así que el control se hace al cerrarlo o recalcularlo (§7.1), al aplicar `day_state` o `day_config`, al cerrar cada trade y otra vez justo antes de enviar cada entrada; si no cabe ⇒ `DONE` (`FILTER_FAIL`, `state_detail` con la pérdida posible, el presupuesto y cuál de los cuatro límites lo fija). Sin OR todavía, queda para `FILTER_CHECK`. Precedencia: `LOCKED`, `WINNER`, `MAX_TRADES` y, por último, este control. Los límites efectivos son los de §7, ya endurecidos por `day_config`. Con equity desconocido rige §7: no hay entradas, y el control espera la primera lectura válida. El control no reemplaza a RiskGuard, que sigue evaluando cada tick.

Con `MaxTradeRiskUSD = 125` y `CostRtUSD = 4,40`, el stop máximo operable es de 24 pts (OR de hasta 48). Tras un stop completo entra un segundo trade si cabe en lo que resta: después de un stop de 24 pts quedan USD 125,60, así que un tick extra de deslizamiento ya impide otro igual. Tras cuatro stops máximos en la semana (USD 497,60) no hay más trades hasta el lunes.

Con el stop mínimo de 6 pts la pérdida posible es de USD 34,40. Por eso, con equity menor a USD 22.534,40 el bot no opera aunque no haya llegado al piso ni esté `LOCKED`: no se recupera solo y requiere revisión. El motivo queda en `state_detail`.

La cuenta de simulación tiene que arrancar con USD 25.000: con otro saldo, el piso y los porcentajes no representan el plan.

Un gap o un slippage mayor al estimado puede superar el presupuesto: el control acota la pérdida prevista, no la garantiza.

Valores no finitos, `CostRtUSD ≤ 0`, `MaxCostR ≤ 0`, `StopFactor ≤ 0` u `ORwMaxAtr < 0` ⇒ `CONFIG_INVALID`. En sim/vivo, también un `MaxTradeRiskUSD` mayor a 125 o ≤ 0, un `DailyLossUSD` mayor a 250, un `WeeklyLossUSD` mayor a 500 o un `EquityFloorUSD` menor a 22.500: los valores de backtest no pueden llegar a una cuenta.

Un fill de entrada desconocido se cierra y bloquea como hasta ahora; su R se registra con el stop del OR vigente y, sin OR, con 6 pts.

**Backtest de edge (E0–E9 de `docs/05`):** se corre en R, sin límites en USD: `MaxTradeRiskUSD`, `DailyLossUSD`, `WeeklyLossUSD` y `EquityFloorUSD` se fijan en valores que no actúan y quedan registrados en los `params` de la corrida. Si actuaran, el resultado mediría el capital y no la estrategia. El informe de F2 suma, sin ser gate, los mismos resultados solo con los trades que pasan este control con los límites de vivo: es la muestra que de verdad se operaría.

## 8. Máquina de estados
```
PRE_MARKET → BUILDING_OR → FILTER_CHECK ─falla→ DONE
                                └─ok→ ARMED ⇄ IN_POSITION → DONE
* → LOCKED
```
El estado del enlace (§7.1) es independiente: durante un corte la máquina conserva su estado y `heartbeat.connected` informa si órdenes y precios figuran `Connected` en NT8 (`docs/03` §4).

## 9. Parámetros (`[NinjaScriptProperty]`)
`ORMinutes=15, AtrDays=14, ORwMaxAtr=0.30, StopFactor=0.5, MaxCostR=0.15, CostRtUSD=4.40, TargetR=1.8, BEatR=1.0, BreakEvenOn=true, TimeStopMin=60, TimeStopOn=true, LastEntryET=11:00, FlatET=15:50, MaxTradesDay=2, MaxTradeRiskUSD=125, DailyLossUSD=250, WeeklyLossUSD=500, EquityFloorUSD=22500, EntryMode={CloseConfirm,StopOrder}, ExitMode={FixedTarget,VwapTrail}, NewsBlockWindows="09:58-10:05", NewsBlockSource={DayConfig,Manual}`.

- `ORwMaxAtr`: 0,30 es provisional, el más restrictivo de los tres candidatos. F2 compara **0,30, 0,45 y sin máximo** (`0` = sin máximo), fijados antes de mirar resultados; cada uno suma a N (`docs/05` §5). No pasa a vivo un valor que no haya pasado F2.
- `BreakEvenOn` y `TimeStopOn`: apagarlos es solo para backtest; en cualquier otra cuenta, Playback incluido ⇒ `CONFIG_INVALID`. Usarlos apagados en vivo requiere aprobación de René.
- `CostRtUSD`: costo ida y vuelta por contrato. 4,40 = 1,90 de comisión, compensación, bolsa y NFA + 1 tick de slippage por lado. Es una estimación: confirmar con el plan vigente y con F3. Se usa solo para filtrar; el PnL sigue usando los costos reales.
- `NewsBlockWindows`: string `HH:mm-HH:mm[;HH:mm-HH:mm…]` en ET. Valor usado solo si `NewsBlockSource = Manual` (backtest/Playback). Con `DayConfig`, si el `day_config.json` de hoy no aparece antes de `LastEntryET` el día no se opera (§1). Ventanas semiabiertas `[inicio, fin)` sobre la hora ET de ejecución, sin espacios. Valor inválido ⇒ día sin operar (§1).
- `NewsBlockSource = DayConfig` (vivo/sim): se usan las ventanas de `day_config.news_block_windows`.
- En backtest, las ventanas por día se cargan desde un CSV exportado de `econ_events` para no sesgar el resultado.

## 10. Pseudocódigo
```
OnBarClose(5m):
  if state==IN_POSITION && ExitMode==VwapTrail && (long ? Close<VWAP : Close>VWAP): Exit(VWAP_TRAIL); return
  if state==ARMED && etTime in [LastORbar, LastEntryET]:
    if InNewsBlock(etExecTime): LogSignal(reject=NEWS_BLOCK); return
    if stopPts*PointValue+CostRtUSD > min(MaxTradeRiskUSD, dailyLossEff+realizedToday, weeklyLossEff+realizedWeek, equity-floorEff): state=DONE(FILTER_FAIL); return
    if Close>ORH && Close>VWAP && vwapSlope>=0 && !longDone && roomLong>=R:
       EnterLong(1); SetStop(entry-stopPts); if ExitMode==FixedTarget: SetTarget(entry+TargetR*stopPts)
    elif Close<ORL && Close<VWAP && vwapSlope<=0 && !shortDone && roomShort>=R:
       EnterShort(1); ...
OnEachTick (en posición):
  if BreakEvenOn && pnlPts >= BEatR*stopPts → mover stop a BE+1tick
  if TimeStopOn && minutesInTrade>=TimeStopMin && pnlPts<0.5*stopPts → Exit
  if dailyPnL <= -dailyLossEff → Flatten; state=LOCKED
```
