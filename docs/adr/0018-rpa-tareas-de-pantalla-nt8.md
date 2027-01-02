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
- El programa controla el nombre de la conexión, no las cuentas que crea. Solo las tareas de la excepción de abajo exigen una cuenta exacta.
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

Cómo queda acotada en el código (`cartera_demo.py`, `nt_estrategias.py`):
- **Carga.** Lista cerrada de cinco estrategias con su cuenta, contratos, días y carpeta. El RPA completa el alta, la relee entera y recién entonces acepta. Quedan apagadas. Una que ya está en la lista no se agrega otra vez, y si no la cargó el RPA se detiene.
- **Encendido.** Las tres de MNQ; MES y MYM se suman al final si los datos que les faltaban pasan el control. El plan es cerrado, en orden y sin seguir tras un fallo. Solo corre entre el domingo 03/01/2027 a las 20:00 y el viernes 08/01/2027 a las 18:00 de Argentina, y no cerca del cierre diario.
- Antes de cada una exige Simulación conectada, la fila en su cuenta, la cuenta como recién creada y las anteriores operando bien. Después espera 15 minutos seguidos con "inicio en vivo", `opera=si` y la cuenta igual a la estrategia. Ante un desvío no enciende las siguientes, no apaga nada y avisa.
- Cada encendido deja una marca: no se repite. Lo arranca René, como todo lo demás.
- El RPA no puede leer "Gestión" (pérdida de conexión) en el alta: vale el `Recalculate` que fija el código de la estrategia.
- **Importar dos ruedas.** René pidió ese día cargar las velas que faltaban. La tarea `importar_rueda` importa dos archivos fijos, controlados por su huella: MES 18/12/2026 y MYM 23/01/2026. Una sola vez cada uno, con copia previa, formato de fin de barra y zona UTC. Si una opción no aparece tal cual, cierra sin importar. El control de lo importado se hace aparte.
- **Un solo arranque y presencia de una persona.** René lo pidió y aprobó el 01/01/2027 (23:23 ART). El plan `encender-todo.json` conecta, mira las cuentas, carga las filas que falten y recién entonces enciende. Se puede lanzar hasta dos horas antes: prepara todo y espera las 20:00. Si falta una fila y ya hay una estrategia encendida, se detiene sin cargar.
  - Antes de cada paso espera 5 s sin mouse ni teclado. Un paso que falla antes de aceptar se cancela y se repite entero, hasta tres veces, volviendo a leer la pantalla. Conectar no se repite: un segundo clic podría desconectar.
  - Lo que pudo quedar hecho no se repite: una carga aceptada se resuelve leyendo la lista, y la casilla de encendido se pulsa una sola vez por estrategia. Ante la duda, se detiene.
  - Una ventana ajena tiene 3 minutos para cerrarse; el RPA no la cierra. Un aviso de NinjaTrader corta siempre, y desde que se pulsa una casilla también corta en el acto cualquier ventana o diálogo nuevo.
  - La relectura previa al OK solo vale si nadie tocó mouse ni teclado mientras se hacía. Si la lista cambió sin que el RPA aceptara, se detiene.
  - `ensayar_carga` completa el alta, la relee y cancela: sirve para ensayar sin dejar nada.
