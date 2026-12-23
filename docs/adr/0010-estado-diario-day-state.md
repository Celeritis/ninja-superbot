# 0010 · Estado del día y PnL semanal: `day_state.json`

**Estado:** Aceptado; el ADR 0011 cambia la decisión 4 (la espera llega hasta `LastEntryET`, no 120 s) y la consecuencia sobre desconexiones fuera de horario · **Fecha:** 2026-12-22

## Contexto
`OrbEngine` guarda en memoria el cupo, las direcciones usadas, el PnL y los `LOCKED` (ADR 0009, abiertos). Un reinicio de NT8 a media sesión devuelve el cupo completo y borra los bloqueos, y el PnL semanal en vivo solo cuenta lo que procesó ese proceso.

Además, la estrategia usa `StartBehavior.WaitUntilFlat`. Según la [documentación de NT8](https://static.ninjatrader.com/support/helpGuides/nt8/syncing_account_positions.htm), al arrancar cancela las órdenes activas que generó antes y no toca la posición de la cuenta: una caída con un trade abierto dejaría una posición real sin stop. Está deducido de la documentación; falta reproducirlo en NT8.

## Decisión
René aprobó el diseño y las decisiones 1–7 (22/12/2026). La 1 reemplaza la decisión 5 del ADR 0009 (campo en `day_config`).

| # | Tema | Decisión |
|---|---|---|
| 1 | PnL semanal | Viaja en `day_state.json` (core → NT), junto con el estado del día. `day_config` no cambia |
| 2 | Posición abierta al arrancar | `WaitUntilFlatSynchronizeAccount`: NT8 la cierra a mercado; el día queda `LOCKED` (`ORDER_REJECTED`) |
| 3 | Trade sin cierre registrado, para la semana | −1R (`stop_pts` × 5 USD) |
| 4 | Core o PostgreSQL caídos al leer el estado | Espera de 120 s y `DONE` + `CONFIG_INVALID` |
| 5 | `EQUITY_FLOOR` | Sobrevive reinicios y días; se levanta con `superbot-core risk ack` |
| 6 | Playback | `BusDirectory` propio y sin leer `day_state.json` |
| 7 | Señal tomada que no se pudo escribir | No se envía la entrada |

El orden de lectura evita aplicar un estado anterior al último trade: NT8 vacía sus lotes, espera a que el core los archive (lo hace tras el commit) y solo acepta un `ts` posterior. Contrato v1.3.0, aditivo; sin migración SQL. El heartbeat se escribe también en cada cambio de estado, para que el core registre un `LOCKED` antes de una caída.

**Precisiones tras `risk-reviewer` y `contract-guardian`** (mismo PR; no cambian las decisiones 1–7):
- El día de sesión cambia por reloj ET antes del heartbeat. Hoy cambia con la primera vela, así que el heartbeat de las 00:00 llevaría el motivo de ayer y el core lo registraría como bloqueo del día nuevo, sin fin.
- `EQUITY_FLOOR` se registra una vez por `RISK_ACK`, y el ack se hace con la estrategia deshabilitada: no llega a un `LOCKED` en memoria.
- Equity no finito o ≤ 0 es desconocido, no `EQUITY_FLOOR`: ahora que ese bloqueo persiste, una lectura en 0 al conectar pediría un ack.
- El estado leído solo endurece el de memoria, y la lectura depende del tipo de cuenta, no de `NewsBlockSource`.
- `ts` es anterior a la lectura del bus y de la base. Antes de las 09:30 ET no vence el plazo de 120 s.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Campo semanal en `day_config` | Ya aprobado; sin archivo nuevo | Un campo obligatorio nuevo rompe los archivos 1.2.0; suma un endpoint y un paso del RPA; no cubre el estado del día |
| Archivo de estado escrito por NT8 | Sin depender del core | Segunda fuente de verdad; ausente es ambiguo (¿primer arranque o archivo perdido?) |
| NT8 consulta la API por HTTP | Sin archivo | Rompe D4 y suma red y token a la estrategia |
| Bloquear la semana ante un trade sin cierre | No estima | Una caída cuesta la semana hasta una corrección manual en la base |

## Consecuencias
- (+) Un reinicio conserva cupo, direcciones, PnL y bloqueos, y no deja una posición sin stop.
- (−) Core y PostgreSQL pasan a ser necesarios para operar: caídos a las 09:30 ET, no hay trades ese día. Si caen después, NT8 sigue con su estado en memoria.
- (−) Una entrada cancelada sin fill cuenta como trade sin cierre si NT8 reinicia ese día, y como −1R en la semana.
- (−) `lock_reason` no distingue `run_mode`, porque el heartbeat no lo lleva: un bloqueo en sim también bloquea vivo.
- Riesgo: si el core o PostgreSQL están caídos cuando ocurre `ORDER_REJECTED` o `DISCONNECTED` y NT8 reinicia antes de que vuelvan, ese bloqueo se pierde. Pérdidas y cupo se recuperan, porque salen de los CSV.
- Una desconexión fuera de horario bloquea el día ET completo, como ya pedía docs/02 §7; antes un reinicio la borraba.
- Riesgo: −1R no incluye comisiones ni slippage; la pérdida real puede ser mayor. El piso de equity mira la cuenta real.

## Referencias
`bus_schema/day_state.schema.json` · `docs/02` §1, §5, §7 · `docs/03` §3 · `docs/04` §2 · ADR 0005, 0006, 0008, 0009.
