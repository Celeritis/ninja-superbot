# 03 · Arquitectura del doble bot — v0.10

> **Cambios v0.10:** reconexión cuando NT8 deja de reintentar: el complemento `SuperBotLink` reconecta y el RPA reactiva la estrategia (§4.1). Contrato v1.4.0: `link.json` (NT → RPA). El complemento está en `nt8/AddOns`; la parte del RPA, **pendiente de implementar** (F1b). Ver `docs/adr/0014`.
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
│ BOT 2: RPA / ORQUESTADOR (Python, servicio)       │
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

Arranque: tarea "al iniciar el sistema" (Task Scheduler/NSSM). Sin suspensión, UPS, 4G de respaldo.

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
- `day_state.json`: lo escribe solo el core (`docs/04` §2) y lo leen NT (`docs/02` §1) y el RPA, solo para decidir si reactiva (§4.1). `complete = false` ⇒ NT no opera.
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
- Una conexión o desconexión manual durante los reintentos termina el ciclo hasta el próximo `Panic`. Excepción: NT8 no distingue quién inició una conexión, así que la que empieza dentro de los 30 s de un intento propio, o de su última señal de conexión, se toma como de ese intento.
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
  - `attempts`: entero, intentos desde el `Panic` que abrió el ciclo; vuelve a 0 al quedar `CONNECTED`.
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

Para habilitar, lee la casilla y exige una sola fila `OrbVwapMes`, con la cuenta y el instrumento configurados y deshabilitada; si no, no toca nada y avisa. Desde el pedido no envía FLATTEN durante 60 s: el cierre de una posición que aparezca es de la estrategia (`docs/02` §7). Si el heartbeat vuelve, rige §4. Si no vuelve, la deshabilita por UI si figura habilitada, lo confirma en la grilla, aplica el punto 2 y avisa. Si no logra confirmarlo, espera hasta 120 s desde el pedido, aplica el punto 2 y envía alerta crítica. En ambos casos no vuelve a habilitarla ese día. Las reactivaciones, los `Panic`, el apagado manual y la revisión pendiente se guardan en disco: sobreviven a un reinicio del RPA.

**Watchdog:** con `link.json` vigente (60 s o menos), el punto 2 **reemplaza** al FLATTEN de §4 por heartbeat, también si la estrategia se colgó sin `Panic`: nunca corren los dos. Con `orders_connected = false`, un heartbeat detenido solo avisa, porque un FLATTEN no llegaría al bróker. Si `link.json` falta, es inválido, tiene otro major o más de 60 s, rige §4 y no se reactiva. Entre dos FLATTEN automáticos, de §4 o del punto 2, pasan al menos 120 s; la hora del último se guarda en disco.

**Trade interrumpido:** durante el corte solo lo protege el stop que esté en el bróker. No se retoma; queda sin cierre registrado, bloquea el día (`unresolved_today`) y cuenta como −1R. Si no se conoce el precio de salida o la pérdida fue mayor a 1R, el RPA no vuelve a habilitar la estrategia hasta que René lo revise, porque la semana quedaría subestimada.

## 5. Seguridad
- Credenciales en Windows Credential Manager (`keyring`/DPAPI). Token de `POST /api/events`: credencial `superbot/core-api` (usuario `rpa`), creada por `superbot-core token init`; core y RPA con la misma cuenta de Windows (`docs/04` §4).
- Telegram: whitelist de `chat_id` + PIN para comandos destructivos.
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
- Sintaxis exacta OIF y ruta `Documents\NinjaTrader 8\incoming`.
