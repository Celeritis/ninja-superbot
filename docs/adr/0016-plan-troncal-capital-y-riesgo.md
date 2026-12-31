# 0016 · Plan troncal v1: capital de USD 25.000 y límites de riesgo

**Estado:** Propuesto (René aprobó el plan el 31/12/2026; se acepta al mergear) · **Fecha:** 2026-12-31

## Contexto
El catálogo de estrategias de futuros se adoptó como base del plan del proyecto. Su [revisión](https://claude.ai/artifact/9ZGaFzvXPnTp8tSjfZQxas) encontró choques con la especificación en capital, criterios, datos y convivencia de estrategias. La [versión 1 del plan](https://claude.ai/artifact/GqFqMRUtCDyvHnMcdjKR3E) los resuelve.

Con USD 500, el límite diario de USD 50 dejaba el stop máximo en 9 puntos: el capital, y no la estrategia, descartaba días.

## Decisión
1. **Capital de diseño: USD 25.000**, cuenta propia. No se deposita hasta aprobar F3.
2. **Riesgo:** USD 125 por operación (0,5%), USD 250 diarios y simultáneos (1%), USD 500 semanales (2%) y piso de USD 22.500 (90%). Sigue 1 contrato MES. El tamaño nunca aumenta después de perder ni de ganar.
3. **Una estrategia por instrumento** en la misma cuenta, para no romper la verificación de posición de `docs/02` §7.1.
4. **Tenencia nocturna** solo para líneas con ADR propio; `OrbVwapMes` sigue intradía.
5. **Criterios:** `docs/05` sigue siendo la única fuente. Se agrega E0 (probabilidad y asimetría) como primer filtro y N pasa a ser acumulado en todo el proyecto.
6. **Tramos de datos** comunes para estrategias nuevas (`docs/05` §2.2).

Precisiones de esta redacción, a confirmar en la revisión del PR:
- `MaxTradeRiskUSD` es un parámetro nuevo; los demás límites solo cambian de valor.
- Los mínimos de E0 (0,15R y 0,10R) se miden en los tramos IS y OOS de E5, porque el ORB no usa los tramos de §2.2.
- El límite de riesgo simultáneo queda escrito, pero no hay un control que lo aplique: hoy opera una sola estrategia. Es requisito para sumar la segunda.

## Alternativas consideradas
| Opción | A favor | En contra |
|---|---|---|
| USD 25.000 con 0,5% por operación (elegida) | Entran stops de hasta 24 puntos en MES | Más dinero expuesto en F4 |
| USD 2.600 | Menos capital en juego | El 0,5% son USD 13: no entra ningún contrato MES |
| Seguir con USD 500 | Pérdida máxima muy acotada | El capital descarta días operables y K1–K2 probablemente fallen |

## Consecuencias
- (+) F2-K y la operación miden la estrategia y no la falta de capital.
- (−) Los límites en USD suben 5 veces: un error operativo cuesta más. Relativos a la cuenta, bajan de 10% a 1% diario.
- (−) t\_min de F2 sube de 2,73 a 3,16: para detectar 0,10R hacen falta unos 1.440 trades. MES existe desde 2019, así que un ORB con ventaja modesta puede quedar descartado.
- (−) K1–K2 se aflojan medidos en pérdidas: de unas 3 pérdidas máximas a unas 20.
- (−) Falta implementar los límites en `nt8/` y sus tests, después del PR #36, que toca los mismos archivos. `BacktestAccountUsd` (hoy 500) y el piso tienen que cambiar juntos: con uno solo, el backtest queda en `EQUITY_FLOOR`.
- (−) Hasta entonces, el piso del código es USD 350 y no protege una cuenta de USD 25.000: no se opera.
- (−) `day_config` solo endurece: con los montos viejos publicados, F3 mediría otra muestra (stop máximo de 9 puntos).

## Referencias
`docs/01` D27 · `docs/02` §7, §7.2, §9 · `docs/05` §2, §2.2, §3, §5 · ADR 0012 y 0013
