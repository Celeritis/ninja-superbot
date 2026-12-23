---
name: backtest-validation
description: Protocolo para backtest, walk-forward, Monte Carlo y gates de aceptación de la estrategia ORB+VWAP en NinjaTrader 8 y en la base local del proyecto Ninja SuperBot. Usar al diseñar, correr o evaluar cualquier backtest u optimización.
---

# Validación de la estrategia — protocolo (v0.2)

> **Los umbrales viven solo en `docs/05_ROADMAP_FASES.md` (§2 edge E1–E9, §3 capital K1–K2, §4 operativos O1–O4, §5 multiple testing).** Esta skill define el procedimiento; si algo acá contradice a `docs/05`, manda `docs/05`.

## Datos
- MES desde 2019 si hay ticks (`docs/05` §2), velas de 1 min (serie principal 5 min construida sobre ellas), contratos con roll correcto (merge policy de NT8 por fecha de roll).
- **Tick Replay activado o serie secundaria de 1 tick** para resolver stop, target, break-even y time stop. Sin esto el resultado no es evaluable (fills optimistas cuando stop y target caen en la misma vela).
- Costos reales: comisión + fees del plan vigente; slippage 1 tick en toda orden a mercado y en stops.
- Excluir días `NO_TRADE` igual que en vivo (FOMC). Ventanas de noticias por día desde el CSV histórico de `econ_events`.

## Procedimiento
1. **Registro previo.** Antes de cada corrida, alta en `strategy_versions` (`version`, `git_sha`, `params`). Toda corrida suma a N, también las descartadas; excepción: los vecinos de E8 (`docs/05` §2.1).
2. **Baseline** con parámetros de la spec, sin optimizar.
3. **Baseline aleatorio**: misma hora de entrada y mismo bracket, dirección al azar, cantidad de simulaciones según `docs/05` E4 ⇒ distribución de expectativa del azar (gate E4).
4. **Plan cerrado:** correr las 8 configuraciones de `docs/05` §2.1 y elegir una sola, sin suplente ni mirar los últimos 12 meses; recién después, evaluarlos (gate E9). Cualquier grilla extra suma a N y requiere aprobación de René: como máximo 3 parámetros a la vez (`ORwMaxAtr`, `TargetR`, `StopFactor`), rangos gruesos. Buscar mesetas, no picos (gate E8). Cada celda de la grilla suma a N.
5. **Walk-forward** 12 meses in-sample / 3 meses out-of-sample, rodando. Parámetros congelados antes de cada ventana OOS; reportar el OOS concatenado (gate E5).
6. **Significancia**: t de la expectativa neta por trade en R contra t\_min(N) de `docs/05` §5. Reportar también el Deflated Sharpe Ratio.
7. **Monte Carlo** por bootstrap con reposición (cantidad de series según `docs/05` §3) en USD ⇒ distribución de DD máximo y racha perdedora (gates K1–K2). La permutación sola de la secuencia no alcanza: subestima colas.
8. Exportar trades del Strategy Analyzer a CSV ⇒ importar con `run_mode='backtest'`.
9. Analizar en la base: cortes por año, día, cuartil ORw, noticias, lado VWAP, señales rechazadas (gates E6–E7).

## Banderas rojas (detener y reportar)
- Resultado depende de un solo año o de pocos trades grandes.
- Parámetro óptimo aislado (vecinos con resultado mucho peor).
- Mejora que aparece solo tras agregar un filtro nuevo sin justificación ex-ante.
- Uso de datos que no existían en el momento de la señal (look-ahead): niveles del día calculados con la vela en curso, gap antes de las 9:30, calendario de noticias actual aplicado al pasado.
- Corridas no registradas o N subestimado.
- Propuesta de achicar el stop o subir contratos para pasar K1–K2.

## Entrega
Tabla por gate (E1–E9, K1–K2) con valor, umbral de `docs/05` y veredicto pasa / no pasa / no concluyente; N y t\_min usados; capital requerido (`floor + DD_P95`); gráficos de equity/DD (dashboard o export); próximos pasos.
