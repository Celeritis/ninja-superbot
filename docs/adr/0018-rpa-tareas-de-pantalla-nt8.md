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
6. `--revisar` hace las comprobaciones sin tocar la pantalla.

## Consecuencias
- No reemplaza el arranque automático del ADR 0015; comparte la base de pantalla.
- El programa controla el nombre de la conexión, no las cuentas que crea. Alcanza mientras no opere.
- Los textos de menú dependen del idioma español y de la versión 8.1.9.3: un cambio lo detiene.
