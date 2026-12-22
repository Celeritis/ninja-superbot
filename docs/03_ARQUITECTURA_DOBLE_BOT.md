# 03 · Arquitectura del doble bot — v0.9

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
| 09:20 | Estrategia habilitada + heartbeat vivo (si no, habilitar por UI) |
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
| `day_state.json` | core → NT | `ts, date_et, complete, incomplete_reason, lock_reason, sim{}, live{}, version`; cada bloque: `long_taken, short_taken, unresolved_today, winner, realized_pnl_usd, week_pnl_before_today_usd` |
| `control.json` | RPA → NT | `cmd: LOCK\|RESUME, issued_ts, nonce` |
| `heartbeat.json` | NT → RPA (10 s y cada cambio de `state`/`state_reason`) | `ts, state, position, avg_px, daily_pnl, connected, strategy_version, state_reason, state_detail` |
| `trades_<ts>.csv` | NT → core | `trade_uuid, signal_id, side, entry_ts, entry_px, exit_ts, exit_px, stop_px, target_px, r_pts, mae, mfe, slippage_ticks, fees, exit_reason, run_mode, strategy_version` |
| `signals_<ts>.csv` | NT → core | `signal_id, ts, direction, taken, reject_reason, filters_json, run_mode, strategy_version` |
| `bars_1m_<ts>.csv` | NT → core | `instrument, ts, o, h, l, c, v` |

Los JSON Schemas viven en `/bus_schema` y son la fuente de verdad (contrato **v1.3.0**; `api_event.schema.json` describe `POST /api/events`, `docs/04` §4). Convenciones clave:
- `ts` solo con sufijo `Z` y como máximo milisegundos (`2027-01-12T14:30:00.250Z`). `bars_1m.ts` = **inicio** de la vela (NT8 sella al cierre ⇒ el productor resta 1 min). `signals.ts` = cierre de la vela 5m de la señal.
- `instrument` = nombre NT8 (`MES 03-27`). `signal_id` y `trade_uuid` = UUID v4. `strategy_version` = semver.
- `day_config.version` = versión semver del contrato; NT rechaza un major distinto.
- `day_state.json`: lo escribe solo el core (`docs/04` §2) y lo lee solo NT (`docs/02` §1). `complete = false` ⇒ NT no opera.
- **Playback usa un `BusDirectory` propio**, distinto del de sim/vivo: sus filas llevan `run_mode = sim` y, en el bus real, se sumarían al cupo y a la semana. El core de sim/vivo no debe ingerir ese directorio.
- `state_reason`: null salvo `state ∈ {DONE, LOCKED}`; enum en `bus_schema/heartbeat.schema.json`. `state_detail`: texto ≤ 200 caracteres, o null (obligatorio null si `state_reason` es null).
- `daily_pnl` en USD neto, realizado + no realizado; `mae`/`mfe` en puntos.
- CSV: UTF-8 sin BOM, `,`, punto decimal, encabezado en el orden de la tabla, vacío = `null`; `filters_json` como JSON entre comillas.
- CSV NT → core en **lotes**: cada archivo es un lote cerrado `<mensaje>_<YYYYMMDDTHHMMSSfffZ>.csv` (UTC, p. ej. `trades_20270112T151437480Z.csv`) escrito con tmp → rename; el productor nunca anexa a un archivo ya renombrado. El nombre sin sufijo (`trades.csv`) se acepta como lote único. El core consume `^(trades|signals|bars_1m)(_[0-9TZ]+)?\.csv$`, ignora `*.tmp` y mueve cada lote a `bus/archive/AAAA-MM-DD/` tras el commit (docs/04 §2).

## 4. Kill switch (4 capas)
1. RiskGuard dentro de la estrategia. `control.json` (`LOCK`/`RESUME`) actúa sobre esta capa: un archivo inválido ⇒ `LOCK` (fail-safe, `MANUAL_LOCK`); `RESUME` solo levanta `MANUAL_LOCK`, nunca un `LOCKED` de RiskGuard o de conexión.
2. Watchdog: heartbeat > 60 s, posición fuera de horario, posición ≠ esperada, desconexión.
   - Heartbeat vivo con `connected = false`: **solo avisa**, de inmediato si además `position ≠ 0`. La recuperación es de la estrategia (`docs/02` §7.1); un FLATTEN simultáneo competiría con ella.
   - FLATTEN por ATI si el heartbeat supera 60 s, o si con `connected = true` hay `position ≠ 0` durante más de 120 s con la estrategia en `LOCKED` o pasadas las 15:50 ET. Los 120 s cuentan desde lo último que ocurra: el bloqueo, las 15:50 o la vuelta de `connected = true`. Son 120 s porque la estrategia puede tardar cerca de 80 s en agotar sus propios reintentos, y dos cierres a la vez pueden abrir una posición inversa.
   - `connected` = órdenes **y** precios `Connected` en NT8. No distingue cuál cayó, ni muestra la verificación o un feed mudo. Con `connected = false`, `position`, `avg_px` y `daily_pnl` pueden ser el último valor conocido. Si hay posición, René decide: cerrar desde la app del bróker o, si solo cayeron los datos, con `/flatten`.
   - `state = PRE_MARKET` a las 09:40 ET o después: avisa que la estrategia sigue esperando `day_config` o `day_state`.
   - **Vigía externo (F1b):** un servicio fuera de esta PC avisa cuando el SuperBot deja de reportar, porque sin internet Telegram tampoco sale. La señal no lleva datos de cuenta ni de operaciones. Servicio a elegir en F1b.
3. ATI de NT8: OIF `FLATTENEVERYTHING` (activar ATI en Options) — funciona aunque la estrategia esté colgada.
4. Telegram: `/status`, `/lock`, `/flatten` (con PIN).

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
