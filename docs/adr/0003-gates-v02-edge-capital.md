# 0003 · Gates v0.2: edge en R, capital en USD y multiple testing

**Estado:** Aceptado · **Fecha:** 2026-12-14 (portado al repo 2026-12-21)

## Contexto
Los gates v0.1 de F2 mezclaban edge y capital (`t ≥ 2`, PF, peor racha ≤ $150, Monte Carlo por permutación) y la skill `backtest-validation` repetía criterios. Con R de $15–30 y $500 de cuenta, un gate en USD puede rechazar una estrategia con edge real, o aprobar una sin edge si se ajustan parámetros hasta pasar. Además no había control de comparaciones múltiples ni exigencia de resolver salidas intrabarra.

## Decisión
1. `docs/05_ROADMAP_FASES.md` es la **fuente única** de gates; la skill solo define procedimiento.
2. Gates de **edge** E1–E8 en R (F2) y de **capital** K1–K2 en USD (F2-K), evaluados solo si F2 pasa.
3. Gates **operativos** O1–O4 en F3; el PnL de 4 semanas se reporta pero no es gate.
4. t\_min(N) por Bonferroni con registro obligatorio de cada intento en `strategy_versions`.
5. Tick Replay (o serie de 1 tick) obligatorio; Monte Carlo por bootstrap con reposición.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Mantener gates v0.1 | Simples | Confunden falta de capital con falta de edge; sin control de data snooping |
| Holm / FDR en lugar de Bonferroni | Más potencia | Más fácil de manipular; N chico hace la diferencia marginal |

## Consecuencias
- (+) Un fallo de K1–K2 se resuelve con capital, nunca tocando stop, tamaño o parámetros.
- (+) Optimizar tiene costo explícito (sube t\_min).
- (−) Hace falta más muestra (~575 trades para detectar 0,10R con t ≥ 2); con menos, el resultado es no concluyente.
- Pendiente: `docs/04` define `strategy_versions` sin columna de resultado; registrar el resultado por intento requiere una propuesta de esquema aparte.
