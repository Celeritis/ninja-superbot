# 03 · Arquitectura del doble bot — v0.2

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
| `control.json` | RPA → NT | `cmd: LOCK\|RESUME, issued_ts, nonce` |
| `heartbeat.json` | NT → RPA (10 s) | `ts, state, position, avg_px, daily_pnl, connected, strategy_version` |
| `trades.csv` | NT → core | `trade_uuid, signal_id, side, entry_ts, entry_px, exit_ts, exit_px, stop_px, target_px, r_pts, mae, mfe, slippage_ticks, fees, exit_reason, run_mode, strategy_version` |
| `signals.csv` | NT → core | `signal_id, ts, direction, taken, reject_reason, filters_json` |
| `bars_1m.csv` | NT → core | `instrument, ts, o, h, l, c, v` |

Los JSON Schemas viven en `/bus_schema` y son la fuente de verdad.

## 4. Kill switch (4 capas)
1. RiskGuard dentro de la estrategia.
2. Watchdog: heartbeat > 60 s, posición fuera de horario, posición ≠ esperada, desconexión.
3. ATI de NT8: OIF `FLATTENEVERYTHING` (activar ATI en Options) — funciona aunque la estrategia esté colgada.
4. Telegram: `/status`, `/lock`, `/flatten` (con PIN).

## 5. Seguridad
- Credenciales en Windows Credential Manager (`keyring`/DPAPI).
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
- Si NT8 restaura estrategias habilitadas al abrir el workspace (si no ⇒ `nt_control.py` por UI).
- Sintaxis exacta OIF y ruta `Documents\NinjaTrader 8\incoming`.
