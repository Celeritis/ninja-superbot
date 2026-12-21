---
description: Evaluar un gate del roadmap (F1c…F4) con evidencia medida
---

Evaluá el gate de la fase: $ARGUMENTS

1. Leé el criterio **solo** de `docs/05_ROADMAP_FASES.md` (fila de esa fase). No uses umbrales de otra fuente.
2. Reuní evidencia verificable: salida de tests, consultas a la base (`run_mode` correspondiente), exports en Contexto o logs. Si falta evidencia, listá qué falta y detenete.
3. Para F2 aplicá la skill `backtest-validation` (baseline aleatoria, walk-forward, Monte Carlo, corrección por comparaciones múltiples si hubo variantes).
4. Ejecutá el subagente `risk-reviewer` sobre la evidencia.

Salida: tabla | Criterio | Umbral (citado de docs/05) | Medido | Pasa/No pasa |, veredicto global y, si falla, el camino de "Si un gate falla" de `docs/05`.
