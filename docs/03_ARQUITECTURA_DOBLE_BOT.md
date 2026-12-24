# 03 · Arquitectura del doble bot — v0.11

> **Cambios v0.11:** el RPA recupera NT8 tras un apagado inesperado de Windows, o a pedido con un acceso directo (§4.2). Corre al iniciar sesión, no como servicio. Sin cambio de contrato. **Pendiente de implementar.** Ver `docs/adr/0015`.
>
> **Cambios v0.10:** reconexión cuando NT8 deja de reintentar: el complemento `SuperBotLink` reconecta y el RPA reactiva la estrategia (§4.1). Contrato v1.4.0: `link.json` (NT → RPA). **Pendiente de implementar.** Ver `docs/adr/0014`.
>
> **Cambios v0.9:** el watchdog avisa ante un enlace caído y solo hace FLATTEN en los casos de §4; vigía externo para avisar sin internet (§4). Sin cambio de contrato. Ver `docs/adr/0011`.
>
> **Cambios v0.8:** contrato v1.3.0: suma `day_state.json` (core → NT), el estado del día y de la semana que NT8 aplica antes de permitir entradas; el heartbeat se escribe también en cada cambio de estado; Playback usa un bus propio (§3). Ver `docs/adr/0010`.
>
> **Cambios v0.7:** `control.json` presente pero inválido ⇒ la estrategia aplica `LOCK` (fail-safe, motivo `MANUAL_LOCK`); `RESUME` solo levanta `MANUAL_LOCK` (§4). Sin cambio de contrato. Ver `docs/adr/0008`.
>
> **Cambios v0.6:** contrato v1.2.0: suma `bus_schema/api_event.schema.json`, el cuerpo de `POST /api/events` (RPA → core por HTTP, no es un archivo del bus). Token local en Credential Manager (§5). Ver `docs/adr/0007`.
>
> **Cambios v0.5:** contrato del bus v1.1.0 (§3): `heartbeat.json` suma `state_reason` y `state_detail` (motivo de `DONE`/`LOCKED`). Ver `docs/adr/0006`.
>
> **Cambios v0.4:** los CSV NT → core se escriben como lotes con nombre `trades_<YYYYMMDDTHHMMSSfffZ>.csv` (tmp → rename) y nunca se anexan en el lugar; el core los consume y los archiva. Sin cambios en `bus_schema/` (contrato sigue en v1.0.0). Ver `docs/adr/0005`.
>
> **Cambios v0.3:** contrato del bus v1.0.0 (§3): `signals.csv` suma `run_mode` y `strategy_version` (alinea con la tabla `signals` de `04`); convenciones de tipos y formatos en `bus_schema/`. Ver `docs/adr/0003`.

**Principio:** solo el bot de trading envía órdenes. El RPA enciende, vigila, apaga y —solo en emergencia— cierra todo vía ATI.

```
┌──────────── Windows (PC propia o VPS) ────────────┐
│ BOT 1: TRADING (NinjaScript C# en NT8)            │
│  OrbVwapMes.cs → señal, órdenes, RiskGuard        │
│        ▲ day_config / control      │ heartbeat    │
│        │       C:\SuperBot\bus\     ▼ trades.csv  │
│ BOT 2: RPA / ORQUESTADOR (Python, con sesión)     │
│  scheduler · watchdog · nt_control (pywinauto)    │
│  ati (FLATTEN) · notifier (Telegram)              │
│                                                   │
│ superbot-core (Go) ── PostgreSQL ── Dashboard     │
└───────────────────────────────────────────────────┘
```

## 1. Horario
- Lógica en ET: Python `zoneinfo("America/New_York")`; C# `TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time")`.
- La estrategia convierte cada vela a ET; no depende de la zona de Windows ni de NT8.

## 2. Ciclo del RPA (ET)
| Hora | Tarea |
|---|---|
| 08:00 | Pre-market: NT8 arriba/login, conexión, datos, saldo, roll, noticias ⇒ `day_config.json` |
| 09:20 | Estrategia habilitada + heartbeat vivo (si no, habilitar por UI con las condiciones de §4.1 punto 3, salvo las de `gave_up_ts` y conteo de `Panic`) |
| 09:30–15:50 | Watchdog cada 15 s |
| 16:15 | EOD: el core procesa trades y métricas; reporte Telegram |
| 17:00–18:00 | Mantenimiento: reinicio NT8, logs, backup. Sábado: Windows Update + reboot |
| Dom 17:30 | Health check completo pre-Globex |

Arranque: inicio de sesión automático de Windows y tarea "al iniciar sesión" (Task Scheduler); el RPA no corre como servicio (§4.2). Sin suspensión, UPS, 4G de respaldo.

## 3. Contrato de interfaz (`C:\SuperBot\bus\`)
Escritura atómica: `archivo.tmp` → rename. Todo `ts` en UTC ISO-8601.

| Archivo | Dirección | Campos |
|---|---|---|
| `day_config.json` | RPA → NT | `date_et, mode, instrument, news_block_windows[], daily_loss_usd, weekly_loss_usd, equity_floor_usd, version` |
| `day_state.json` | core → NT, RPA | `ts, date_et, complete, incomplete_reason, lock_reason, sim{}, live{}, version`; cada bloque: `long_taken, short_taken, unresolved_today, winner, realized_pnl_usd, week_pnl_before_today_usd` |
| `control.json` | RPA → NT | `cmd: LOCK\|RESUME, issued_ts, nonce` |
| `heartbeat.json` | NT → RPA (10 s y cada cambio de `state`/`state_reason`) | `ts, state, position, avg_px, daily_pnl, connected, strategy_version, state_reason, state_detail` |
| `link.json` | NT → RPA (10 s y cada cambio) | `ts, status, orders_connected, prices_connected, down_since, gave_up_ts, attempts, instrument, account_position, active_orders, version` |
| `trades_<ts>.csv` | NT → core | `trade_uuid, signal_id, side, entry_ts, entry_px, exit_ts, exit_px, stop_px, target_px, r_pts, mae, mfe, slippage_ticks, fees, exit_reason, run_mode, strategy_version` |
| `signals_<ts>.csv` | NT → core | `signal_id, ts, direction, taken, reject_reason, filters_json, run_mode, strategy_version` |
| `bars_1m_<ts>.csv` | NT → core | `instrument, ts, o, h, l, c, v` |

Los JSON Schemas viven en `/bus_schema` y son la fuente de verdad (contrato **v1.4.0**; `api_event.schema.json` describe `POST /api/events`, `docs/04` §4). Convenciones clave:
- `ts` solo con sufijo `Z` y como máximo milisegundos (`2027-01-12T14:30:00.250Z`). `bars_1m.ts` = **inicio** de la vela (NT8 sella al cierre ⇒ el productor resta 1 min). `signals.ts` = cierre de la vela 5m de la señal.
- `instrument` = nombre NT8 (`MES 03-27`). `signal_id` y `trade_uuid` = UUID v4. `strategy_version` = semver.
- `day_config.version` = versión semver del contrato; NT rechaza un major distinto.
- `day_state.json`: lo escribe solo el core (`docs/04` §2) y lo leen NT (`docs/02` §1) y el RPA, solo para decidir si activa (§4.1) y, tras un apagado, para ubicar la hora del corte (§4.2). `complete = false` ⇒ NT no opera.
- **Playback usa un `BusDirectory` propio**, distinto del de sim/vivo: sus filas llevan `run_mode = sim` y, en el bus real, se sumarían al cupo y a la semana. El core de sim/vivo no debe ingerir ese directorio.
- `state_reason`: null salvo `state ∈ {DONE, LOCKED}`; enum en `bus_schema/heartbeat.schema.json`. `state_detail`: texto ≤ 200 caracteres, o null (obligatorio null si `state_reason` es null).
- `daily_pnl` en USD neto, realizado + no realizado; `mae`/`mfe` en puntos.
- CSV: UTF-8 sin BOM, `,`, punto decimal, encabezado en el orden de la tabla, vacío = `null`; `filters_json` como JSON entre comillas.
- CSV NT → core en **lotes**: cada archivo es un lote cerrado `<mensaje>_<YYYYMMDDTHHMMSSfffZ>.csv` (UTC, p. ej. `trades_20270112T151437480Z.csv`) escrito con tmp → rename; el productor nunca anexa a un archivo ya renombrado. El nombre sin sufijo (`trades.csv`) se acepta como lote único. El core consume `^(trades|signals|bars_1m)(_[0-9TZ]+)?\.csv$`, ignora `*.tmp` y mueve cada lote a `bus/archive/AAAA-MM-DD/` tras el commit (docs/04 §2).

## 4. Kill switch (4 capas)
1. RiskGuard dentro de la estrategia. `control.json` (`LOCK`/`RESUME`) actúa sobre esta capa: un archivo inválido ⇒ `LOCK` (fail-safe, `MANUAL_LOCK`); `RESUME` solo levanta `MANUAL_LOCK`, nunca un `LOCKED` de RiskGuard o de conexión.
2. Watchdog: heartbeat > 60 s, posición fuera de horario, posición ≠ esperada, desconexión.
   - Heartbeat vivo con `connected = false`: **solo avisa**, de inmediato si además `position ≠ 0`. La recuperación es de la estrategia (`docs/02` §7.1); un FLATTEN simultáneo competiría con ella.
   - FLATTEN por ATI si el heartbeat supera 60 s (salvo lo dispuesto en §4.1), o si con `connected = true` hay `position ≠ 0` durante más de 120 s con la estrategia en `LOCKED` o pasadas las 15:50 ET. Los 120 s cuentan desde lo último que ocurra: el bloqueo, las 15:50 o la vuelta de `connected = true`. Son 120 s porque la estrategia puede tardar cerca de 80 s en agotar sus propios reintentos, y dos cierres a la vez pueden abrir una posición inversa.
   - `connected` = órdenes **y** precios `Connected` en NT8. No distingue cuál cayó, ni muestra la verificación o un feed mudo. Con `connected = false`, `position`, `avg_px` y `daily_pnl` pueden ser el último valor conocido. Si hay posición, René decide: cerrar desde la app del bróker o, si solo cayeron los datos, con `/flatten`.
   - `state = PRE_MARKET` a las 09:40 ET o después: avisa que la estrategia sigue esperando `day_config` o `day_state`.
   - **Vigía externo (F1b):** un servicio fuera de esta PC avisa cuando el SuperBot deja de reportar, porque sin internet Telegram tampoco sale. La señal no lleva datos de cuenta ni de operaciones. Servicio a elegir en F1b.
3. ATI de NT8: OIF `FLATTENEVERYTHING` (activar ATI en Options) — funciona aunque la estrategia esté colgada.
4. Telegram: `/status`, `/lock`, y con PIN `/flatten`, `/off` y `/on`.

### 4.1 Cuando NT8 deja de reintentar
NT8 reintenta durante un rato (~105 s medidos). Después registra `Panic`, cierra la conexión y deshabilita la estrategia; no se encontró un ajuste que lo evite. La recuperación se reparte así:

**1. Complemento `SuperBotLink` (AddOn de NT8): reconecta.**
- Actúa solo sobre la conexión de la cuenta configurada y solo si se cerró con `Panic`. Llama a `Connection.Connect` a los 10, 20 y 40 s, y después cada 60 s, sin tope; no lo hace si NT8 ya está conectando.
- Una conexión o desconexión manual durante los reintentos termina el ciclo hasta el próximo `Panic`.
- No envía órdenes, no toca estrategias y no guarda ni registra credenciales: usa la sesión abierta en NT8.
- Escribe `link.json`:
  - `ts`, `down_since`, `gave_up_ts`: UTC con `Z`. `down_since` es el inicio de la caída actual (o del complemento, si NT8 aún no conectó), null si `CONNECTED`.
  - `status`:
    - `CONNECTED`: órdenes **y** precios conectados.
    - `LOST`: falta alguno y el complemento no está reintentando (NT8 todavía reintenta, o la desconexión fue manual).
    - `GAVE_UP`: hubo `Panic` y espera el próximo intento.
    - `RECONNECTING`: `Connect` en curso.
    - `SESSION_EXPIRED`: NT8 pide iniciar sesión. Los reintentos terminan y el RPA avisa.
  - `orders_connected`, `prices_connected`: booleanos, por separado.
  - `gave_up_ts`: el **primer** `Panic` desde que la estrategia estuvo viva, o null. No cambia con intentos fallidos ni con otra caída antes de reactivarla. Vuelve a null cuando `heartbeat.json` trae un `ts` más de 5 s posterior y de menos de 60 s de antigüedad. Se guarda en disco y sobrevive a un reinicio de NT8. El RPA cuenta un `Panic` por cada valor distinto.
  - `attempts`: entero, llamadas a `Connect` desde el último `Panic`; vuelve a 0 al quedar `CONNECTED`.
  - `instrument`: nombre NT8. `account_position` (entero, positivo long y negativo short) y `active_orders` (entero, órdenes no terminales) son los reales de la cuenta en ese instrumento; null sin lectura válida y siempre que `orders_connected = false`. Si `instrument` difiere del de `day_config`, el RPA los trata como null.

**2. RPA: ordena la cuenta.** Con el heartbeat detenido (más de 60 s sin actualizarse) y `orders_connected = true` durante 30 s, corresponda o no reactivar:
- `account_position` o `active_orders` null ⇒ espera y avisa.
- Alguno distinto de 0 ⇒ FLATTEN por ATI, también si solo hay órdenes: un stop huérfano puede abrir una posición inversa. A los 120 s, si sigue habiendo posición y ninguna orden activa en dos lecturas separadas 15 s, un segundo y último FLATTEN, también con 30 s de `orders_connected`. Si no alcanza, alerta crítica cada 60 s hasta que René confirme.

**3. RPA: reactiva la estrategia** si se cumple todo:
- El último `heartbeat.ts` está entre 20 s antes y 5 s después de `gave_up_ts`. Si no, la detuvo otra cosa (René, un error): avisa y no reactiva.
- `status = CONNECTED` durante 30 s, y posición y órdenes en 0 durante 15 s seguidos.
- No hizo falta FLATTEN en el punto 2. Si hizo falta, no se reactiva hasta el día ET siguiente.
- No hubo más de un `Panic` en el día ET entre 09:30 y `LastEntryET`; los de otras horas no suman a este límite. Con el segundo no se reactiva hasta el día siguiente: cada arranque pone en cero el conteo de cortes de `docs/02` §7.1. Tope general: 3 reactivaciones por día ET.
- Si el último heartbeat del día tenía `LOCKED` con motivo distinto de `MANUAL_LOCK`, `day_state.json` es posterior y trae `lock_reason`. Si no, espera al core y avisa. Con `EQUITY_FLOOR` sin `risk ack` no se reactiva: avisa.
- No hay un apagado manual (`/off` por Telegram) ni una revisión pendiente de un trade interrumpido. Ambos se levantan solo con `/on`.

Para habilitar, lee la casilla y exige una sola fila `OrbVwapMes`, con la cuenta, el instrumento y todos los parámetros aprobados para esa versión (§4.2, paso 7) y deshabilitada; si no, no toca nada y avisa. Desde el pedido no envía FLATTEN durante 60 s: el cierre de una posición que aparezca es de la estrategia (`docs/02` §7). Si el heartbeat vuelve, rige §4. Si no vuelve, la deshabilita por UI si figura habilitada, lo confirma en la grilla, aplica el punto 2 y avisa. Si no logra confirmarlo, espera hasta 120 s desde el pedido, aplica el punto 2 y envía alerta crítica. En ambos casos no vuelve a habilitarla ese día. Las reactivaciones, los `Panic`, el apagado manual y la revisión pendiente se guardan en disco: sobreviven a un reinicio del RPA.

**Watchdog:** con `link.json` vigente (60 s o menos), el punto 2 **reemplaza** al FLATTEN de §4 por heartbeat, también si la estrategia se colgó sin `Panic`: nunca corren los dos. Con `orders_connected = false`, un heartbeat detenido solo avisa, porque un FLATTEN no llegaría al bróker. Si `link.json` falta, es inválido, tiene otro major o más de 60 s, rige §4 y no se reactiva. Entre dos FLATTEN automáticos, de §4 o del punto 2, pasan al menos 120 s; la hora del último se guarda en disco.

**Trade interrumpido:** durante el corte solo lo protege el stop que esté en el bróker. No se retoma; queda sin cierre registrado, bloquea el día (`unresolved_today`) y cuenta como −1R. Si no se conoce el precio de salida o la pérdida fue mayor a 1R, el RPA no vuelve a habilitar la estrategia hasta que René lo revise, porque la semana quedaría subestimada.

### 4.2 Arranque tras un apagado inesperado
Módulo `recovery` del RPA. Recupera NT8 cuando Windows vuelve de un corte de energía, a cualquier hora. No es un servicio: corre en la sesión de escritorio, porque un proceso sin escritorio no puede manejar las ventanas de NT8.

**Cuándo actúa**

| Origen | Condición | Espera | Activa la estrategia |
|---|---|---|---|
| Automático | El arranque actual de Windows siguió a un apagado inesperado, o hay una recuperación pendiente | 2 min desde el inicio de sesión y, después, internet (paso 0) | Solo si estaba activa al cortarse |
| Acceso directo en el escritorio | Siempre: es una orden de René | Solo internet (paso 0) | Sí |
| Automático con inicio normal | — | — | `recovery` no hace nada: deja un evento y termina. NT8 lo abre René |

- **Lanzamiento:** tarea de Task Scheduler "al iniciar sesión" del usuario que opera NT8, solo con la sesión abierta y sin pedir privilegios elevados. La espera de 2 min la hace el RPA, no la tarea: así el corte queda anotado en disco desde el primer segundo.
- **Apagado inesperado:** en el registro `System`, después del último evento 12 de `Kernel-General` (inicio del sistema), hay un 41 de `Kernel-Power`. Se compara por orden de registro, no por hora. El 6008 de `EventLog` no decide, porque puede quedar registrado antes que el 12 de su propio arranque: solo aporta la hora del corte, tomada del que tenga hora posterior a la de ese evento 12. No distingue un corte de luz de un cuelgue o de un apagado forzado de la VM: los tres cuentan. Si no puede leer el registro, avisa y no actúa.
- **Una vez por arranque:** cerrar y volver a abrir la sesión no repite una recuperación terminada.
- **Foto del corte:** con cualquier origen, antes de tocar el core o NT8 guarda copia de `heartbeat.json` y `day_state.json`, y anota las señales tomadas sin trade del día ET de ese heartbeat, buscadas en `bus/` y `bus/archive/`. Un segundo corte no pisa la foto de una recuperación pendiente.
- **Recuperación pendiente:** el avance se guarda en disco. Si otro corte, un reinicio (también normal) o la caída del RPA la interrumpe, se retoma en el arranque siguiente. Una recuperación detenida con aviso está terminada, no pendiente.
- **Estrategia activa al cortarse:** el último `heartbeat.ts` es como máximo 90 s anterior a la hora del corte. Esa hora es la más reciente entre la del evento 6008 y el `ts` de `day_state.json`; si difieren más que la tolerancia medida en la VM, falta alguna o hay un `ts` futuro, recupera NT8, no activa y avisa. Con varios apagados que el RPA no llegó a anotar, vale el primero posterior al último heartbeat. Un heartbeat posterior al corte que no venga de `recovery` anula el dato: alguien ya usó NT8. **Límite:** si René deshabilita la estrategia en NT8 menos de 90 s antes del corte, se reactiva; el apagado que persiste es `/off`.

**Pasos.** Antes del primero, y sin tomar el candado: si NT8 ya estaba abierto y con latido vigente, no cambia nada; informa lo que publica el heartbeat y termina. Cada paso se comprueba antes de seguir y tiene un plazo máximo, salvo las esperas sin tope indicadas.
0. **Internet, obligatorio:** ningún otro paso empieza hasta que esta prueba dé bien, tampoco con el acceso directo ni al retomar una recuperación pendiente.
   - Prueba: resolver por DNS y abrir una conexión HTTPS con certificado válido contra dos destinos independientes, definidos en la configuración, con 10 s de plazo cada uno. Alcanza con que responda uno. No envía datos del bot ni de la cuenta. Un ping o el estado de la placa de red no cuentan.
   - Si falla, espera 90 s y repite la misma prueba, sin tope de intentos. Cada intento queda en el log local y en la ventana del acceso directo; sin internet no puede salir ningún aviso. Al recuperarse, el aviso de inicio informa cuánto esperó.
   - Solo prueba la salida a internet. Que NinjaTrader responda se comprueba en los pasos 3 y 5.
1. **Base:** reloj con 2 s de desfase como máximo, PostgreSQL en marcha y un solo proceso del core, que arranca si falta. Si en 10 min algo de esto falla, avisa, y sigue solo hasta el paso 6: ordenar la cuenta no depende de la base.
2. **NT8:** retira los OIF viejos de `incoming` y abre una sola instancia. Con dos procesos, o uno que no responde, se detiene; nunca mata NT8.
3. **Inicio de sesión:** un intento por apertura de NT8, anotado en disco antes de escribir la contraseña; si uno falla o un corte lo deja sin resultado, no se repite solo. Reglas de la contraseña en §5. Si NT8 pide otra verificación, se detiene.
4. **Modo:** elige el trading simulado, tilda el modo de simulación global y lo vuelve a leer. No elige trading en vivo: habilitarlo es una decisión de F4. Antes de conectar lee la grilla: si alguna estrategia aparece habilitada, la deshabilita, lo confirma y deja anotado "no activar".
5. **Conexión:** termina con `orders_connected = true`. La pide solo con `link.json` vigente, `status = LOST`, sin órdenes conectadas y sin que NT8 esté conectando; repite cada 60 s sin tope y avisa a los 10 min. Con `GAVE_UP` o `RECONNECTING` espera a `SuperBotLink`; con `SESSION_EXPIRED` se detiene.
6. **Cuenta:** con `orders_connected = true` durante 30 s aplica el punto 2 de §4.1, aunque falten precios. `instrument` se compara con el de la configuración del RPA y, si hay `day_config` de hoy, también con ese. Si hizo falta FLATTEN, ese día ET no se activa.
7. **Fila de la estrategia:** exige una sola fila `OrbVwapMes`, deshabilitada, con la cuenta, el instrumento y **todos** los parámetros iguales a los aprobados para esa versión, que están en la configuración del RPA. No corrige valores: si algo difiere, se detiene.
   - Si aparece habilitada sin pedido del RPA, también si ocurre después de conectar: la deshabilita, lo confirma en la grilla, espera a que se detenga el latido, aplica el paso 6, deja anotado "no activar" y se detiene con aviso.
   - Sin ninguna fila se detiene con aviso, y René la agrega. NT8 la guarda en su base `NinjaTrader.sqlite` junto con el historial de órdenes: restaurar una copia lo haría retroceder.
   - Los parámetros aprobados son de solo lectura para el usuario del RPA.
8. **Activar:** exige `status = CONNECTED` durante 30 s y un `day_state.json` con `ts` posterior al inicio de la recuperación, `date_et` de hoy y `complete = true`, sin `signals_*` ni `trades_*` pendientes en el bus. Rigen además las condiciones del punto 3 de §4.1, salvo la de `gave_up_ts`: el límite de `Panic` se mantiene y el tope de 3 activaciones por día ET incluye estas. Habilita y comprueba con el procedimiento de §4.1. Termina con un latido de menos de 60 s y `connected = true`.

**Qué no cambia**
- El horario no limita la recuperación, pero sí las entradas: `LastEntryET`, los bloqueos y el cupo salen de `docs/02`. Sin `day_config` de hoy la estrategia queda activa y no opera; este módulo no lo genera.
- Un trade abierto al cortarse no se retoma: rige "Trade interrumpido" de §4.1. Cuenta como tal si en la foto del corte hay `position ≠ 0`, `state = IN_POSITION` o una señal tomada sin trade, o si `day_state.json` trae `unresolved_today > 0` en el bloque de la cuenta configurada, aunque la cuenta vuelva plana.
- El acceso directo no saltea ninguna comprobación, ni levanta un `/off` o una revisión pendiente: informa el motivo y no activa.

**Controles permitidos.** El RPA actúa solo sobre una lista cerrada de `AutomationId` dentro de `ControlCenter` y de la ventana de inicio de sesión. Nunca busca un control por su texto: los gráficos tienen botones que envían órdenes y su "Cerrar" se llama igual que el de la ventana.

**Requisito:** ATI activado en NT8. Desactivado, el FLATTEN no se ejecuta; el RPA lo comprueba antes de activar la estrategia y, si está apagado, se detiene.

**Una sola mano sobre NT8.** Un candado del sistema operativo cubre toda acción sobre NT8 y ATI, y es común a `recovery`, scheduler, watchdog y `/flatten`.
- `recovery` y las tareas de §2 que tocan NT8 corren en procesos separados del watchdog. `recovery` lo toma en el paso 2 y lo suelta al terminar; una segunda recuperación lo informa y termina, y las tareas de §2 esperan.
- `/flatten`, `/off` y el FLATTEN del watchdog por §4 tienen prioridad: quien tenga el candado lo cede en 10 s como máximo y queda anotado "no activar". Con NT8 cerrado o sin órdenes conectadas no se escribe el OIF: la recuperación sigue hasta el paso 6, que ordena la cuenta, y René recibe el aviso.
- Mientras `recovery` avanza y no hay latido vigente, el watchdog solo avisa; con latido vigente rige §4. Todo dueño del candado deja una marca con PID, hora de inicio del proceso e identificador del arranque, y la renueva el bucle principal cada 10 s, también durante las esperas, nunca un hilo aparte. Con más de 60 s sin renovar, el watchdog (o `/flatten`) termina ese proceso, comprueba que terminó, toma el candado y aplica §4 y §4.1.
- Sin proceso `NinjaTrader.exe`, el watchdog solo avisa: no hay quien ejecute un OIF y podría ejecutarse al abrir.

**Estado en disco.** Avance, foto, intento de login, hora del último FLATTEN, día ET con FLATTEN o con activación fallida, activaciones, "no activar" con su motivo, `/off` y revisión pendiente van en una carpeta local del RPA, fuera del bus y del repo, con escritura atómica y validados al leer. El día con FLATTEN o con activación fallida impide activar también por §4.1 y por el acceso directo. "No activar" se anota siempre que la recuperación termina sin activar, también si la estrategia estaba apagada: la respetan §4.1 y la tarea de las 09:20, y lo levanta `/on`. En el paso 8, el acceso directo ignora uno anterior a su inicio y lo borra al terminar bien; uno anotado durante la misma corrida impide activar. Un archivo dañado, o ausente después de la instalación ⇒ no activa y avisa; nunca se supone que no había un `/off`.

**Avisos:** al empezar y al terminar, un evento (`component = rpa.recovery`; `RECOVERY_START`, `RECOVERY_DONE`, `RECOVERY_STOPPED` o `RECOVERY_SKIPPED`) y Telegram. Si el core no responde, el evento queda en una cola local y se reenvía idéntico. El motivo sale de una lista cerrada y, si difiere un parámetro, se informa solo su nombre: sin cuentas, rutas ni textos de la pantalla. El acceso directo muestra además cada paso en una ventana que queda abierta al final. Ante una falla de UI guarda una captura solo de la ventana afectada, **nunca** con la de inicio de sesión abierta; no se envía por Telegram.

## 5. Seguridad
- Credenciales en Windows Credential Manager (`keyring`/DPAPI). Token de `POST /api/events`: credencial `superbot/core-api` (usuario `rpa`), creada por `superbot-core token init`; core y RPA con la misma cuenta de Windows (`docs/04` §4).
- Contraseña de NT8: credencial `superbot/ninjatrader`, que carga René en la PC. Antes de escribirla, el RPA comprueba la ruta y la firma digital del proceso dueño de la ventana, y que el control sea un campo de contraseña. La escribe directo en ese control (UI Automation `ValuePattern`), nunca simulando teclas; si no se puede, se detiene. No pasa por el portapapeles, la línea de comandos, los logs, las capturas ni el acceso directo.
- Inicio de sesión automático de Windows: la contraseña va cifrada como secreto de LSA (Sysinternals Autologon), nunca como valor `DefaultPassword` del registro. Un administrador puede recuperarla: antes de F4 requiere una cuenta local sin privilegios de administrador y con una contraseña que no se use en otro lado. Quien llegue a la consola de la VM encuentra la sesión abierta: el acceso al host y al visor remoto se protege como el de la VM, y sus discos, checkpoints y copias se guardan cifrados.
- Código, tarea y acceso directo del RPA: en una carpeta de solo lectura para el usuario que lo corre, con rutas absolutas. La carpeta de estado (§4.2) lleva la misma ACL que `bus/`.
- Telegram: whitelist de `chat_id` + PIN para comandos destructivos.
- **Hasta F4 (solo simulación):** NT8, core y RPA corren con la cuenta de Windows actual, que es administradora y tiene UAC desactivado (elegido por René, 24/12/2026). Todo lo que corre en esa sesión es administrador: las carpetas de solo lectura de este apartado y de §4.2 evitan cambios por error, no los de un programa malicioso. Antes de operar en vivo pasan a una cuenta local sin privilegios de administrador (`docs/05`).
- Servicios con usuario sin privilegios; `bus/` con ACL solo para ese usuario.
- Remoto por Tailscale; nunca RDP expuesto.

## 6. Infraestructura
| | PC propia + UPS + 4G | VPS Windows Chicago |
|---|---|---|
| Costo | Existente | ~$30–50/mes (15–25% de la meta) |
| Riesgo | Cortes | Bajo |
| Latencia | ~150 ms (irrelevante en 5 min) | ~1 ms |

Simulación y primer tramo vivo en PC propia; migrar si el watchdog registra caídas.

## 7. Pendiente de verificar
- Vivo: NinjaTrader Brokerage con la conexión nativa de NT8 (elegido por René, 22/12/2026). Confirmar con su soporte y en la cuenta real qué pasa con el stop y el OCO, que según la ayuda de NT8 se simula en la PC (`docs/adr/0011`, prueba 9).
- Si NT8 restaura estrategias habilitadas al abrir el workspace (si no ⇒ `nt_control.py` por UI).
- Recuperación tras un apagado (§4.2): lista de mediciones en `docs/adr/0015`.
- Sintaxis exacta OIF y ruta `Documents\NinjaTrader 8\incoming`.
