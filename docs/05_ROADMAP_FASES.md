# 05 · Roadmap y gates

| Fase | Entregable | Gate (pasa si) |
|---|---|---|
| **F1c** | Migraciones SQL + core Go con ingesta | Reprocesar el mismo `bus/` 2 veces ⇒ 0 duplicados |
| F1a | Estrategia + BusIO en Playback | Heartbeat cada 10 s y lectura de `day_config` |
| F1b | RPA básico: scheduler, watchdog, ATI, Telegram | FLATTEN por ATI en sim ante heartbeat caído |
| F1d | Dashboard vistas 1–3 | Playback visible de punta a punta |
| F2 | Backtest 2–3 años (1 min, costos reales) importado | ≥200 trades · **expectativa neta > 0 con t ≥ 2** · PF ≥ 1,2 · peor racha ≤ $150 |
| F2 | Baseline de dirección aleatoria (mismo bracket, misma hora) | La estrategia supera al azar en ≥ 0,1R neto |
| F2 | Walk-forward 12m/3m | OOS ≥ 60% del IS |
| F2 | Monte Carlo 1000 | P(DD > $150) < 10% |
| F3 | Stack completo 24/7 en sim, 4 semanas | Uptime ≥ 99% en mercado · 0 intervenciones · resultado ≥ 70% del backtest · slippage ≤ 1 tick |
| F4 | Vivo, 1 MES, $500 | 20 días respetando RiskGuard |

Orden de arranque recomendado: **F1c → F1a → F1b → F1d → F2 → F3 → F4**.

## Si un gate falla
- F2 sin expectativa neta significativa ⇒ probar variantes (EntryMode StopOrder, ExitMode VwapTrail, OR de 5 min). Si ninguna pasa ⇒ **descartar el ORB y probar otra estrategia sobre la misma infraestructura**. No sobreoptimizar ni subir el riesgo.
- Escalado: solo tras F4 aprobado, por capital (propio o prop firm que permita bots), nunca por más riesgo por trade.
- F3 uptime < 99% ⇒ evaluar VPS.
- F4 equity < $350 ⇒ apagar, volver a F2.

## Definition of Done (cualquier tarea)
- Compila / pasa tests; **CI `ci-ok` en verde** en el PR.
- Cumple contrato `bus_schema` y esquema SQL.
- Logs sin secretos.
- Documentado en `docs/` y versión incrementada si cambia un contrato.
- Decisión de diseño nueva ⇒ ADR en `docs/adr/` y fila D# en `01_CONTEXTO_GENERAL.md`.

## Backlog post-MVP
MNQ como segundo instrumento · MGC en días de tendencia · evaluación prop firm (verificar política de bots) · filtros por régimen de volatilidad.
