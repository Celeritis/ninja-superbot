# 0015 · Arranque tras un apagado inesperado

**Estado:** Aceptado al mergear el PR 43 · **Fecha:** 2026-12-24 · Completa el ADR 0014

## Contexto
El 23 y el 24/12/2026 la VM se apagó dos veces sin cierre. PostgreSQL volvió solo; el core y NT8, no. René tuvo que abrir NT8, conectar, agregar la estrategia y activarla.

- `docs/03` §4.1 reactiva la estrategia solo después de un `Panic` de NT8. Un apagado no deja esa marca.
- La spec pedía arrancar el RPA "al iniciar el sistema". Una tarea que corre sin sesión [no es interactiva](https://learn.microsoft.com/en-us/answers/questions/342416/literally-stumped-why-does-the-task-scheduler-star) y no puede manejar las ventanas de NT8.
- Según [un tercero](https://affordableindicators.com/ninjatrader-help/ninjatrader-asks-for-password-every-time/), NT8 8.1 pide la contraseña en cada inicio y no tiene un ajuste para evitarlo.

## Decisión
La regla completa está en `docs/03` §4.2. Elegido por René el 24/12/2026:
- El RPA en Python recupera NT8 **solo** si Windows volvió de un apagado inesperado, 2 min después del inicio de sesión automático y sin límite horario.
- Con un inicio normal no actúa.
- Antes de que el RPA actúe, una prueba obligatoria de internet; si falla, se repite cada 90 s hasta que dé bien.
- Una sola cuenta de Windows: NT8, core y RPA corren con la actual, administradora y con UAC desactivado, también en vivo. No se crea un segundo usuario. Motivo: una falla conocida del sistema permite escalar de un usuario común a administrador, así que separarlos no detiene a quien ya entró.
- Un acceso directo en el escritorio lo lanza a mano, sin esa condición y sin la espera de 2 min.

Definido en este ADR:
- La activación automática repite el estado previo: si la estrategia estaba apagada, sigue apagada. Si René la apagó en NT8 menos de 90 s antes del corte, se reactiva; `/off` sí persiste. El acceso directo la activa siempre que pase las comprobaciones.
- Un candado común impide que la recuperación, el watchdog y las tareas programadas actúen a la vez sobre NT8.
- Ninguna de las dos vías saltea las comprobaciones de cuenta, parámetros y bloqueos.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Acceso directo de NT8 en Inicio | Sin código | Se detiene en la contraseña; no conecta ni activa |
| Servicio de Windows | Arranca sin sesión | Sin escritorio: no maneja NT8 |
| Todo dentro de NT8 (complemento) | Rápido | Necesita NT8 ya abierto; activar estrategias usa funciones internas |
| **RPA al iniciar sesión** | Cubre todo y comprueba cada paso | Depende de las ventanas de NT8 y del inicio de sesión automático |
| Segundo usuario de Windows sin administrador | Un programa malicioso necesitaría una falla más para tomar el control | Otra cuenta que mantener y mudar NT8 y credenciales; una escalada de privilegios lo anula. Descartado por René |

## Consecuencias
- (+) Un corte de luz sin posición abierta se recupera sin intervención.
- (−) Una actualización de NT8 puede cambiar las ventanas. El RPA se detiene y avisa; conviene repetir el ensayo tras cada actualización.
- (−) La contraseña de NT8 queda en Credential Manager y la sesión de Windows, abierta. Cualquier programa que corra con ese usuario puede leer la credencial.
- (−) **Riesgo aceptado:** un programa malicioso que corra en esa sesión ya es administrador, sin tener que explotar una falla. Puede leer las credenciales guardadas, cambiar el RPA y, con ATI activado, enviar órdenes a NT8.
- (−) Si la UPS ordena un apagado prolijo, Windows lo registra como normal y el RPA no actúa. Si el host guarda el estado de la VM, tampoco hay un arranque que detectar.
- (−) Con posición abierta solo protege el stop del bróker. En simulación no hay ninguno.
- (−) Cada arranque pone en cero el conteo de cortes de `docs/02` §7.1.

## Por decidir antes de F3
Con un inicio normal, NT8 lo abre René. Eso choca con O2 (0 intervenciones) si Windows se reinicia para actualizarse, y con las tareas de las 08:00 y las 09:20 ET de `docs/03` §2. Hay que decidir si los reinicios programados por el propio RPA cuentan como excepción, y confirmar que el watchdog corre también tras un inicio normal, como pide `docs/03` §4: lo que no actúa es la recuperación.

## Medido en la VM (24/12/2026, solo lectura)
| Punto | Resultado |
|---|---|
| Eventos de los dos apagados | El 41 queda después del 12 en ambos. El 6008 quedó antes del 12 en uno: por eso decide el 41 |
| Hora del corte según el 6008 | En el primero, 14 s después del último latido (calculado con la antigüedad del latido que informó el verificador): entra en los 90 s. En el segundo NT8 estaba cerrado |
| Inicio de sesión de Windows | Automático, 23 a 26 s después del arranque. Sin valor `DefaultPassword` en el registro |
| NT8 | Ejecutable con firma válida. No se conecta solo; una vez pedida, la conexión tarda ~2,5 s |
| Fila de la estrategia | Está en `NinjaTrader.sqlite`, no en el espacio de trabajo. Sobrevivió a los dos apagados; faltaba tras un cierre normal posterior, por causa no determinada |
| UI Automation | Se leen los menús, las pestañas y la grilla, incluidas cuenta, instrumento y casilla de activación. Los `AutomationId` de las celdas llevan el encabezado en el idioma de NT8 |
| ATI | Desactivado |
| Usuario | Administrador, con UAC desactivado |

## Por comprobar en la VM
- Que el host encienda la VM al volver la energía, y cómo se apaga la VM durante un corte: de golpe, prolijo o con el estado guardado.
- Con el inicio rápido de Windows activado, que un apagado normal no deje un 41 y sí un evento 12 en el arranque siguiente.
- Ventana de inicio de sesión de NT8: qué pide, sus controles y si el campo de contraseña acepta `ValuePattern`.
- Controles de los submenús (conexión, simulación global) y lectura completa de los parámetros.
- Si la fila de la estrategia sobrevive a un cierre normal.
- Si Sim101 conserva posición y órdenes tras un cierre de golpe.
- Si `orders_connected` queda en verdadero con el mercado cerrado.
- Tolerancia entre la hora del 6008 y la de `day_state.json`.
- Si NT8 abre alguna vez con la estrategia ya habilitada, y si ejecuta al abrir un OIF que quedó en `incoming`.

## Referencias
`docs/03` §4.1, §4.2 y §5 · `docs/05` §1 · ADR 0010, 0011, 0014 · [evento 41 de Windows](https://learn.microsoft.com/en-us/troubleshoot/windows-client/performance/event-id-41-restart)
