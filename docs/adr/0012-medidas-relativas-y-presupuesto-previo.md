# 0012 · Medidas relativas al ATR y presupuesto de riesgo antes de entrar

**Estado:** Aceptado · **Fecha:** 2026-12-22

## Contexto
Los umbrales de `docs/02` v0.8 están en puntos fijos y el mercado cambió de escala:
- En el Playback del 14 al 17/12/2026 el OR midió 42,75, 24,00, 16,25 y 40,00 puntos: con `ORwMax = 14` no se opera ningún día. Así F2 difícilmente llegue a los 200 trades de E1.
- `StopMax = 6` recorta el stop de medio rango por capital, no por mercado. Una [medición del ES de 2014 a 2026](https://tradingstats.net/orb-breakout-strategy-guide/) da 12 puntos de recorrido en contra mediano tras una ruptura confirmada en 5 min.
- RiskGuard mira la pérdida ya ocurrida. Tras un stop de 6 puntos quedan unos USD 16 del límite diario: el segundo trade se cerraría cerca de los 3 puntos, con un riesgo distinto al de la spec.
- Con un costo de USD 4,40, un stop de 3 puntos paga 0,29R.

## Decisión
René aprobó C1 a C4 el 22/12/2026:

| # | Decisión |
|---|---|
| C1 | Ancho del OR como fracción del ATR(14) diario. Candidatos para F2: 0,30, 0,45 y sin máximo |
| C2 | Stop = 0,5 × ORw, sin tope. En sim/vivo, si el riesgo no cabe en el presupuesto, no se opera |
| C3 | Antes de entrar, la pérdida posible con costos tiene que caber en lo que resta del límite diario, del semanal y hasta el piso de equity (los dos últimos, aprobados por René el mismo día tras la revisión de riesgo) |
| C4 | Costo ida y vuelta ≤ 0,15R |

Precisiones de esta redacción, a confirmar en la revisión del PR:
1. `ORwMin` y `StopMin` se eliminan: C4 exige un stop de 6 puntos o más, equivalente a un OR de unos 12.
2. ATR con media simple sobre RTH, sin el día actual, para que no dependa del historial cargado ni mire hacia adelante.
3. `ORwMaxAtr = 0,30` como valor provisional hasta F2.
4. Los tres controles son de día (`FILTER_FAIL`), porque R no cambia durante la sesión. No hace falta tocar `bus_schema/` ni la base.
5. E1–E8 se corren sin límites en USD (`docs/05` §2).

## Alternativas
- **Subir `ORwMax` y `StopMax` a otros puntos fijos:** vuelve a vencer cuando cambie la escala.
- **Ancho como % del precio:** corrige el nivel del índice, pero no la volatilidad.
- **Mantener el tope del stop:** protege el capital dentro de un trade mal dimensionado; es preferible no operar ese día.
- **Stop máximo de 3 puntos:** evaluado con René; el costo sube a 0,29R y exige entre 46% y 47% de aciertos, según el redondeo del target.

## Consecuencias
- (+) F2 mide la estrategia, no los recortes por capital.
- (+) Ningún trade empieza con un riesgo que RiskGuard vaya a cortar antes del stop, salvo gap o slippage mayor al estimado.
- (−) Con equity entre USD 350 y 384,40 el bot no opera ni se bloquea: queda en `DONE` cada día hasta que René lo revise. Tras dos stops completos en la semana no opera hasta el lunes.
- (−) Con USD 500, sim y vivo no operan con OR mayores a 18 puntos, y después de un stop completo no hay segundo trade. F2 puede pasar con un subconjunto operable perdedor: el informe lo separa, y falta decidir si lleva un gate propio antes de F4. K1–K2 siguen usando la muestra completa.
- (−) C4 descarta los OR de menos de unos 12 puntos. En años de menor volatilidad puede reducir mucho la muestra: contarlo al empezar F2.
- (−) Con un stop más ancho, el filtro de espacio (≥ 1R) también rechaza más.
- (−) Hacen falta 15 RTH previas cargadas, también en Playback. En backtest, el roll no debe crear saltos falsos en el ATR.

## Fuera de alcance
- `VwapTrail`, las pruebas sin break-even ni time stop y el histórico desde 2019, propuestos en la misma investigación, sin aprobar.
- `StopMax` se usa también al adoptar un fill desconocido (`OrbEngine.OnEntryFilled`): lo reemplaza el stop del OR vigente o, sin OR, 6 puntos (`docs/02` §7.2).
