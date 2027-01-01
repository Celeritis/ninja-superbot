# ADR 0017 — Cartera de tres partes en NinjaTrader: backtest y demo

- **Estado:** aprobado por René el 31/12/2026 (diseño y pase a NinjaTrader; pase a demo, el 01/01/2027).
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

2. **Operan en backtest y en demo, nunca con dinero real.** `CarteraBase` solo envía órdenes en la cuenta Backtest, en la cuenta simulada de su parte y en Playback101. Una cuenta real exige autorización de René y otro PR.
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
- No usan el bus, RiskGuard ni `LinkRecovery`. Lo que hace falta en demo está en la sección siguiente.
- La lista de feriados de Tokio llega a 2027.

## Resultado de la comparación de señales (31/12/2026)
Con velas de futuros, las señales coinciden con las de las pruebas en 84%, 93% y 84% (partes 1, 2 y 3, esta solo en MNQ y MES): menos del 95% exigido. Con las mismas velas, los motores C# y los programas originales coinciden al 100%, así que la diferencia es de precios, no de código. René decidió seguir y medir la versión en futuros como una prueba nueva (N = 29), con criterio fijado antes de calcular.

## Demo (autorizado por René el 01/01/2027)
En futuros, el backtest cumplió los cuatro criterios fijados antes de calcular (t 4,35; 91,9% de la ganancia por unidad de riesgo original). Son años ya vistos: la demo busca evidencia nueva.

1. **Una cuenta simulada por parte:** `SimCartera1`, `SimCartera2` y `SimCartera3`. Las tres partes operan MNQ y podrían ir en sentidos opuestos.
2. **Sin estado propio de posiciones.** Cada arranque rehace la historia con las mismas reglas, y NT8 lleva la cuenta a la posición resultante (`ImmediatelySubmitSynchronizeAccount`). Con un corte de más de unos segundos, NT8 hace lo mismo al volver (`Recalculate`). Consecuencia aceptada: al encender, puede entrar en una operación ya empezada. En una cuenta ajena no se sincroniza nada.
3. **Condiciones para operar.** Si falta una, no opera: historia mínima (180, 60 y 400 días para las partes 1, 2 y 3) sin ruedas de Nueva York incompletas (menos de tres cuartos de sus minutos), unión `MergeBackAdjusted`, los contratos exactos del diseño, el contrato principal según NT8 y una sola estrategia por cuenta e instrumento.
4. **Límite de caída común** (`PortfolioGuard`): 18% desde el máximo pausa y 23% descarta, sobre USD 250.000 fijos y sumando las tres cuentas. El máximo y los límites valen solo con dos lecturas seguidas, separadas por 50 segundos o más. Cierra todo y no se levanta solo: lo levanta René borrando `limite.txt`. Una falla de lectura o escritura se tolera 5 minutos; al arrancar, no.
5. **Cambio de contrato:** cierra a las 16:00 ET del último día hábil anterior al cambio que usa NT8 y deja de operar. Hay que activar la estrategia en el contrato siguiente.
6. **Órdenes:** un rechazo se reintenta al minuto siguiente y una orden perdida, a los 2 minutos. Con 5 rechazos seguidos, o si la parte 1 queda sin stop de protección, cierra y deja de operar.
7. **Cuenta distinta de la estrategia durante 3 minutos:** cierra lo que tenga la cuenta en ese instrumento y deja de operar. Las cuentas son exclusivas de la cartera.
8. **Al desactivarla** se cancela la compra pendiente de la parte 1, que si no quedaría en el mercado sin stop. El stop y el objetivo de una posición abierta quedan, siempre que NT8 tenga desactivada la opción de cancelar las órdenes de salida al desactivar una estrategia (así está en la VM).
9. **Registro** en una carpeta común: ejecuciones, eventos, minutos por hora, estado actual y un renglón diario del resultado. La orden de sincronización de NT8 no figura en las ejecuciones; el precio queda en el estado.

**Sin Nikkei al empezar.** Los ajustes entre contratos que NT8 trae para MNK no coinciden con los de NKD (difieren en 1.425 puntos desde 03-26) y meterían saltos falsos en los 400 días de historia. Se suma cuando la señal salga de NKD y la orden vaya a MNK, con precios en vivo comprobados. Hasta entonces su lugar queda vacío y no se reparte.

Limitaciones:
- NT8 no vuelve a activar estrategias después de reiniciarse, y en un corte largo puede deshabilitarlas (`docs/03` §4.1). La posición simulada queda sin vigilancia hasta reactivarlas. Se detecta porque `estado_*.txt` deja de actualizarse.
- Desactivar una estrategia no cierra su posición: hay que cerrarla a mano. Lo mismo si al arrancar falta una condición y la cuenta tiene posición. Si la compra se llena mientras se cancela, queda sin stop: hay que mirar la cuenta después de desactivar.
- El control de la historia mira solo de 9:30 a 16:00 ET: no detecta huecos nocturnos ni de la rueda en curso.
- Sin conexión, una cuenta simulada no ejecuta sus stops.
- El FLATTEN del RPA puede cerrar también estas cuentas; la cartera lo toma como el punto 7.
- Las partes 2 y 3 no tienen stop en el mercado, igual que en las pruebas. El límite común se controla cuando llegan velas.
- Detener por rechazos no se recuerda si NT8 reinicia la estrategia.
- En Playback, probar una parte por vez y borrar la carpeta `playback` antes de cada prueba.
