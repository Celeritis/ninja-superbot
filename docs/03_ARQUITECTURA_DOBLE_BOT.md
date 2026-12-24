# 03 · Arquitectura del doble bot — v0.11

> **Cambios v0.11:** el RPA recupera NT8 tras un apagado inesperado de Windows, o a pedido con un acceso directo (§4.2). La estrategia queda siempre activa y se la frena con un bloqueo (§4.3); `day_config` se genera siempre (§4.4); un trade sin salida conocida se revisa con un manual (§4.5). El RPA corre al iniciar sesión, no como servicio. Sin cambio de contrato del bus. **Pendiente de implementar.** Ver `docs/adr/0015`.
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
| 08:00 | Pre-market: NT8 arriba/login, conexión, datos, saldo, roll, noticias ⇒ `day_config.json` (§4.4) |
| 09:20 | Estrategia habilitada + heartbeat vivo (si no, habilitar por UI con las condiciones de §4.1 punto 3, salvo la de `gave_up_ts`) |
| Mientras corra el RPA | Watchdog cada 15 s |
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
- `day_state.json`: lo escribe solo el core (`docs/04` §2) y lo leen NT (`docs/02` §1) y el RPA, solo para decidir si activa o bloquea (§4.1, §4.2). `complete = false` ⇒ NT no opera.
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
4. Telegram: `/status`, `/lock`, y con PIN `/flatten`, `/off` y `/on`. `/lock` y `/off` hacen lo mismo: bloquean y dejan la estrategia activa (§4.3). `/flatten` envía el OIF de inmediato, anota el motivo "Hubo FLATTEN" y escribe el bloqueo al ver la cuenta plana, o a los 120 s: antes, la salida de la estrategia y el OIF competirían. Su hora cuenta para los 120 s de separación de los automáticos.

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
- No se superó el tope de 3 activaciones por día ET.
- Si el último heartbeat tenía `LOCKED` con motivo distinto de `MANUAL_LOCK` y ese bloqueo sigue vigente (`docs/02` §7), `day_state.json` es posterior y trae un `lock_reason` igual o más grave. Si no, espera al core y avisa: al activarse, la estrategia pisa ese heartbeat y el bloqueo se perdería. Con `EQUITY_FLOOR` sin `risk ack` no se reactiva: avisa.
- No hay una marca "no activar" y no se da ningún caso de "Cuándo no se activa" (§4.2). Rige para toda activación, también la de las 09:20: comprueba además ATI, el modo de simulación y el reloj.

Se reactiva **bloqueada** (§4.3), y no se deja apagada, si hizo falta FLATTEN en el punto 2, si es el segundo `Panic` del día ET entre 09:30 y `LastEntryET` (cada arranque pone en cero el conteo de cortes de `docs/02` §7.1), o si René la bloqueó o hay una operación por revisar.

Para habilitar, lee la casilla y exige una sola fila `OrbVwapMes`, con la cuenta, el instrumento y todos los parámetros aprobados para esa versión (§4.2, paso 7) y deshabilitada; si no, no toca nada y avisa. Desde el pedido no envía FLATTEN durante 60 s: el cierre de una posición que aparezca es de la estrategia (`docs/02` §7). Si el heartbeat vuelve, rige §4. Si no vuelve, la deshabilita por UI si figura habilitada, lo confirma en la grilla, aplica el punto 2 y avisa. Si no logra confirmarlo, espera hasta 120 s desde el pedido, aplica el punto 2 y envía alerta crítica. En ambos casos no vuelve a habilitarla ese día. Las reactivaciones, los `Panic` y los motivos de bloqueo se guardan en disco: sobreviven a un reinicio del RPA.

**Watchdog:** con `link.json` vigente (60 s o menos), el punto 2 **reemplaza** al FLATTEN de §4 por heartbeat, también si la estrategia se colgó sin `Panic`: nunca corren los dos. Con `orders_connected = false`, un heartbeat detenido solo avisa, porque un FLATTEN no llegaría al bróker. Si `link.json` falta, es inválido, tiene otro major o más de 60 s, rige §4 y no se reactiva. Entre dos FLATTEN automáticos, de §4 o del punto 2, pasan al menos 120 s; la hora del último se guarda en disco.

**Trade interrumpido:** durante el corte solo lo protege el stop que esté en el bróker. No se retoma; queda sin cierre registrado, bloquea el día (`unresolved_today`) y cuenta como −1R. Mientras no tenga un resultado registrado, la estrategia queda activa pero bloqueada hasta que René lo revise (§4.5), porque la pérdida real puede ser mayor a ese −1R.

### 4.2 Arranque tras un apagado inesperado
Módulo `recovery` del RPA. Recupera NT8 cuando Windows vuelve de un corte de energía, a cualquier hora. No es un servicio: corre en la sesión de escritorio, porque un proceso sin escritorio no puede manejar las ventanas de NT8.

**Cuándo actúa**

| Origen | Condición | Espera |
|---|---|---|
| Automático | El arranque actual de Windows siguió a un apagado inesperado, o hay una recuperación pendiente | 2 min desde el inicio de sesión y, después, internet (paso 0) |
| Acceso directo en el escritorio | Siempre: es una orden de René. Es la forma de arrancar el RPA tras un inicio normal | Solo internet (paso 0) |
| Automático con inicio normal | — | El RPA deja un evento y termina. El apagado ordenado también lo hace René |

En los dos primeros casos la estrategia termina **activa**, sin importar si lo estaba antes, y el scheduler y el watchdog quedan corriendo. Solo queda sin activar en los casos de "Cuándo no se activa".

- **Lanzamiento:** tarea de Task Scheduler "al iniciar sesión" del usuario que opera NT8, solo con la sesión abierta y sin configuración especial de privilegios. La espera de 2 min la hace el RPA, no la tarea: así el corte queda anotado en disco desde el primer segundo.
- **Apagado inesperado:** en el registro `System`, después del último evento 12 de `Kernel-General` (inicio del sistema), hay un 41 de `Kernel-Power`. Se compara por orden de registro, no por hora. El 6008 de `EventLog` no decide, porque puede quedar registrado antes que el 12 de su propio arranque: solo aporta la hora del corte, tomada del que tenga hora posterior a la de ese evento 12. No distingue un corte de luz de un cuelgue o de un apagado forzado de la VM: los tres cuentan. Si no puede leer el registro, avisa y no actúa.
- **Una vez por arranque:** cerrar y volver a abrir la sesión no repite una recuperación terminada.
- **Foto del corte:** con cualquier origen, antes de tocar el core o NT8 guarda copia de `heartbeat.json` y `day_state.json`, y anota las señales tomadas sin trade del día ET de ese heartbeat, buscadas en `bus/` y `bus/archive/`. Un segundo corte no pisa la foto de una recuperación pendiente. Es una lectura: valida contra `bus_schema/`, nunca mueve lotes, y repite la búsqueda si uno cambia de carpeta. Un heartbeat o un lote ausente, truncado o inválido no prueba que no hubiera bloqueo ni trade: la estrategia se activa bloqueada con el motivo "foto incompleta".
- **Recuperación pendiente:** el avance se guarda en disco. Si otro corte, un reinicio (también normal) o la caída del RPA la interrumpe, se retoma en el arranque siguiente. Una recuperación detenida con aviso está terminada, no pendiente.

**Pasos.** Antes del primero, y sin tomar el candado: si NT8 ya estaba abierto y con latido vigente, no cambia nada en NT8; aplica los motivos de bloqueo que correspondan (§4.3), informa lo que publica el heartbeat y termina. Si quedaba el motivo "recuperación en curso", hace todas las comprobaciones de los pasos 6 a 8 sin tocar NT8: si dan bien, lo quita; si no, queda y avisa. En los demás casos escribe primero el bloqueo con el motivo "recuperación en curso", por si NT8 abre con la estrategia habilitada; se quita al terminar bien el paso 8. Cada paso se comprueba antes de seguir y tiene un plazo máximo, salvo las esperas sin tope indicadas.
0. **Internet, obligatorio:** ningún otro paso empieza hasta que esta prueba dé bien, tampoco con el acceso directo ni al retomar una recuperación pendiente.
   - Prueba: resolver por DNS y abrir una conexión HTTPS con certificado válido contra dos destinos independientes, definidos en la configuración, con 10 s de plazo cada uno. Alcanza con que responda uno. No envía datos del bot ni de la cuenta. Un ping o el estado de la placa de red no cuentan.
   - Si falla, espera 90 s y repite la misma prueba, sin tope de intentos. Cada intento queda en el log local y en la ventana del acceso directo; sin internet no puede salir ningún aviso. Al recuperarse, el aviso de inicio informa cuánto esperó.
   - Solo prueba la salida a internet. Que NinjaTrader responda se comprueba en los pasos 3 y 5.
1. **Base:** reloj con 2 s de desfase como máximo, PostgreSQL en marcha y un solo proceso del core, que arranca si falta. Si en 10 min algo de esto falla, avisa y sigue: la estrategia se activa igual y no opera hasta recibir `day_state.json` (`docs/02` §1). Con más de 2 s de desfase del reloj se activa bloqueada, hasta que se corrija. También comprueba el `day_config` de hoy (§4.4), sin frenar los pasos siguientes.
2. **NT8:** retira los OIF viejos de `incoming` y abre una sola instancia. Con dos procesos, o uno que no responde, se detiene; nunca mata NT8.
3. **Inicio de sesión:** un intento por apertura de NT8, anotado en disco antes de escribir la contraseña; si uno falla o un corte lo deja sin resultado, no se repite solo. Reglas de la contraseña en §5.
   - **MFA:** se usa solo al operar en vivo con dinero real. Si NT8 pide un código, el RPA hace una pausa y avisa por Telegram, de nuevo a los 10 min y después cada 30. René lo escribe en la ventana de NT8; al entrar, el RPA continúa. El código no se manda por Telegram y su clave no se guarda en la VM.
   - Mientras espera no hay conexión: una posición abierta se controla desde la cuenta del bróker, y el aviso lo dice.
   - Ante cualquier otro pedido de la ventana, se detiene.
4. **Modo:** elige el trading simulado, tilda el modo de simulación global y lo vuelve a leer. No elige trading en vivo: habilitarlo es una decisión de F4. Antes de conectar lee la grilla: si alguna estrategia aparece habilitada, la deshabilita y lo confirma; si no puede confirmarlo, no conecta, deja anotado "no activar" y se detiene.
5. **Conexión:** termina con `orders_connected = true`. La pide solo con `link.json` vigente, `status = LOST`, sin órdenes conectadas y sin que NT8 esté conectando; repite cada 60 s sin tope y avisa a los 10 min. Con `GAVE_UP` o `RECONNECTING` espera a `SuperBotLink`; con `SESSION_EXPIRED` se detiene.
6. **Cuenta:** con `orders_connected = true` durante 30 s aplica el punto 2 de §4.1, aunque falten precios. `instrument` se compara con el de la configuración del RPA y, si hay `day_config` de hoy, también con ese. Si hizo falta FLATTEN, ese día ET la estrategia queda activa pero bloqueada. Si la cuenta no se puede leer o no queda plana, no se activa.
7. **Fila de la estrategia:** exige una sola fila `OrbVwapMes`, deshabilitada, con la cuenta, el instrumento y **todos** los parámetros iguales a los aprobados para esa versión, que están en el archivo de parámetros aprobados. No corrige valores: si algo difiere, se detiene.
   - Si aparece habilitada sin pedido del RPA, también si ocurre después de conectar: la deshabilita, lo confirma en la grilla, espera a que se detenga el latido y repite los pasos 6 y 7. Si pasa otra vez, deja anotado "no activar" y se detiene con aviso.
   - **Sin ninguna fila, la recrea** por la ventana de NT8, con la cuenta plana, sin órdenes y un solo intento por recuperación. Carga los valores del archivo local de parámetros aprobados, con la casilla de activación sin tildar, y vuelve a leer la grilla y cada parámetro. Si algo difiere, la deja deshabilitada y se detiene con aviso. No escribe en `NinjaTrader.sqlite`: guarda también el historial de órdenes, y un error ahí puede dañarlo.
   - Los parámetros aprobados (cuenta, instrumento y valores) están en un archivo de solo lectura en la VM, fuera del repo, que solo cambia René. Se valida al leer: esquema cerrado, todos los parámetros y la versión instalada de la estrategia. Si falta, es inválido o trae un límite de riesgo más laxo que `docs/02` §9, no se recrea ni se activa, y avisa.
8. **Activar:** exige `status = CONNECTED` durante 30 s y las condiciones del punto 3 de §4.1, salvo la de `gave_up_ts`; el tope de 3 activaciones por día ET incluye estas. Antes consulta las operaciones por revisar (§4.5). Si hay algún motivo de bloqueo, lo escribe antes de activar (§4.3). Habilita y comprueba con el procedimiento de §4.1. Termina con un latido posterior al pedido, de menos de 60 s y `connected = true`, y con `state = LOCKED` si correspondía bloquear.

**Cuándo no se activa.** Solo si falla una comprobación:
- La cuenta no es la configurada, no se puede leer o no queda plana; o ATI está apagado, porque sin él no hay cierre de emergencia.
- Hay más de una fila, o la recreada no coincide.
- Un parámetro difiere del aprobado.
- NT8 no abre, no inicia sesión o no conecta; o ya hubo una activación fallida ese día, o 3 activaciones.
- `EQUITY_FLOOR` sin `risk ack`, o un bloqueo de riesgo que el core todavía no registró (§4.1).

Si René la deshabilita a mano en NT8, el RPA avisa y no la reactiva en el momento: vuelve a quedar activa en la tarea de las 09:20 o en la próxima recuperación. Para frenarla de forma estable se usa el bloqueo.

**Qué no cambia**
- El horario no limita la recuperación, pero sí las entradas: `LastEntryET`, los bloqueos y el cupo salen de `docs/02`. Activa no significa que opere.
- Un trade abierto al cortarse no se retoma: rige "Trade interrumpido" de §4.1. Cuenta como tal si en la foto del corte hay `position ≠ 0`, `state = IN_POSITION` o una señal tomada sin trade, o si `day_state.json` trae `unresolved_today > 0` en el bloque de la cuenta configurada, aunque la cuenta vuelva plana. No rige si NT8 ya estaba abierto con latido vigente: ahí decide solo la consulta de §4.5.
- El acceso directo no saltea ninguna comprobación ni levanta un bloqueo: activa la estrategia bloqueada e informa el motivo.

**Controles permitidos.** El RPA actúa solo sobre una lista cerrada de `AutomationId` dentro de `ControlCenter`, de la ventana de inicio de sesión y, solo para recrear la fila, de la ventana de alta de estrategias. La lista (ventana, `AutomationId`, tipo y acción) está en el repo y se cambia por PR. Antes de cada acción comprueba que la ventana sea del `NinjaTrader.exe` verificado (§5) y que haya una sola coincidencia. Usa patrones de UI Automation, nunca mouse, teclas ni coordenadas, y no incluye controles que envíen, cierren o cancelen órdenes. Si el idioma de NT8 no es el ensayado, se detiene. Nunca busca un control por su texto: los gráficos tienen botones que envían órdenes y su "Cerrar" se llama igual que el de la ventana.

**Requisito:** ATI activado en NT8. Desactivado, el FLATTEN no se ejecuta; el RPA lo comprueba antes de activar la estrategia y, si está apagado, se detiene.

**Una sola mano sobre NT8.** Un candado del sistema operativo cubre toda acción sobre NT8 y ATI, y es común a `recovery`, scheduler, watchdog y `/flatten`.
- `recovery` y las tareas de §2 que tocan NT8 corren en procesos separados del watchdog. `recovery` lo toma en el paso 2 y lo suelta al terminar; una segunda recuperación lo informa y termina, y las tareas de §2 esperan.
- `/flatten` y el FLATTEN del watchdog por §4 tienen prioridad: quien tenga el candado lo cede en 10 s como máximo, y la recuperación sigue después desde el paso 6. `/lock` y `/off` no lo necesitan: solo escriben el bloqueo. Con NT8 cerrado o sin órdenes conectadas no se escribe el OIF: la recuperación sigue hasta el paso 6, que ordena la cuenta, y René recibe el aviso.
- Mientras `recovery` avanza y no hay latido vigente, el watchdog solo avisa; con latido vigente rige §4. Todo dueño del candado deja una marca con PID, hora de inicio del proceso e identificador del arranque, y la renueva el bucle principal cada 10 s, también durante las esperas, nunca un hilo aparte. Con más de 60 s sin renovar, el watchdog (o `/flatten`) termina ese proceso, comprueba que terminó, toma el candado y aplica §4 y §4.1.
- Sin proceso `NinjaTrader.exe`, el watchdog solo avisa: no hay quien ejecute un OIF y podría ejecutarse al abrir.

**Estado en disco.** Avance, foto, intento de login, hora del pedido de activación, hora del último FLATTEN, activación fallida, activaciones, "no activar" con su motivo y los motivos de bloqueo van en una carpeta local del RPA, fuera del bus y del repo, con escritura atómica y validados al leer. "No activar" se anota cuando la recuperación se detiene por una falla; la respetan §4.1 y la tarea de las 09:20. Lo levantan `/on` o un acceso directo posterior que termine bien, y las comprobaciones se repiten igual. Un archivo dañado, o ausente después de la instalación ⇒ la estrategia se activa bloqueada y avisa: nunca se supone que no había un bloqueo. Como tampoco se conocen las activaciones del día, cuenta como la última permitida.

**Avisos:** al empezar y al terminar, un evento (`component = rpa.recovery`; `RECOVERY_START`, `RECOVERY_DONE`, `RECOVERY_STOPPED` o `RECOVERY_SKIPPED`) y Telegram. Si el core no responde, el evento queda en una cola local y se reenvía idéntico. El motivo sale de una lista cerrada y, si difiere un parámetro, se informa solo su nombre: sin cuentas, rutas ni textos de la pantalla. El acceso directo muestra además cada paso en una ventana que queda abierta al final. Ante una falla de UI guarda una captura solo de la ventana afectada, **nunca** con la de inicio de sesión o de MFA abierta; no se envía por Telegram y se borra a los 14 días.

### 4.3 Estrategia siempre activa, con bloqueo
La estrategia está activa todo el tiempo. Para que no opere se la bloquea con `control.json` (`LOCK`): cierra lo que tenga abierto, no toma entradas y sigue informando su estado. El contrato no cambia.

| Motivo | Lo pone | Se levanta |
|---|---|---|
| René | `/lock` o `/off` | `/on` |
| Operación por revisar | Una señal tomada sin trade ni resultado (§4.5) | Cuando el core deja de listarla, por la revisión o porque llegó su trade, desde el día ET siguiente |
| Hubo FLATTEN (automático o `/flatten`), o segundo `Panic` del día | RPA | Solo, el día ET siguiente |
| `day_config` pasó a `NO_TRADE` después de las 09:30 ET, cuando la estrategia ya pudo leer otro | RPA | Solo, el día ET siguiente |
| Recuperación en curso | RPA, antes del paso 1 de §4.2 | Solo, al terminar bien; si se detiene, queda |
| No se pudo consultar si hay operaciones por revisar | RPA | Solo, cuando el core responde que no hay |
| Reloj desfasado | RPA | Solo, al corregirse |
| Estado en disco dañado, o foto del corte incompleta | RPA | `/on`, después de que René revise |

- Los motivos se guardan en disco **antes** de escribir el bloqueo. El RPA manda `RESUME` solo cuando no queda ninguno. `/on` quita el de René y los de estado dañado o foto incompleta; ninguno de los otros.
- Un segundo candado, corto y propio de los motivos y de `control.json`, cubre leerlos, modificarlos, decidir y escribir. Lo toman todos, también `/lock`, `/off` y `/on`, y no depende del de NT8: así un `RESUME` no puede pisar un `LOCK` recién puesto. Las consultas al core se hacen antes de tomarlo. Quien no lo obtiene en 5 s termina el proceso que lo tiene, lo comprueba, lo toma y avisa: `/lock` tiene que funcionar siempre.
- Toda escritura de `control.json`, también una reposición, lleva `nonce` e `issued_ts` nuevos. La estrategia ignora un `nonce` ya visto: repetir el archivo viejo no bloquearía.
- `LOCK` se escribe antes de activar la estrategia, que lo lee en su primer ciclo y antes de poder enviar una entrada. El RPA comprueba `state = LOCKED` en los 30 s que siguen al primer latido posterior al pedido; el motivo publicado puede ser uno más grave. Si no lo ve, la deshabilita, envía alerta crítica y aplica el punto 2 de §4.1, sin FLATTEN antes de los 60 s desde el pedido.
- Mientras haya un motivo, el RPA comprueba en cada vuelta del watchdog que `control.json` siga en `LOCK` y que el heartbeat informe `LOCKED`. Si a los 30 s no es así, lo reescribe y avisa. La única excepción es tras un FLATTEN, automático o de `/flatten`: el motivo se anota antes del OIF, y `LOCK` se escribe al ver la cuenta plana o a los 120 s, para que no salgan dos cierres a la vez. Si la estrategia está detenida, se escribe antes de reactivarla. Si el RPA no está corriendo, el bloqueo se mantiene.
- `RESUME` no levanta ningún bloqueo de RiskGuard.

### 4.4 `day_config` del día
Se genera **siempre**, para cada día de sesión: en la tarea de las 08:00 ET y en toda recuperación si falta el de hoy.
1. **Archivo de hoy válido:** se usa, salvo que el registro diga `NO_TRADE`, y se reenvía al core si este no lo confirmó. También vale uno cargado a mano.
2. **Sin archivo, con registro:** se reconstruye con el que guardó el core en PostgreSQL (`GET /api/day-config`, `docs/04` §4), después de validarlo contra su esquema, la fecha y el instrumento aprobado.
3. **Sin archivo ni registro:** se genera con los límites e instrumento del archivo de parámetros aprobados y el calendario de noticias del día. Se escribe en el bus y se envía con `POST /api/events` (`DAY_CONFIG`). Si el core no responde, el envío queda en cola; si ese día se genera otro, el anterior se descarta de la cola.

- **Sin calendario de noticias para ese día, no se opera.** Se reintenta hasta las 09:20 ET; a esa hora, o de inmediato si ya pasó, se escribe con `mode = NO_TRADE` y se avisa. Tener calendario y ningún evento no es lo mismo que no tener calendario.
- Sin respuesta del core no se puede saber si había registro ni leer el calendario: cuenta como "sin calendario".
- Un `NO_TRADE` de hoy no se reemplaza por `TRADE`. Si el archivo y el registro difieren, gana `NO_TRADE`. Si difieren en `instrument`, se escribe uno `NO_TRADE` con el instrumento registrado: dos contratos en el mismo día hacen que el core rechace las señales. Si difieren en otra cosa, vale el archivo. En todos los casos se avisa.
- Un cambio a `NO_TRADE` después de las 09:30 ET también bloquea la estrategia por ese día, porque no vuelve a leer el archivo (§4.3).
- Un archivo dañado se reemplaza antes de activar la estrategia. Si ella ya lo leyó, el día queda sin operar (`docs/02` §1).

### 4.5 Revisión de una operación sin salida conocida
Tras un corte, si falta el resultado de un trade, la estrategia queda activa y bloqueada. René recibe este manual por Telegram, y el mismo texto queda en el escritorio de la VM:

> **BOT BLOQUEADO: falta el resultado de una operación**
> Compra de 1 MES a [precio], [fecha y hora]. Stop [precio], objetivo [precio].
> 1. **Comprobá que no haya nada abierto.** Entrá a tu cuenta en el bróker, sin usar la VM. Si hay una posición, cerrala; si quedó una orden pendiente, cancelala.
> 2. **Buscá la salida.** En el historial de ejecuciones de esa fecha, anotá precio, hora y comisión de la venta.
> 3. **Cargá el resultado.** En la VM, abrí "Revisar operación" en el escritorio e ingresá esos tres datos.
> 4. **Confirmá.** Se muestra la ganancia o pérdida calculada. Si coincide con el bróker, aceptá.
> 5. **Esperá el aviso "Bot desbloqueado"** por Telegram.
>
> **Si no encontrás la salida o los números no coinciden, no lo desbloquees** y consultá al bróker.

- El texto se adapta a una venta (la salida es una compra) y a simulación (los pasos 1 y 2 se hacen en NT8, porque Sim101 no está en el bróker). Un dato que no se conoce figura como "no disponible". No lleva número de cuenta.
- **"Revisar operación"** es un segundo acceso directo. Muestra la lista de operaciones por revisar que da el core. Valida precio (múltiplo de 0,25), hora (posterior a la entrada y no futura) y comisión (≥ 0), muestra el resultado y pide confirmar. Quien lo guarda es el core, único que escribe en la base (`docs/04` §2). No toca NT8 ni envía órdenes. Con varias operaciones pendientes, van de a una.
- Al guardarlo se recalculan los límites diario y semanal: el resultado cargado reemplaza al −1R supuesto. Si alguno quedó superado, el bot sigue bloqueado por ese límite y el aviso lo dice.
- Aunque se complete el mismo día, vuelve a operar recién el día ET siguiente. El aviso "Bot desbloqueado" informa esa fecha.
- **Qué está por revisar** lo dice el core: toda señal tomada sin trade ni resultado, de cualquier fecha, en `sim` o `live`. El RPA lo consulta al arrancar por cualquier vía, también con NT8 ya abierto, en la tarea de las 09:20, antes de activar y antes de cada `RESUME`. Así no se pierde si René abrió NT8 a mano después del corte. No cuentan la señal de la posición abierta o de una entrada recién enviada, ni las que tengan lotes `signals_*` o `trades_*` pendientes en el bus: se vuelve a consultar al terminar la ingesta, y hasta entonces no se manda `RESUME`.
- Si el core no responde o rechaza los datos, sigue bloqueado.

## 5. Seguridad
- Credenciales en Windows Credential Manager (`keyring`/DPAPI). Token de `POST /api/events`: credencial `superbot/core-api` (usuario `rpa`), creada por `superbot-core token init`; core y RPA con la misma cuenta de Windows (`docs/04` §4).
- Contraseña de NT8: credencial `superbot/ninjatrader`, que carga René en la PC. Antes de escribirla, el RPA comprueba la ruta y la firma digital, válida y del editor de NinjaTrader, del proceso dueño de la ventana, y que el control sea un campo de contraseña. La escribe directo en ese control (UI Automation `ValuePattern`), nunca simulando teclas; si no se puede, se detiene. No pasa por el portapapeles, la línea de comandos, los logs, las capturas ni el acceso directo.
- Inicio de sesión automático de Windows: la contraseña va cifrada como secreto de LSA (Sysinternals Autologon), nunca como valor `DefaultPassword` del registro. Un administrador puede recuperarla. Quien llegue a la consola de la VM encuentra la sesión abierta: el acceso al host y al visor remoto se protege como el de la VM, y sus discos, checkpoints y copias se guardan cifrados.
- Código, tarea y acceso directo del RPA: en una carpeta de solo lectura, con rutas absolutas. La carpeta de estado (§4.2) lleva la misma ACL que `bus/`.
- Telegram: whitelist de `chat_id` y de remitente, solo chat privado. `/flatten`, `/off` y `/on` piden PIN; `/lock` no, porque solo reduce riesgo. El PIN está en Credential Manager, no se registra y el mensaje que lo trae se borra. Con 5 fallos no se aceptan comandos con PIN por 15 min, y avisa. Un comando de más de 60 s se descarta con aviso, salvo `/lock`: tras un corte, Telegram entrega los atrasados.
- **Cuenta de Windows:** NT8, core y RPA corren con la misma, la actual, que es administradora y tiene UAC desactivado, en simulación y en vivo (decidido por René, `docs/adr/0015`). Las carpetas de solo lectura de este apartado y de §4.2 evitan cambios por error, no los de un programa malicioso.
- **MFA de NinjaTrader:** solo al operar en vivo con dinero real (decidido por René). El código lo ingresa René; la clave que lo genera no se guarda en la VM (§4.2, paso 3).
- `bus/` con ACL solo para la cuenta que opera.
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
- MFA: confirmar con el soporte de NinjaTrader si se pide en cada inicio de NT8 o si admite un equipo de confianza.
- Sintaxis exacta OIF y ruta `Documents\NinjaTrader 8\incoming`.
