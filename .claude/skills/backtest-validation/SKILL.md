---
name: backtest-validation
description: Protocolo para backtest, walk-forward, Monte Carlo y gates de aceptación de la estrategia ORB+VWAP en NinjaTrader 8 y en la base local del proyecto Ninja SuperBot.
---

# Validación de la estrategia — protocolo

## Datos
- MES, 2–3 años, velas de 1 min (serie principal 5 min construida sobre ellas), contratos con roll correcto (merge policy de NT8 por fecha de roll).
- Costos reales: comisión + fees del plan vigente; slippage 1 tick por lado en entradas a mercado y stops.
- Excluir días `NO_TRADE` igual que en vivo (FOMC).

## Procedimiento
1. **Baseline** con parámetros de la spec, sin optimizar. Registrar `strategy_version`.
2. **Optimización acotada**: como máximo 3 parámetros a la vez (`ORwMax`, `TargetR`, `StopFactor`), rangos gruesos. Buscar mesetas, no picos.
3. **Walk-forward** 12 meses in-sample / 3 meses out-of-sample, rodando.
4. **Monte Carlo** 1000 permutaciones de la secuencia de trades ⇒ distribución de drawdown y racha.
5. Exportar trades del Strategy Analyzer a CSV ⇒ importar con `run_mode='backtest'`.
6. Analizar en la base: cortes por día, cuartil ORw, noticias, lado VWAP, señales rechazadas.

## Gates
**Fuente única: `docs/05_ROADMAP_FASES.md` (fila F2).** No copiar umbrales a otros archivos; leerlos de ahí en cada evaluación. Reportar cada gate como pasa/no pasa con el valor medido y el umbral citado.

Requisitos de reporte adicionales:
- Expectativa neta en **R** y en USD, con estadístico t y n.
- Si se evaluaron varias variantes (EntryMode, ExitMode, OR 5 min), corregir por comparaciones múltiples y declararlo.
- Baseline de dirección aleatoria (mismo bracket, misma hora) siempre junto al resultado.

## Banderas rojas (detener y reportar)
- Resultado depende de un solo año o de pocos trades grandes (top 5 trades > 50% del neto).
- Parámetro óptimo aislado (vecinos con resultado mucho peor).
- Mejora que aparece solo tras agregar un filtro nuevo sin justificación ex-ante.
- Uso de datos que no existían en el momento de la señal (look-ahead).

## Entrega
Tabla de métricas por fase, gráficos de equity/DD (vía dashboard o export), veredicto pasa/no pasa por gate y próximos pasos.
