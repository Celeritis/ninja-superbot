# 0015 · Arranque tras un apagado inesperado

**Estado:** Aceptado al mergear el PR 43 · **Fecha:** 2026-12-24 · Completa el ADR 0014 y modifica tres de sus reglas

## Contexto
El 23 y el 24/12/2026 la VM se apagó dos veces sin cierre. PostgreSQL volvió solo; el core y NT8, no. René tuvo que abrir NT8, conectar, agregar la estrategia y activarla.

- `docs/03` §4.1 reactiva la estrategia solo después de un `Panic` de NT8. Un apagado no deja esa marca.
- La spec pedía arrancar el RPA "al iniciar el sistema". Una tarea que corre sin sesión [no es interactiva](https://learn.microsoft.com/en-us/answers/questions/342416/literally-stumped-why-does-the-task-scheduler-star) y no puede manejar las ventanas de NT8.
- Según [un tercero](https://affordableindicators.com/ninjatrader-help/ninjatrader-asks-for-password-every-time/), NT8 8.1 pide la contraseña en cada inicio y no tiene un ajuste para evitarlo.

## Decisión
La regla completa está en `docs/03` §4.2 a §4.5. Elegido por René el 24/12/2026:
- El RPA en Python recupera NT8 **solo** si Windows volvió de un apagado inesperado, 2 min después del inicio de sesión automático y sin límite horario.
- Con un inicio normal no actúa: René lanza el RPA con el acceso directo. El apagado ordenado también lo hace él.
- **La estrategia está siempre activa**, sin importar si lo estaba antes del corte. Para frenarla se la bloquea.
- `day_config` se genera siempre, queda guardado en PostgreSQL y el archivo se reconstruye desde ahí. Sin calendario de noticias, ese día no se opera.
- Si falta la fila de la estrategia, el RPA la recrea por la ventana de NT8 desde los registros locales, sin escribir en `NinjaTrader.sqlite`.
- Un trade sin salida conocida deja la estrategia bloqueada hasta la revisión de René, que recibe un manual y carga el resultado con el acceso directo "Revisar operación".
- MFA de NinjaTrader solo al operar en vivo con dinero real. Si NT8 pide el código, el RPA espera a que René lo ingrese.
- Antes de que el RPA actúe, una prueba obligatoria de internet; si falla, se repite cada 90 s hasta que dé bien.
- Una sola cuenta de Windows: NT8, core y RPA corren con la actual, administradora y con UAC desactivado, también en vivo. No se crea un segundo usuario. Motivo: una falla conocida del sistema permite escalar de un usuario común a administrador, así que separarlos no detiene a quien ya entró.
- Un acceso directo en el escritorio lo lanza a mano, sin esa condición y sin la espera de 2 min.

Definido en este ADR:
- El bloqueo usa `control.json` (`LOCK`), que ya existe: sin cambio de contrato. En el código de la estrategia 0.3.2 se lee en el primer ciclo en tiempo real, antes de aplicar una vela que pueda dar entrada.
- Lo que falla por cuenta, fila o parámetros deja la estrategia sin activar. ATI apagado y una falla de NT8 también, porque sin eso no se la puede cerrar o activar.
- Un candado común impide que la recuperación, el watchdog y las tareas programadas actúen a la vez sobre NT8.
- Ninguna de las dos vías saltea las comprobaciones de cuenta, parámetros y bloqueos.

**Reglas del ADR 0014 que cambian:**

| Antes | Ahora |
|---|---|
| Tras un FLATTEN o el segundo `Panic`, la estrategia quedaba apagada hasta el día siguiente | Queda activa y bloqueada hasta el día siguiente |
| Con una revisión pendiente (salida desconocida o pérdida mayor a 1R) quedaba apagada, y se levantaba con `/on` | Solo por falta de resultado registrado: queda activa y bloqueada, y se levanta al cargar el resultado; vuelve a operar al día siguiente |
| `/off` la apagaba | `/off` la bloquea, igual que `/lock` |

Sin cambio: `EQUITY_FLOOR` sin `risk ack` y el tope de 3 activaciones por día siguen dejándola apagada.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Acceso directo de NT8 en Inicio | Sin código | Se detiene en la contraseña; no conecta ni activa |
| Servicio de Windows | Arranca sin sesión | Sin escritorio: no maneja NT8 |
| Todo dentro de NT8 (complemento) | Rápido | Necesita NT8 ya abierto; activar estrategias usa funciones internas |
| **RPA al iniciar sesión** | Cubre todo y comprueba cada paso | Depende de las ventanas de NT8 y del inicio de sesión automático |
| Recrear la fila escribiendo en `NinjaTrader.sqlite` | No depende de las ventanas | Formato interno sin documentar; guarda también el historial de órdenes y puede dañarse |
| Guardar la clave del MFA en la VM | Inicio sin intervención | Deja los dos factores en la misma máquina y anula la protección |
| Segundo usuario de Windows sin administrador | Un programa malicioso necesitaría una falla más para tomar el control | Otra cuenta que mantener y mudar NT8 y credenciales; una escalada de privilegios lo anula. Descartado por René |

## Consecuencias
- (+) Un corte de luz sin posición abierta se recupera sin intervención.
- (−) Sin calendario de noticias no hay operaciones. Hoy no hay ninguna fuente definida: hasta tenerla, cada día queda en `NO_TRADE`, salvo que se cargue a mano el calendario o el `day_config`.
- (−) Tras un inicio normal, si René no lanza el RPA no hay watchdog ni avisos.
- (−) En vivo, si NT8 pide el código de MFA tras un corte, no hay recuperación hasta que René lo ingrese.
- (−) Una actualización de NT8 puede cambiar las ventanas. El RPA se detiene y avisa; conviene repetir el ensayo tras cada actualización.
- (−) La contraseña de NT8 queda en Credential Manager y la sesión de Windows, abierta. Cualquier programa que corra con ese usuario puede leer la credencial.
- (−) **Riesgo aceptado:** un programa malicioso que corra en esa sesión ya es administrador, sin tener que explotar una falla. Puede leer las credenciales guardadas, cambiar el RPA y, con ATI activado, enviar órdenes a NT8.
- (−) Si la UPS ordena un apagado prolijo, Windows lo registra como normal y el RPA no actúa. Si el host guarda el estado de la VM, tampoco hay un arranque que detectar.
- (−) Con posición abierta solo protege el stop del bróker. En simulación no hay ninguno.
- (−) Cada arranque pone en cero el conteo de cortes de `docs/02` §7.1.

## Por decidir antes de F3
Con un inicio normal, el RPA lo lanza René. Eso choca con O2 (0 intervenciones) si Windows se reinicia para actualizarse: hasta que René lo lance no hay tareas de las 08:00 y las 09:20 ET ni watchdog. Hay que decidir si los reinicios programados por el propio RPA cuentan como excepción.

## Por aprobar antes del código
**1. Dónde se guarda el resultado cargado a mano.** `trades` y `trades.schema.json` exigen `mae`, `mfe` y `slippage_ticks`, que tras un corte no se conocen.

| Opción | A favor | En contra |
|---|---|---|
| **Tabla nueva `trade_reviews`** (recomendada) | No toca los campos del contrato ni `trades`; las estadísticas no reciben datos inventados | Los límites y métricas tienen que sumar dos fuentes; hay que aclarar las descripciones de `day_state.schema.json` |
| Permitir vacíos en `trades` | Una sola tabla | Cambia una tabla y una regla ya aprobadas; cada consulta debe contemplar vacíos |

**2. Señal sin entrada.** La señal se escribe antes de enviar la orden: un corte en ese instante deja una "operación sin salida" que nunca existió. El manual no cubre ese caso. Se propone agregar la opción "La entrada no se ejecutó" a "Revisar operación". Hasta aprobarla, sigue bloqueado.

**3. Fuente del calendario de noticias.** Para empezar se propone un CSV semanal cargado a mano, el respaldo que ya prevé `docs/04` §3. También falta fijar cuántos minutos antes y después de cada dato se bloquean.

**4. Feriados y ruedas acortadas.** Falta definir de dónde sale esa lista y si una rueda acortada se opera: el cierre forzado es a las 15:50 ET.

## Medido en la VM (24 y 28/12/2026, solo lectura)
| Punto | Resultado |
|---|---|
| Eventos de los dos apagados | El 41 queda después del 12 en ambos. El 6008 quedó antes del 12 en uno: por eso decide el 41 |
| Hora del corte según el 6008 | En el primero, 14 s después del último latido. En el segundo NT8 estaba cerrado. Ya no decide si se activa la estrategia |
| Inicio de sesión de Windows | Automático, 23 a 26 s después del arranque. Sin valor `DefaultPassword` en el registro |
| NT8 | Ejecutable con firma válida. No se conecta solo; una vez pedida, la conexión tarda ~2,5 s |
| Fila de la estrategia | Está en `NinjaTrader.sqlite`, no en el espacio de trabajo. Sobrevivió a los dos apagados; faltaba tras dos cierres normales posteriores, por causa no determinada |
| Inicio de sesión de NT8 (un arranque, a mano) | La ventana aparece a los 5,5 s y `ControlCenter`, a los 29,6 s. Usuario `tbUserName`, contraseña `passwordBox` dentro de `tbPassword`, botón `btnLogin`. El campo de contraseña ofrece `ValuePattern`; escribir en él no se probó. En el medio se abre unos 11 s una ventana web, "Autorizar", cuyo contenido UI Automation no expone |
| UI Automation | Se leen los menús, las pestañas y la grilla, incluidas cuenta, instrumento y casilla de activación. Los `AutomationId` de las celdas llevan el encabezado en el idioma de NT8 |
| ATI | Desactivado |
| Usuario | Administrador, con UAC desactivado |

## Por comprobar en la VM
- Que el host encienda la VM al volver la energía, y cómo se apaga la VM durante un corte: de golpe, prolijo o con el estado guardado.
- Con el inicio rápido de Windows activado, que un apagado normal no deje un 41 y sí un evento 12 en el arranque siguiente.
- Inicio de sesión de NT8: qué pide la ventana "Autorizar" y si se completa sola con usuario y contraseña, y escribir la contraseña con `ValuePattern`. El `textBox` oculto junto al campo de contraseña no se lee nunca.
- Si conectar falla cuando pasaron más de 80 min del inicio de sesión (visto una vez: "Expired Access Token"). Si se confirma, hay que decidir cómo renovar la sesión.
- Controles de los submenús (conexión, simulación global) y lectura completa de los parámetros.
- Qué hace que la fila de la estrategia se pierda en un cierre normal.
- Ventana de alta de estrategias: controles, y si acepta todos los parámetros y los conserva al reabrir NT8.
- Si `FLATTENEVERYTHING` también deshabilita la estrategia.
- Un `LOCK` escrito antes de activar: `LOCKED` dentro de los 30 s del primer latido y ninguna entrada.
- Cuánto tarda la estrategia desde que se activa hasta su primer latido: define si alcanzan los 60 s.
- Si Sim101 conserva posición y órdenes tras un cierre de golpe.
- Si `orders_connected` queda en verdadero con el mercado cerrado.
- Si NT8 abre alguna vez con la estrategia ya habilitada, y si ejecuta al abrir un OIF que quedó en `incoming`.

## Referencias
`docs/03` §4.1 a §4.5 y §5 · `docs/04` §2 a §4 · `docs/05` §1 · ADR 0010, 0011, 0014 · [evento 41 de Windows](https://learn.microsoft.com/en-us/troubleshoot/windows-client/performance/event-id-41-restart)
