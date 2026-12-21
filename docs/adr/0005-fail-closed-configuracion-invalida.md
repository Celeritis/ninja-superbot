# 0005 · Fail-closed ante configuración inválida

**Estado:** Aceptado · **Fecha:** 2026-12-21

## Contexto
`docs/02` v0.2 define el valor por defecto de `NewsBlockWindows` cuando `day_config.json` **no existe**, pero no dice qué hacer si el archivo existe y está roto, ni si `news_block_windows` o el parámetro traen ventanas inválidas. `bus_schema/day_config.schema.json` delega en el consumidor la validación de inicio < fin y del solapamiento. El módulo `NewsBlock` (PR 10) ya detecta esos errores y los informa; faltaba la política.

## Decisión
René aprobó (21/12/2026): ante cualquiera de estos casos, la estrategia pasa a `DONE` desde `PRE_MARKET` y no abre entradas en todo el día.
- `day_config.json` presente pero ilegible, JSON inválido, fuera del schema o con major de `version` distinto.
- Ventana de noticias con formato inválido, inicio ≥ fin o solapada, venga de `day_config` o del parámetro `NewsBlockWindows`.

El motivo queda en el log de NT8. No hay reintento ni se usa el valor por defecto como reemplazo. El caso "archivo inexistente" sigue como en `docs/02` §9.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Fail-open: ignorar ventanas inválidas | El día sigue operable | Puede entrar en pleno dato macro; viola la intención de D9 |
| Usar el default `09:58-10:05` | Algo de protección | Oculta el error; el default no cubre datos fuera de 10:00 |
| Bloquear solo la ventana rota | Pierde menos días | Una ventana mal escrita no tiene rango confiable que bloquear |
| `LOCKED` en vez de `DONE` | Más visible | `LOCKED` es para riesgo/conexión (docs/02 §7) y mezcla causas en el watchdog |

## Consecuencias
- (+) Una configuración rota nunca habilita operar; el error se ve como un día sin trades.
- (−) Un error de formato del core o del RPA cuesta el día completo.
- Riesgo: el contrato v1.0.0 no tiene un mensaje NT → bus para errores, así que el RPA y el dashboard solo ven `heartbeat.state = DONE` desde temprano, sin el motivo. Exponer el motivo requiere un cambio de `bus_schema/` (propuesta aparte, con aprobación).

## Referencias
- `docs/02` v0.3 §1 y §9; `bus_schema/day_config.schema.json`; `nt8/Strategies/Modules/NewsBlock.cs`.
