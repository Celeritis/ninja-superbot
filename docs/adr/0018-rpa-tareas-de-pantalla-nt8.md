# 0018 — RPA de tareas de pantalla en NinjaTrader 8

- **Estado:** aceptado por René (01/01/2027) para construirlo y hacer un solo ensayo. El uso normal requiere otra aprobación.
- **Fecha:** 2027-01-01

## Contexto
Conectar fuentes de precios, lanzar descargas de historial, compilar y correr backtests exige clics que NinjaTrader 8 no expone por API. Esos pasos frenaban el plan hasta que René tuviera tiempo.

## Decisión
1. Programa Python (`orchestrator/superbot_rpa`) con pywinauto/UIA. Lo arranca René y confirma el plan en pantalla; un arranque ejecuta un plan y termina. No queda a la escucha de pedidos.
2. Lista cerrada de tareas y de entradas de menú. No existe tarea para activar estrategias, enviar órdenes ni conectar otra fuente que Simulación o Reproducción.
3. Antes de cada clic comprueba que ninguna estrategia esté activada y que no haya conexiones ajenas. Ante una duda o un dato ilegible, se detiene.
4. El resultado se confirma con los registros de NinjaTrader y de la descarga, no con la pantalla.
5. Ante un fallo de acceso se detiene: no reintenta ni escribe claves.
6. Cada clic va primero por UI Automation. Si en 15 s NinjaTrader no registra ninguna reacción, se repite una sola vez con el ratón, después de comprobar que bajo el puntero está esa entrada y no otra cosa.
7. Un plan con `seguir` anota la tarea fallida y pasa a la próxima. Después de un fallo, las corridas de la cartera que falten se omiten, sin gastarse. Cortan siempre: una estrategia activada, una conexión ajena, un fallo de acceso, un diálogo abierto, una pantalla ilegible o un backtest que no termina.
8. `--revisar` hace las comprobaciones sin tocar la pantalla.

## Consecuencias
- No reemplaza el arranque automático del ADR 0015; comparte la base de pantalla.
- El programa controla el nombre de la conexión, no las cuentas que crea. Alcanza mientras no opere.
- Los textos de menú dependen del idioma español y de la versión 8.1.9.3: un cambio lo detiene.

## Medido el 01/01/2027 (NT8 8.1.9.3)
- Los 6 backtests de la cartera corrieron por el RPA, uno por vez y sin errores; el ensayo previo usó una estrategia de ejemplo. Cada corrida fue autorizada por René.
- El fin de un backtest se reconoce por un `.xml` nuevo en `strategyanalyzerlogs`. El botón «Abordar» no se vio durante la corrida. El `.cs` de arranque apareció con la estrategia de ejemplo y no con las propias.
- La estrategia escribe su CSV al terminar el backtest y no procesa la última vela guardada.
- Prueba completa: compilar tardó 7 s y el pedido de descarga funcionó, sin tramos nuevos que bajar.
- Desconectar: pulsar la entrada «Simulación», por `Invoke` o con ratón, no tiene efecto. La entrada contiene dos elementos «Desconectar»; el botón `btnDisconnect` funcionó al primer `Invoke` el 01/01/2027. Con la conexión cerrada ese botón existe pero sin superficie.
- Conectar Simulación: el primer `Invoke` funcionó, pero NinjaTrader respondió «Logon failed» (abierto desde el 28/12/2026): el RPA se detuvo, como corresponde. Reconectar exige que René reinicie e inicie sesión.
- Conectar Reproducción no deja rastro en el registro por `Invoke` ni con ratón. Causa desconocida; no la necesita ningún plan vigente.
- Las corridas `demo-*` y `demo2-*` repiten las seis con el código para demo, en otra carpeta: sirven para comparar operaciones y no reemplazan el resultado original. Las autoriza René al arrancar el plan.

## Excepción del 01/01/2027: cartera demo
René aprobó ese día, **por esta única vez**, que el RPA cree tres cuentas simuladas, cargue las cinco estrategias de la cartera demo y las active. Fuera de ese caso sigue vigente la decisión 2. Primero se miden los diálogos con la tarea `medir`, que los abre, anota sus controles y los cierra sin aceptar.
