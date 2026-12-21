---
description: Evaluar un gate del roadmap (F1c…F4, F2-K) con evidencia medida
---

Evaluá el gate de la fase: $ARGUMENTS

1. Leé el criterio **solo** de `docs/05_ROADMAP_FASES.md` (fila de esa fase y, para F2/F2-K/F3, las tablas de §2 E1–E8, §3 K1–K2, §4 O1–O4 y §5 t\_min(N)). No uses umbrales de otra fuente.
2. Reuní evidencia verificable: salida de tests, consultas a la base (`run_mode` correspondiente), exports en Contexto o logs. Si falta evidencia, listá qué falta y detenete.
3. Para F2 y F2-K aplicá la skill `backtest-validation` (precondiciones con Tick Replay, registro de intentos y N, baseline aleatoria, walk-forward, bootstrap con reposición, t\_min(N)). F2-K solo se evalúa si F2 pasa.
4. Ejecutá el subagente `risk-reviewer` sobre la evidencia.

Salida: tabla | Criterio | Umbral (citado de docs/05) | Medido | Pasa/No pasa/No concluyente |, veredicto global y, si falla, el camino de "Si un gate falla" de `docs/05`.
