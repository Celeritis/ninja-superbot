# ADR 0017 — Cartera de tres partes en NinjaTrader: solo backtest

- **Estado:** aprobado por René el 31/12/2026 (diseño y pase a NinjaTrader; el pase a demo queda pendiente de su autorización).
- **Números:** 0015 y 0016 están reservados por los PR 43 y 45.

## Contexto
La cartera de tres estrategias a riesgo igual pasó su segunda prueba por el margen mínimo (t 2,016 con 2 exigido). La evidencia es débil y no habilita dinero real. El siguiente paso aprobado es llevarla a futuros en NinjaTrader con las reglas congeladas, empezando por el backtest.

## Decisión
1. Tres estrategias nuevas e independientes de `OrbVwapMes`, cada una con su motor puro:

| Parte | Estrategia | Motor | Contrato y tamaño |
|---|---|---|---|
| 1 | `CarteraRuptura` | `BreakoutEngine` | MNQ × 7 |
| 2 | `CarteraRuidoDia` | `NoiseAreaEngine` | MNQ × 4 |
| 3 | `CarteraCaidas` | `DipEngine` | MNQ × 3, MES × 4, MYM × 6, MNK × 5 |

2. **Solo operan en backtest.** `CarteraBase` no envía órdenes con ninguna otra cuenta (Playback, Sim101, demo o real). Habilitarlas exige autorización de René y otro PR.
3. Los tamaños corresponden a USD 250.000 simulados, con los pesos de noviembre de 2025. El FTSE 100, quinto índice de la parte 3, no está en NinjaTrader: su lugar queda vacío y no se reparte.
4. Serie de 1 minuto y contrato continuo **MergeBackAdjusted**: las reglas usan diferencias de precio o proporciones dentro del día, y sumar una constante al precio casi no las cambia. Sin ajuste, cada vencimiento crearía un salto falso.
5. Un tick de deslizamiento en órdenes a mercado y stop. El objetivo se llena al tocarlo, como en las pruebas. La comisión se activa en el Strategy Analyzer.

## Diferencias conocidas con los programas de las pruebas
- Parte 1: la apertura de la hora se conoce al cerrar su primer minuto, así que una orden nueva rige un minuto después.
- Parte 1: NT8 puede llenar el objetivo en el mismo minuto de la entrada y, si stop y objetivo caen en un minuto, decide por un recorrido supuesto. Las pruebas no permitían lo primero y daban por ejecutado el stop.
- Parte 2: si falta justo la vela de la revisión, la orden sale un minuto más tarde.
- Parte 3: usa el precio del futuro durante el horario de la bolsa, no el del índice.
- Costos: las pruebas cobraron más que un tick (parte 1, 1 punto por lado y spread; parte 2, 0,005% y spread; parte 3, 0,05% por ejecución, además de financiamiento nocturno en las partes 1 y 3). Los resultados netos no son comparables.
- Las pruebas usaron CFD e índices; acá son futuros. Por eso se comparan las señales antes de mirar resultados: tienen que coincidir el 95% o más.

## Consecuencias
- El backtest no confirma nada nuevo: esos años ya se vieron. Sirve para comprobar que NinjaTrader ejecuta las mismas reglas.
- No usan el bus, RiskGuard ni la recuperación ante cortes. Antes de demo hay que resolver: cortes y reinicios, cambio de vencimiento, una cuenta simulada por parte (las tres operan MNQ) y los límites de caída de 18% y 23%.
- La lista de feriados de Tokio llega a 2027.

## Resultado de la comparación de señales (31/12/2026)
Con velas de futuros, las señales coinciden con las de las pruebas en 84%, 93% y 84% (partes 1, 2 y 3, esta solo en MNQ y MES): menos del 95% exigido. Con las mismas velas, los motores C# y los programas originales coinciden al 100%, así que la diferencia es de precios, no de código. René decidió seguir y medir la versión en futuros como una prueba nueva (N = 29), con criterio fijado antes de calcular.
