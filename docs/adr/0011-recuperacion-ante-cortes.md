# 0011 · Recuperación ante cortes

**Estado:** Aceptado; decisiones 1 y 4 modificadas por el ADR 0014 (propuesto) · **Fecha:** 2026-12-22

## Contexto
Cualquier estado no conectado, tras la primera conexión, bloquea el día ET sin mirar hora, duración ni posición. Con posición abierta, el cierre se envía durante el corte: si el stop se ejecuta en el bróker, ese cierre puede abrir una posición inversa. Con `ConnectionLossHandling.KeepRunning` NT8 [sigue como si no hubiera habido corte](https://docs.ninjatrader.com/ninjascript/connectionlosshandling), sin que se validen los huecos de velas.

René pidió que el SuperBot se recupere de cortes inusuales en lugar de limitarse a bloquear, y aprobó el diseño con las decisiones 1–5 (22/12/2026).

## Decisión
La regla completa está en `docs/02` §7.1 y `docs/03` §4.

| # | Tema | Decisión |
|---|---|---|
| 1 | Sin posición | Se rearma por evidencia (cuenta, órdenes y velas), sin límite de duración |
| 2 | Con posición y todo coincidente | Se retoma el trade; en vivo, solo tras aprobar la prueba 9. Ante cualquier duda, cierre + `LOCKED` |
| 3 | `day_state.json` incompleto o ausente, o `day_config.json` ausente o de un día anterior | Se espera sin operar hasta `LastEntryET`. Reemplaza los 120 s del ADR 0010, el rechazo inmediato del ADR 0008 y el del archivo viejo del ADR 0006 (este último, aprobado por René el 22/12/2026 después del diseño: si el RPA cae, lo normal es que quede el archivo de ayer). Un archivo inválido sigue anulando el día |
| 4 | Watchdog del RPA | Con heartbeat vivo y enlace caído, solo avisa |
| 5 | Aviso sin internet | Vigía externo, a elegir en F1b |

Se mantiene `KeepRunning`: `Recalculate` recrea el motor. El estado inicial del enlace es `CORTE`, así que un enlace ya caído al arrancar pausa y verifica en lugar de bloquear.

**Precisión de la decisión 4:** el heartbeat no dice si la estrategia está verificando, así que el plazo de 60 s de la verificación con posición lo aplica la propia estrategia, que cierra y bloquea. El RPA hace FLATTEN si la posición sigue abierta 120 s, contados como dice `docs/03` §4: la estrategia puede tardar cerca de 80 s en agotar sus reintentos y dos cierres a la vez pueden abrir una inversa. No cambia `bus_schema/`.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Rearmar solo si el corte duró ≤ 60 s | Simple | El tiempo no mide el daño: 5 s pueden falsear una vela y 5 min pueden no dejar rastro |
| Cerrar y bloquear siempre con posición | Menos casos | Paga costos y corta trades sanos |
| `ConnectionLossHandling.Recalculate` | NT8 reprocesa las velas | Recrea el motor y no comprueba la cuenta real |
| Estado `PAUSED` en el heartbeat | Visible para el RPA | Cambia el contrato; `connected` alcanza hoy |

## Pruebas pendientes (VM, Sim101 con datos en vivo)
Playback no valida la reconexión con un proveedor real. El corte se hace con una regla de firewall solo para NinjaTrader; falta comprobar que corte conexiones ya abiertas.

| # | Prueba | Qué confirma |
|---|---|---|
| 1 | Corte de 20 s y de 3 min, sin posición | Pausa, velas recuperadas y rearme |
| 2 | Corte durante el OR | OR recalculado igual al del gráfico recargado |
| 3 | Corte con posición, sin tocar el stop | Stop y target siguen activos; retoma |
| 4 | Corte con posición y precio más allá del stop | Sin posición inversa al volver |
| 5 | Corte justo después de enviar la entrada | Estado de la orden sin confirmar |
| 6 | NT8 cerrado a la fuerza con posición, y VM pausada 2 min | Cierre al arrancar; detección por reloj |
| 7 | Core apagado a las 09:29 y encendido a las 10:05 | Espera y arranque tardío |
| 8 | Enlace intermitente con posición, y vuelta solo del enlace de órdenes | El plazo de 60 s no se reinicia; se verifica sin precios |
| 9 | Con el bróker real, antes de F4 (la 8 de la propuesta aprobada) | El stop se ejecuta con NT8 desconectado, y qué pasa con el target |

## Consecuencias
- (+) Un corte sin posición no cuesta el día si los datos vuelven antes de las 11:00 ET.
- (+) No se envían órdenes a ciegas durante un corte.
- (−) Durante un corte solo protege un stop que ya esté en el bróker. En simulación las órdenes se [simulan en la PC](https://forum.ninjatrader.com/forum/ninjatrader-8/platform-technical-support-aa/1098054-pending-stops-tp-orders-on-disconnect) y no actúan. Sin stop, cada 10 puntos en contra son $50.
- (−) Según la [ayuda de NT8](https://static.ninjatrader.com/support/helpGuides/nt8/where_do_your_orders_reside_.htm), una orden aceptada vive en el bróker o la bolsa, pero el OCO se simula en la PC con las conexiones NinjaTrader y Rithmic, y vive en el servidor con Continuum e Interactive Brokers. Con OCO local, si el target se ejecuta durante un corte el stop queda vivo y puede abrir una posición inversa **antes** de que el bot vuelva: al volver se cierra, pero esa pérdida no se puede evitar desde la estrategia. René eligió NinjaTrader Brokerage con la conexión nativa (22/12/2026), así que este riesgo aplica en vivo. Falta confirmarlo con el soporte; si se confirma, la mitigación se decide antes de F4.
- (−) Más estados y casos de prueba en `nt8`.
- Supuesto: el proveedor entrega las velas del corte a los pocos segundos, con volumen equivalente al de tiempo real.
- NinjaTrader da respuestas distintas sobre las ejecuciones ocurridas durante un corte: [se reconocen al volver](https://forum.ninjatrader.com/forum/ninjatrader-8/strategy-development/1156233-market-position-and-order-status-after-connection-loss) o [no emiten eventos](https://forum.ninjatrader.com/forum/ninjatrader-8/strategy-development/1084757-keeprunning-and-recalculate). Por eso se consulta la cuenta.
- Abierto para F3: un día con corte puede perder una señal que el replay sí toma; falta definir cómo lo cuenta el gate O4.

## Referencias
`docs/02` §1, §7, §7.1 · `docs/03` §4 · ADR 0006, 0008, 0009, 0010.
