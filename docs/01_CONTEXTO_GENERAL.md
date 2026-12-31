# 01 · Contexto general

## Objetivo
| Ítem | Valor |
|---|---|
| Capital de diseño | USD 25.000 (cuenta propia, NinjaTrader Clearing). No se deposita hasta aprobar F3 |
| Meta fase 1 | **Demostrar expectativa neta positiva** en MES con costos reales (backtest → sim → vivo) |
| Meta económica | Escalar por **capital**, no por riesgo. Referencia: USD 200/mes ≈ USD 8.000 de capital a ~30% anual |
| Presupuesto de validación en vivo | USD 2.500 (equity floor USD 22.500) |
| Riesgo | 0,5% por operación (USD 125), 1% diario y simultáneo (USD 250), 2% semanal (USD 500) |
| Estilo | `OrbVwapMes`: intradía, flat al cierre. Otras líneas pueden mantener posición de un día para otro solo con ADR propio |
| Líneas | Una estrategia por instrumento: dos estrategias nunca comparten instrumento en la misma cuenta (`docs/02` §7.1 bloquea ante una posición ajena) |
| Instrumento | **MES** (Micro E-mini S&P 500). Secundario futuro: MNQ |
| Contratos | 1 fijo |

**No hay cuota diaria ni mensual en dólares.** La métrica es la expectativa neta por trade y su significancia estadística.

## Evidencia de base (investigada 11/12/2026)
- Brasil, futuros (Chague, De-Losso, Giovannetti, FGV): de quienes persistieron ≥300 días, 97% perdió; 0,4% superó USD 54/día; sin evidencia de aprendizaje.
- Taiwán (Barber, Lee, Liu, Odean): <1% de day traders con rentabilidad neta persistente.
- ORB (Zarattini & Aziz): edge bruto replicable; una replicación independiente 2015–2026 en CFDs de índices quedó ≈0R neto (NQ +0,002R, SPX −0,081R). Futuros con solo comisión no testeados ⇒ pregunta abierta: es lo que validamos.
- World Cup Championship of Futures Trading: campeón mediano ≈252% anual (el mejor de miles, un año).
- Prop firms: ~8–17 de cada 100 que empiezan cobran algún payout.

Conclusión operativa: 40%/mes sostenido no tiene antecedentes. El valor del proyecto es la infraestructura y un protocolo que descarta estrategias sin edge **antes** de arriesgar capital.

## Realidad matemática
- MES: 1 pt = $5 · 1 tick (0,25) = $1,25 · margen intradía NT: $50.
- Costo ida y vuelta estimado: $1,5–2 (verificar plan de comisiones vigente).
- Referencia: USD 7–10/día con ~1,2 trades/día requeriría ≈ USD 5–8 netos por trade (0,3–0,4R con R = USD 25). La evidencia no lo respalda; queda como techo teórico, no como gate.

## Instrumentos descartados en fase 1
MCL (gaps por inventarios EIA), M2K (ruido), MYM (menor liquidez), MGC (reservado para más adelante).

## Contrato vigente
Roll trimestral (H, M, U, Z), ~8 días antes del vencimiento (3.er viernes). Desde el 10/12/2026: **MES 03-27**.

## Decisiones tomadas
| # | Decisión | Motivo |
|---|---|---|
| D1 | Cuenta propia, no prop firm (por ahora). Capital: USD 500, reemplazado por D27 | Elección del usuario; prop firms suelen restringir bots automatizados |
| D2 | Estrategia única: ORB 15 min + filtro VWAP en 5 min. Ampliada por D27: sigue siendo la única con código, pero no la única línea | Simple, testeable, robusta |
| D3 | Doble bot: trading (C#) + RPA (Python) | Separación de responsabilidades |
| D4 | Comunicación por archivos JSON atómicos en `bus/` | Auditable, sobrevive reinicios |
| D5 | Go único escritor de PostgreSQL | Integridad e idempotencia |
| D6 | SvelteKit embebido en binario Go | Un solo .exe / servicio |
| D7 | Horario en ET, almacenamiento en UTC | Independencia de la máquina/zona |
| D8 | (14/12/2026) ORB en futuros (MES) es el proyecto principal; ORB sobre Stocks in Play descartado | Decisión del usuario: capital de $500 y costo fijo de datos de acciones (~$99/mes) no viables hoy |
| D9 | Bloqueo de entradas por datos macro de 10:00 ET (`NewsBlockWindows`) | Ver `02_ESTRATEGIA_ORB_VWAP.md` v0.2 |
| D10 | (20/12/2026) Módulos NinjaScript puros (sin dependencias de NT8) testeados con xUnit vinculando las fuentes (`net48`, C# 7.3) | Testear la lógica en CI sin NinjaTrader; ver `docs/adr/0001` |
| D11 | (20/12/2026) Monorepo público `Celeritis/ninja-superbot`; desarrollo por hilos de Claude Code (1 tarea = 1 hilo = 1 rama = 1 PR) | Paralelismo controlado y trazabilidad; ver `docs/adr/0002` |
| D12 | (20/12/2026) `main` solo por PR con CI `ci-ok` obligatorio y `enforce_admins` activo; sin review obligatoria (único dueño) | La protección real es CI + merge manual de René; ver `docs/adr/0002` |
| D13 | (14/12/2026) Gates v0.2: `docs/05` fuente única; edge E1–E8 en R, capital K1–K2 en USD, operativos O1–O4, t\_min(N) Bonferroni, Tick Replay obligatorio | Separar falta de edge de falta de capital y controlar multiple testing; ver `docs/05` v0.2 |
| D14 | (21/12/2026) Contrato del bus v1.0.0: tipos y formatos en `bus_schema/`; `signals.csv` suma `run_mode` y `strategy_version`; `bars_1m.ts` = inicio de vela; IDs UUID v4 | Contrato verificable en CI y alineado con `04`; ver `docs/adr/0003` |
| D15 | (21/12/2026) Esquema SQL inicial: enums `text`+`CHECK`, `instrument` y PnL completados por Go, alta automática de `strategy_versions`, tabla `backtest_runs` para el registro de intentos, roles sin contraseña | Integridad en la base y N contable para t\_min(N); ver `docs/adr/0004` |
| D16 | (21/12/2026) Ingesta del core: CSV NT → core en lotes con timestamp (tmp → rename, sin append); `day_config` → `sessions` y de ahí el instrumento de señales y trades; dependencias faltantes quedan pendientes en `bus/`; alta automática de instrumentos solo MES | Archivar sin carreras con el productor e idempotencia ante reinicios; ver `docs/adr/0005` |
| D17 | (21/12/2026) Fail-closed: `day_config` o ventanas de noticias inválidas ⇒ estrategia en `DONE` todo el día, sin valor de reemplazo; contrato v1.1.0: `heartbeat` suma `state_reason`/`state_detail` para el motivo de `DONE`/`LOCKED` | Una configuración rota nunca habilita operar y el motivo queda visible y persistido; ver `docs/adr/0006` |
| D18 | (21/12/2026) API local del core: `POST /api/events` con token en Credential Manager (`superbot/core-api`) y sobre en `bus_schema/api_event.schema.json` (contrato v1.2.0); `DAY_CONFIG` por API ⇒ upsert de `sessions` (el RPA guarda su historial en una instancia PG propia); `GET /api/live` SSE sin token; la vuelta a `state_reason = null` reinicia la deduplicación | Go sigue siendo el único escritor (D5) y el RPA puede reconstruir `sessions` sin escribir en la base del core; ver `docs/adr/0007` |
| D19 | (21/12/2026) BusIO en nt8: filas validadas con `TryCreate` (una fila inválida no entra al lote), `IBusWriter` sin excepciones con lotes I1 y heartbeat atómico, parser JSON propio, reintento solo de I/O (3 × 50 ms) al leer `day_config`, `control.json` con anti-replay en memoria (inválido ⇒ `LOCK`), tope de 50 000 filas pendientes; `day_config` solo endurece RiskGuard y, en sim/vivo, su ausencia deja el día sin operar | La estrategia no puede romper un lote ni caerse por I/O, y NT8 compila sin DLL externas; ver `docs/adr/0008` (espera modificada por D22) |
| D20 | (21/12/2026) Estrategia `OrbVwapMes`: motor puro `OrbEngine` + Strategy delgada; gestión intra-trade y órdenes sobre serie de 1 tick; time stop por PnL actual < 0,5R; ganador = PnL neto > 0; stop ↑ / target ↓ al tick; espacio ≥ 1R por señal | Lógica testeable sin NT8 y backtest que cumple docs/05 §2; ver `docs/adr/0009` |
| D21 | (22/12/2026) Estado del día y PnL semanal: el core publica `bus/day_state.json` (contrato v1.3.0) y NT8 lo aplica antes de permitir entradas; sin estado completo en 120 s ⇒ `CONFIG_INVALID`; posición abierta al arrancar ⇒ cierre y `LOCKED`; `EQUITY_FLOOR` solo se levanta con `superbot-core risk ack`; Playback con bus propio | Un reinicio de NT8 no devuelve el cupo, no borra bloqueos ni deja una posición sin stop; ver `docs/adr/0010` (espera modificada por D22) |
| D22 | (22/12/2026) Recuperación ante cortes: un corte pausa y se verifica cuenta, órdenes y velas antes de volver a operar, sin límite de duración; un trade se retoma solo con stop y target activos (en vivo, tras probarlo con el bróker); `day_state` y `day_config` ausente se esperan hasta `LastEntryET`; el watchdog avisa y no compite | Un microcorte no cuesta el día y una posición dudosa se cierra; ver `docs/adr/0011` |
| D23 | (22/12/2026) Medidas relativas y presupuesto previo: ancho del OR contra ATR(14), stop de medio rango sin tope, entrada solo si la pérdida posible cabe en el límite diario, el semanal y el piso, y costo ≤ 0,15R | Los puntos fijos quedaron chicos para el mercado de 2026 y el stop se recortaba por capital; ver `docs/adr/0012` |
| D24 | (22/12/2026) Plan de pruebas de F2 cerrado: 3 anchos × 2 salidas, más sin break-even y sin time stop (N = 8; acumulado desde D27), con MES desde 2019; los 12 meses reservados no pueden dar pérdida (E9) | Fijar N antes de mirar resultados y ganar potencia estadística; ver `docs/adr/0013` |
| D25 | (23/12/2026) Corte largo: un complemento de NT8 reconecta y el RPA reactiva la estrategia y lo comprueba; precios y órdenes del mismo incidente cuentan como un solo corte | NT8 se rinde a los ~105 s y deshabilita la estrategia; ver `docs/adr/0014` |
| D27 | (31/12/2026) Plan troncal v1: capital de diseño USD 25.000; riesgo 0,5% por operación, 1% diario y simultáneo, 2% semanal, piso 90%; una estrategia por instrumento; gate E0 de probabilidad y asimetría; N acumulado en todo el proyecto | Con USD 500 el capital descartaba días que la estrategia sí podía operar; ver `docs/adr/0016` |

## Glosario
OR/ORH/ORL/ORw: opening range y su máximo/mínimo/ancho · PDH/PDL/PDC: máximo/mínimo/cierre del día previo (RTH) · ONH/ONL: máximo/mínimo overnight · R: riesgo inicial del trade · MAE/MFE: excursión adversa/favorable máxima · ATI: Automated Trading Interface de NT8 · OIF: Order Instruction File.

## Horarios de referencia
| Evento ET | ART (invierno EE. UU.) | ART (verano EE. UU.) |
|---|---|---|
| Pre-market 08:00 | 10:00 | 09:00 |
| OR 9:30–9:45 | 11:30–11:45 | 10:30–10:45 |
| Última entrada 11:00 | 13:00 | 12:00 |
| Flat 15:50 | 17:50 | 16:50 |
| Pausa CME 17:00–18:00 | 19:00–20:00 | 18:00–19:00 |
