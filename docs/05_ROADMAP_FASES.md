# 05 · Roadmap y gates — v0.3

> **Cambios v0.3 (31/12/2026):** N pasa a ser acumulado en todo el proyecto (17 al 31/12/2026), así que F2 exige t ≥ 3,16 en lugar de 2,73; gate nuevo E0 de probabilidad y asimetría, previo a los demás; K1–K2 y F4 para USD 25.000. Ningún umbral se afloja en F2. **K1–K2 sí se aflojan medidos en pérdidas:** el presupuesto pasa de USD 150 (unas 3 pérdidas máximas) a USD 2.500 (unas 20); medido en % de la cuenta, baja de 30% a 10%. Ver `docs/adr/0016`.

> **Cambios v0.2.5 (23/12/2026):** F1b exige recuperar un corte de 180 s, y F4, comprobar en el bróker el stop y el target tras un corte largo. Los umbrales no cambian. Ver `docs/adr/0014`.

> **Cambios v0.2.4 (22/12/2026):** gate nuevo E9: los 12 meses reservados no pueden dar pérdida. Los demás umbrales no cambian. Ver `docs/adr/0013`.

> **Cambios v0.2.3 (22/12/2026):** plan de pruebas de F2 cerrado de antemano, con 8 configuraciones (§2.1), e histórico desde 2019; sin cambios en umbrales. Precisa cómo se elige la configuración y cómo se evalúan E4 y E8. Ver `docs/adr/0013`.

> **Cambios v0.2.2 (22/12/2026):** E1–E8 se corren sin límites en USD (`docs/02` §7.2, `docs/adr/0012`); umbrales sin cambios, pero la muestra evaluada incluye trades que la cuenta de USD 500 no operaría.

> **Cambios v0.2.1 (21/12/2026):** el registro de intentos (§5) va a la tabla `backtest_runs` (`docs/adr/0004`); sin cambios en gates ni umbrales.

> **Cambios v0.2 (14/12/2026):** este documento es la **fuente única de los gates**; la skill `backtest-validation` lo referencia y no define umbrales propios. Se separan gates de **edge** (en R, independientes del capital) y gates de **capital** (en USD). Se agrega corrección por multiple testing, registro obligatorio de intentos, requisito de Tick Replay, bootstrap con reposición y paridad replay en F3. Se elimina el gate "neto ≥ $5/trade" (ver `01_CONTEXTO_GENERAL.md`: es techo teórico, no gate) y "PF ≥ 1,3" (queda PF ≥ 1,2).

## 1. Fases

| Fase | Entregable | Gate (pasa si) |
|---|---|---|
| **F1c** | Migraciones SQL + core Go con ingesta | Reprocesar el mismo `bus/` 2 veces ⇒ 0 duplicados |
| F1a | Estrategia + BusIO en Playback | Heartbeat cada 10 s y lectura de `day_config` |
| F1b | RPA básico: scheduler, watchdog, ATI, Telegram | FLATTEN por ATI en sim ante heartbeat caído; corte de 180 s en sim, sin y con posición: reconexión sin intervención, sin posición inversa ni órdenes huérfanas, y reactivación cuando `docs/03` §4.1 la permite |
| F1d | Dashboard vistas 1–3 | Playback visible de punta a punta |
| F2 | Backtest (MES desde 2019 si hay ticks) + validación | **Todos** los gates E0–E9 de §2 |
| F2-K | Viabilidad de capital | Gates K1–K2 de §3 con el capital disponible |
| F3 | Stack completo 24/7 en sim, 4 semanas. Antes de empezar: saldo de sim en USD 25.000 y `day_config` publicando 250, 500 y 22.500 | Gates O1–O4 de §4 |
| F4 | Vivo, 1 MES, USD 25.000 | Antes de operar, comprobado en la cuenta real: el stop y el target siguen activos en el bróker tras el `Panic` y tras reconectar (`docs/adr/0014`). Luego, 20 días respetando RiskGuard |

Orden de arranque recomendado: **F1c → F1a → F1b → F1d → F2 → F3 → F4**.

## 2. Gates de edge (F2) — en R, sin depender del capital

Precondiciones del backtest (si no se cumplen, el resultado no es evaluable):
- MES desde su lanzamiento (mayo de 2019) si hay datos de ticks; si no, el tramo más largo disponible, de 2 años como mínimo, fijado y registrado antes de la primera corrida. Roll por fecha, costos reales (comisión + fees del plan vigente) y slippage 1 tick en toda orden a mercado (entradas y salidas) y en stops.
- **Tick Replay o serie de 1 tick** para resolver stop/target/BE/time stop. Prohibido resolver salidas sobre velas de 1 min cuando stop y target caen en la misma vela.
- Ventanas de noticias por día desde el CSV histórico de `econ_events` (no la lista de hoy). Días `NO_TRADE` excluidos igual que en vivo.
- Límites de RiskGuard en USD sin efecto (`docs/02` §7.2): el edge se mide en R. El informe suma, sin ser gate, los resultados con los límites de vivo.
- Variante y parámetros **congelados antes** de mirar el OOS; cada corrida registrada (ver §5).

| # | Métrica | Umbral |
|---|---|---|
| E0 | Probabilidad y asimetría, netas de costos. p = acierto; A = ganancia media / pérdida media | p > 1 / (1 + A); expectativa ≥ 0,15R en los tramos IS de E5 y ≥ 0,10R en el OOS concatenado. La parte IS es el promedio simple de las expectativas de los tramos IS. La primera condición equivale a expectativa > 0 y se informa; filtran los mínimos en R. Se evalúa primero, sobre la configuración elegida: si falla, no hay suplente (§2.1) |
| E1 | Trades | ≥ 200 |
| E2 | Expectativa neta por trade (R) | > 0 con **t ≥ t\_min(N)** de la tabla §5 |
| E3 | Profit factor neto | ≥ 1,2 |
| E4 | Baseline de dirección aleatoria (mismo bracket, misma hora de entrada, ≥ 1000 simulaciones) | Estrategia − media del azar ≥ 0,1R neto |
| E5 | Walk-forward 12m IS / 3m OOS rodando | OOS concatenado con expectativa neta > 0 **y** OOS ≥ 60% del IS |
| E6 | Concentración | Top 5 trades ≤ 50% del neto |
| E7 | Consistencia temporal | Ningún año calendario con expectativa neta < −0,05R; el resultado no depende de un solo año |
| E8 | Estabilidad de parámetros | El elegido está en una meseta: vecinos inmediatos con expectativa ≥ 50% de la del elegido |
| E9 | Reserva: últimos 12 meses, no vistos al elegir (§2.1) | Expectativa neta por trade (R) ≥ 0; con menos de 20 trades, no concluyente |

Referencia de potencia (σ ≈ 1,2R por trade): para detectar 0,10R con t ≥ 2 hacen falta ~575 trades; con t ≥ 2,73, ~1075; con t ≥ 3,16, ~1440. Con 200 trades y t ≥ 2, la expectativa observada tiene que ser ≥ ~0,17R. Si la muestra no alcanza, el resultado es **no concluyente**, no "pasa".

### 2.1 Plan de pruebas de F2

Son 8 configuraciones, cerradas antes de ver resultados. Con las 17 pruebas previas del proyecto, **N = 25, t\_min = 3,16** (§5).

| # | `ORwMaxAtr` | Salida | Break-even | Time stop |
|---|---|---|---|---|
| 1 (base) | 0,30 | `FixedTarget` | sí | sí |
| 2 | 0,45 | `FixedTarget` | sí | sí |
| 3 | sin máximo | `FixedTarget` | sí | sí |
| 4 | 0,30 | `VwapTrail` | sí | sí |
| 5 | 0,45 | `VwapTrail` | sí | sí |
| 6 | sin máximo | `VwapTrail` | sí | sí |
| 7 | 0,30 | `FixedTarget` | **no** | sí |
| 8 | 0,30 | `FixedTarget` | sí | **no** |

- Las pruebas 7 y 8 parten de la base y no de la mejor de las otras: elegir después de mirar sumaría configuraciones ocultas a N.
- **Elección:** se elige una sola configuración, la de mayor t de la expectativa neta en R sobre toda la muestra salvo los últimos 12 meses. Con diferencias menores a 0,1, la de número más bajo. Esa configuración fija pasa por E0–E8 sobre toda la muestra y por E9 sobre la reserva; si falla, no hay suplente.
- **Reserva:** los últimos 12 meses no se miran antes de elegir y se informan aparte. Son el único tramo que la elección no vio: el OOS de E5 incluye períodos usados para elegir. Por eso llevan un gate propio, E9. Es un mínimo, no una prueba de edge: con tan pocos trades, no perder puede ser azar. Se evalúa una sola vez; si falla, no se elige otra configuración ni se cambia el tramo reservado.
- **E4 con `VwapTrail`:** la dirección al azar usa el mismo stop y las mismas reglas de salida; la salida por VWAP se activa con el primer cierre del lado favorable (`docs/02` §6).
- **E8:** los vecinos se corren después de elegir (`ORwMaxAtr` ± 0,10, y 0,60 como vecino de "sin máximo"; `StopFactor` ± 0,1, `TargetR` ± 0,3, donde apliquen). Solo pueden descartar la elegida, nunca reemplazarla; por eso se registran en `backtest_runs` con `"role": "neighbor"` en `params`, pero no suman a N, como excepción a §5.
- Las pruebas 7 y 8 pueden resultar elegidas, pero llevarlas a sim o vivo requiere aprobación de René.
- Cada configuración, vecinos incluidos, lleva su propia `strategy_version`.
- Antes de correr se cuentan, por año y configuración, los días que pasan los filtros, sin mirar PnL. Con menos de 200 trades posibles en la muestra, o un año con menos de 20, se avisa a René antes de seguir. Para E7, un año con menos de 20 trades se evalúa junto con el siguiente (el último, con el anterior).
- El informe separa los resultados por nivel de volatilidad (terciles del ATR(14) en % del precio). Es descriptivo: convertirlo en filtro sería otra configuración.
- Cualquier configuración extra suma a N y cambia t\_min.

### 2.2 Tramos de datos para estrategias nuevas

| Tramo | Uso |
|---|---|
| 2016–2021 | Diseño: único tramo donde se optimiza o se hace walk-forward |
| 2022–2023 | Validación, con una sola variante por estrategia |
| 2024–11/2025 | Fuera de muestra, una sola vez |
| 12/2025–11/2026 | Reserva: se abre una vez por estrategia, si pasó todo lo anterior |

El ORB conserva el protocolo de §2.1. Los planes de prueba aprobados antes del 31/12/2026 conservan sus propios tramos, reglas y umbrales, salvo el ORB (§2.1), cuya t\_min es la de N acumulado: 3,16.

## 3. Gates de capital (F2-K) — en USD, dependen del capital disponible

Se evalúan **solo si F2 pasa**. Monte Carlo por **bootstrap con reposición** (≥ 5000 series del mismo largo que la muestra), en USD con 1 contrato y costos reales.

| # | Métrica | Umbral con capital de diseño (presupuesto USD 2.500, floor USD 22.500) |
|---|---|---|
| K1 | P(DD máx > presupuesto de validación) | < 10% |
| K2 | Racha perdedora P95 (USD) | ≤ presupuesto de validación |

Lectura:
- F2 pasa y F2-K falla ⇒ **la estrategia tiene edge pero el capital no alcanza**. No se pasa a F4 con ese capital. Opciones: aumentar capital hasta cumplir K1–K2, o seguir en sim. **Nunca** achicar el stop, cambiar parámetros ni subir el riesgo para pasar K1–K2.
- Capital requerido de referencia: `floor + DD_P95(bootstrap)`; documentarlo en el informe de F2.
- Las dos notas siguientes son de la cuenta de USD 500 y quedan como antecedente.
- Nota (22/12/2026): con `docs/02` v0.9 la R operable pasa a USD 30–45, así que la racha de la nota siguiente cuesta entre USD 310 y 445.
- Nota (14/12/2026): con R de $15–30, ~$4 de fricción y winrate ~40%, la racha esperada más larga en ~300 trades es ~9 trades (≈ $230). Es probable que K1–K2 fallen con $500 aunque F2 pase.

## 4. Gates operativos (F3)

| # | Métrica | Umbral |
|---|---|---|
| O1 | Uptime en horario de mercado | ≥ 99% |
| O2 | Intervenciones manuales | 0 |
| O3 | Slippage medio | ≤ 1 tick por lado |
| O4 | Paridad sim vs replay | Correr cada día de sim en Playback con la misma versión: mismas señales tomadas/rechazadas y diferencia de PnL por trade explicada solo por fills (≤ 1 tick por lado) |

El PnL de 4 semanas (~24 trades) **no** es gate: no tiene potencia estadística. Se reporta, no se evalúa.

## 5. Multiple testing y registro de intentos

Cada corrida de backtest (variante, combinación de parámetros, filtro nuevo) cuenta como un intento y se registra en `backtest_runs` (una fila por intento, con `params`, rango de datos y resultado; ver `docs/04` §1), **incluidas las descartadas**. N = cantidad de configuraciones distintas evaluadas (cada celda de una grilla de optimización cuenta como una; los vecinos de E8 no cuentan, §2.1).

**N es acumulado en todo el proyecto** desde el 31/12/2026: suma todas las estrategias medidas, también las descartadas y las corridas fuera de NT8, aunque usen otros datos. Al 31/12/2026, N = 17: ruptura tras caída en Nasdaq (6), noise area (2), compra de caídas (2), cartera de tres estrategias (1), bots Pullback y EMAStack (3), FVG en oro (1, aprobada y sin correr), día 11 del mes (1) y Keltner KN1 (1). Es más estricto que contar por conjunto de datos y evita reiniciar la cuenta al cambiar de estrategia.

t\_min(N) por Bonferroni, unilateral, α = 0,025 (N = 1 se redondea a 2,00):

| N | 1 | 2 | 4 | 8 | 16 | 32 |
|---|---|---|---|---|---|---|
| t\_min | 2,00 | 2,24 | 2,50 | 2,73 | 2,96 | 3,16 |

Para N intermedio usar el valor de la columna siguiente (p. ej. N = 6 ⇒ 2,73). Reportar además el Deflated Sharpe Ratio como control (no reemplaza a E2).

## 6. Si un gate falla
- F2 sin expectativa neta significativa ⇒ probar variantes ya previstas (EntryMode StopOrder, OR de 5 min; `VwapTrail` ya está en §2.1; el informe debe avisar que reutilizan datos ya vistos), **sumándolas a N**. Si ninguna pasa con t\_min(N) ⇒ **descartar el ORB y probar otra estrategia sobre la misma infraestructura**. No sobreoptimizar ni subir el riesgo.
- F2 pasa, F2-K falla ⇒ ver §3.
- F3 uptime < 99% ⇒ evaluar VPS.
- F4 equity < USD 22.500 ⇒ apagar, volver a F2.
- Escalado: solo tras F4 aprobado, por capital (propio o prop firm que permita bots), nunca por más riesgo por trade.

## 7. Definition of Done (cualquier tarea)
- Compila / pasa tests; **CI `ci-ok` en verde** en el PR.
- Cumple contrato `bus_schema` y esquema SQL.
- Logs sin secretos.
- Documentado en `docs/` y versión incrementada si cambia un contrato.
- Decisión de diseño nueva ⇒ ADR en `docs/adr/` y fila D# en `01_CONTEXTO_GENERAL.md`.

## 8. Backlog post-MVP
MNQ como segundo instrumento · MGC en días de tendencia · evaluación prop firm (verificar política de bots) · filtros por régimen de volatilidad.
