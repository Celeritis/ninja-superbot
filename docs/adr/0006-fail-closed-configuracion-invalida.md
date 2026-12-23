# 0006 · Fail-closed ante configuración inválida y motivo de estado en el bus

**Estado:** Aceptado · **Fecha:** 2026-12-21

## Contexto
`docs/02` v0.2 define el valor por defecto de `NewsBlockWindows` cuando `day_config.json` **no existe**, pero no dice qué hacer si el archivo existe y está roto, ni si `news_block_windows` o el parámetro traen ventanas inválidas. `bus_schema/day_config.schema.json` delega en el consumidor la validación de inicio < fin y del solapamiento. El módulo `NewsBlock` (PR 10) ya detecta esos errores y los informa; faltaba la política.

## Decisión
René aprobó (21/12/2026): ante cualquiera de estos casos, la estrategia pasa a `DONE` desde `PRE_MARKET` y no abre entradas en todo el día.
- `day_config.json` presente pero ilegible, JSON inválido, fuera del schema, con major de `version` distinto o con `date_et` distinto del día de sesión ET actual (archivo viejo; agregado por René 21/12/2026; el ADR 0011 cambia el caso de un día anterior: se espera el de hoy hasta `LastEntryET`).
- Ventana de noticias con formato inválido, inicio ≥ fin o solapada, venga de `day_config` o del parámetro `NewsBlockWindows`.

El motivo se publica en el bus (ver abajo) y en el log de NT8. No hay reintento ni se usa el valor por defecto como reemplazo. El caso "archivo inexistente" sigue como en `docs/02` §9.

### Contrato del bus v1.1.0 (aprobado por René 21/12/2026)
`heartbeat.json` suma dos campos obligatorios:
- `state_reason`: null salvo `state ∈ {DONE, LOCKED}` (validado con `if/then`).
  - `DONE`: `CONFIG_INVALID`, `MODE_NO_TRADE`, `FILTER_FAIL`, `WINNER`, `MAX_TRADES`, `WINDOW_CLOSED`.
  - `LOCKED`: `DAILY_LOSS`, `WEEKLY_LOSS`, `EQUITY_FLOOR`, `ORDER_REJECTED`, `DISCONNECTED`, `MANUAL_LOCK`.
- `state_detail`: texto de 1 a 200 caracteres o null; null si `state_reason` es null.

Todos los esquemas pasan a `version` 1.1.0. Con `additionalProperties: false` el cambio es incompatible en sentido estricto, pero no hay productores ni consumidores implementados: no hay migración. Go registra cada cambio de `state_reason` en `system_events` con `ts = heartbeat.ts` y sin duplicar tras reinicios (`docs/04` §2); no hace falta tabla nueva.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Fail-open: ignorar ventanas inválidas | El día sigue operable | Puede entrar en pleno dato macro; viola la intención de D9 |
| Usar el default `09:58-10:05` | Algo de protección | Oculta el error; el default no cubre datos fuera de 10:00 |
| Bloquear solo la ventana rota | Pierde menos días | Una ventana mal escrita no tiene rango confiable que bloquear |
| `LOCKED` en vez de `DONE` | Más visible | `LOCKED` es para riesgo/conexión (docs/02 §7) y mezcla causas en el watchdog |
| Motivo solo en el log de NT8 | Sin cambio de contrato | El RPA y el dashboard no ven por qué el día no opera |
| Archivo nuevo `events.jsonl` NT → core | Más general | Productor, esquema e ingesta nuevos para un solo dato |

## Consecuencias
- (+) Una configuración rota nunca habilita operar; el error se ve como un día sin trades.
- (−) Un error de formato del core o del RPA cuesta el día completo.
- (+) El watchdog, `/api/live` y `system_events` ven el motivo de cualquier `DONE`/`LOCKED`, no solo de la configuración inválida.
- Riesgo: `state_detail` es texto libre; el productor no debe incluir rutas de usuario ni datos de cuenta.

## Referencias
- `docs/02` v0.3 §1 y §9; `docs/03` v0.5 §3; `docs/04` v0.6 §2; `bus_schema/heartbeat.schema.json` 1.1.0; `bus_schema/day_config.schema.json`; `nt8/Strategies/Modules/NewsBlock.cs`.
