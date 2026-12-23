# 0013 · Plan de pruebas de F2

**Estado:** Aceptado, pendiente de implementar · **Fecha:** 2026-12-22

## Contexto
La [investigación de traders y del ORB](https://claude.ai/artifact/LY5ayCeY2UJMWLdwhobFwz) dejó preguntas que solo responde un backtest propio: si conviene salir por VWAP, y si el break-even y el time stop aportan. `docs/05` §2 estima en ~1075 los trades necesarios para detectar 0,10R con t ≥ 2,73; 2 o 3 años no alcanzan.

## Decisión
René aprobó el 22/12/2026 sumar estas pruebas a F2:
1. `VwapTrail` contra objetivo fijo, cruzada con los tres anchos del ADR 0012.
2. Sin break-even y sin time stop, por separado, sobre la configuración base.
3. Histórico de MES desde 2019, si hay ticks.
4. Resultados por nivel de volatilidad, solo descriptivos.
5. Gate E9 (aprobado después de mergear el plan, antes de la primera corrida): los 12 meses reservados no pueden dar pérdida.

Precisiones de esta redacción, a confirmar en la revisión del PR:
- **Regla de `VwapTrail`:** la spec solo decía "trailing por VWAP". Se define con velas de 5 min cerradas, sin look-ahead y con la misma cadencia que la entrada.
- **Elección única sin suplente**, dejando fuera los últimos 12 meses.
- **E9 con menos de 20 trades es no concluyente**, el mismo mínimo que usa E7 por año.
- **Vecinos de E8 fuera de N**, porque solo pueden descartar. Es una excepción a `docs/05` §5.
- **`VwapTrail` y los interruptores no llegan a sim/vivo** (`CONFIG_INVALID`). Si `VwapTrail` gana en F2, hay que adaptar antes la recuperación ante cortes (`docs/02` §7.1).
- **Pruebas 7 y 8 sobre la base fija**, para que N sea realmente 8.

La evidencia a favor de salir por VWAP viene de [otra estrategia](https://alexandria.unisg.ch/server/api/core/bitstreams/a99aba00-f967-49b3-aceb-f544dc386e0b/content) (momentum en SPY, revisión cada 30 min y banda además del VWAP). Es una hipótesis, no un resultado trasladable.

## Consecuencias
- (+) t\_min queda fijo en 2,73 antes de ver datos.
- (−) E9 también puede descartar una estrategia buena que tuvo un mal último año.
- (−) Una t de 2,73 es más exigente que la de una sola configuración (2,00).
- (−) Hay que implementar `VwapTrail` y permitir apagar el break-even y el time stop solo en backtest.
- (−) Falta confirmar que haya ticks de MES desde 2019 en NT8 y qué cuestan.
