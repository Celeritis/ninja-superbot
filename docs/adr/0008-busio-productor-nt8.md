# 0008 · BusIO: productor y lectores del bus en nt8

**Estado:** Aceptado; el ADR 0011 cambia la decisión 6 (un `day_config` ausente se espera hasta `LastEntryET`) · **Fecha:** 2026-12-21

## Contexto
F1a necesita el lado NT8 del bus (`docs/03` §3, contrato 1.2.0): escribir `bars_1m`, `signals` y `trades` como lotes I1 (ADR 0005), escribir `heartbeat.json` y leer `day_config.json` con la política fail-closed de ADR 0006. La estrategia `OrbVwapMes` se desarrolla en paralelo contra esta interfaz, así que tiene que ser estable. Quedaban sin definir: con qué se parsea JSON dentro de NT8, qué pasa si el disco falla, qué hace la estrategia con una fila inválida, y quién lee `control.json`.

## Decisión
René aprobó la interfaz y las decisiones 1–4 (21/12/2026). Hay cinco módulos puros en `nt8/Strategies/Modules/`:

| Módulo | Contenido |
|---|---|
| `BusRows.cs` | Enums del contrato y filas `BarRow`, `SignalRow` (+ `SignalFilters`), `TradeRow` y `Heartbeat`. Se crean solo con `TryCreate`, que aplica las reglas del schema y las que el core valida como consumidor (docs/04 §2) |
| `BusIO.cs` | `IBusWriter`/`BusWriter`: `Enqueue` en memoria, `Flush` (un lote I1 por mensaje, tmp → `File.Move`) y `WriteHeartbeat` (tmp → `File.Replace`). Devuelven `BusResult` y nunca lanzan excepciones |
| `BusJson.cs` | Parser JSON estricto propio (RFC 8259, sin BOM, sin claves duplicadas, profundidad ≤ 32) |
| `DayConfigReader.cs` | `Load(path, sessionDateEt)` ⇒ `Missing` / `Valid` / `Invalid`. El texto de `Invalid` (≤ 200 caracteres, sin rutas) va a `state_detail` con `DONE` + `CONFIG_INVALID` |
| `ControlReader.cs` | `Poll(path)` ⇒ `NoFile` / `New` / `AlreadySeen` / `Invalid`, con anti-replay de `nonce` en memoria |

| # | Tema | Decisión |
|---|---|---|
| 1 | JSON en NT8 | Parser propio, sin DLL: NT8 compila el `.cs` suelto y no se puede garantizar la misma DLL en NT8 y en los tests |
| 2 | Reintento al leer `day_config` | Ante `IOException` de archivo en uso: hasta 3 reintentos cada 50 ms (colisión con el rename del RPA). Un contenido inválido sigue siendo fail-closed inmediato; esto precisa el "sin reintento" de ADR 0006, que se refiere a la configuración |
| 3 | `control.json` | Lo lee BusIO (`ControlReader`). Tras reiniciar la estrategia, el último comando vuelve a entregarse como `New`: `LOCK` se reaplica (fail-safe). `RESUME` solo levanta `MANUAL_LOCK`, nunca un `LOCKED` de RiskGuard (lo implementa la estrategia) |
| 4 | Disco caído | Las filas de un lote fallido quedan en memoria y entran en el próximo `Flush`. Tope de 50 000 filas pendientes; pasado el tope, `Enqueue` devuelve error y la estrategia decide |

Ajustes tras `risk-reviewer` (mismo PR):
- Las regex usan `[0-9]` y `\z`, no `\d` y `$`. En .NET, `\d` acepta dígitos Unicode y `$` acepta un `\n` final; el schema (ECMA-262) no. Esto también aplica a `NewsBlock`, porque un dígito árabe-índico hacía lanzar a `int.Parse` hacia la estrategia. `DayConfigReader.Parse` además captura cualquier excepción y la convierte en `Invalid`.
- Directorio del bus inexistente ⇒ `Invalid`, no `Missing`. Lo crea el RPA, así que si falta es un error de configuración y no puede habilitar operar con el parámetro.
- El parser rechaza surrogates UTF-16 sueltos. `Heartbeat` reemplaza los que haya en `state_detail` por `?` para no dejar el heartbeat sin escribir.
- `control.json`: si llega el mismo nonce con otro `cmd` ⇒ `Invalid`. `ControlReader.CanResume(StateReason)` es true solo para `MANUAL_LOCK`.
- Reserva de 10 000 filas para signals/trades: `bars_1m` se rechaza al llegar a 40 000 pendientes, así que las barras no desplazan a los trades.

Cambios de spec aprobados por René (21/12/2026) a partir de la misma revisión:
| # | Tema | Decisión |
|---|---|---|
| 5 | Montos de `day_config` | Solo endurecen: `min(param, cfg)` para las pérdidas y `max(param, cfg)` para el piso (`DayConfig.Effective*`). Un typo laxo no afloja RiskGuard (docs/02 §7) |
| 6 | `day_config` ausente | Con `NewsBlockSource = DayConfig` (sim/vivo) ⇒ `DONE` + `CONFIG_INVALID`; con `Manual` (backtest/Playback) se usa el parámetro (docs/02 §1, §9) |
| 7 | `control.json` inválido | ⇒ `LOCK` fail-safe con motivo `MANUAL_LOCK` (`ControlResult.ToApply`); un `RESUME` válido posterior lo levanta (docs/03 §4) |

Otras reglas: una fila inválida no entra al lote, porque el core rechaza el lote entero por una sola fila mala. BusIO no crea el directorio del bus (lo crea el RPA con su ACL, `docs/03` §5). El nombre de lote es estrictamente creciente dentro del proceso y nunca pisa un archivo existente (si hay choque, suma 1 ms). Los temporales son `<nombre>.tmp` (`heartbeat.json.tmp`), que el core ignora.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Newtonsoft.Json o `System.Web.Extensions` | Menos código | Referencias distintas entre NT8 y tests; una actualización de NT8 puede romper la compilación |
| Excepciones hacia la estrategia | Idiomático en .NET | Una excepción no capturada en `OnBarUpdate` deshabilita la estrategia con posición abierta |
| Descartar filas si el disco falla | Memoria acotada sin tope | Pérdida silenciosa de trades |
| Sin reintento de I/O | Literal de ADR 0006 | Un choque de milisegundos con el rename del RPA costaría el día entero |
| `control.json` en el hilo de la estrategia | PR más chico | Duplica la lectura de archivos y el parser |

## Consecuencias
- (+) La estrategia no puede romper un lote ni recibir una excepción de I/O. El core acepta los lotes tal cual: se verificó con `core/internal/ingest` y con `bus_schema/`.
- (−) Hay ~250 líneas de parser propio que mantener, cubiertas por tests.
- (−) El anti-replay de `control.json` no sobrevive a un reinicio. Es aceptable porque reaplicar `LOCK` es seguro y `RESUME` no levanta bloqueos de riesgo.
- Riesgo: `File.Replace` puede fallar si otro proceso tiene `heartbeat.json` abierto sin `FILE_SHARE_DELETE`. La estrategia reintenta en el próximo tick de 10 s, y el watchdog tolera 60 s.

## Referencias
`docs/03` §3 · `docs/02` §1 v0.4 · `docs/adr/0005` · `docs/adr/0006` · `bus_schema/` 1.2.0 · `nt8/Strategies/Modules/Bus*.cs`, `DayConfigReader.cs`, `ControlReader.cs`.
