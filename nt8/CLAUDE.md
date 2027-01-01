# nt8/ — Bot de trading (NinjaScript C#)

Skill obligatoria: `.claude/skills/ninjascript-dev/SKILL.md`. Spec: `docs/02_ESTRATEGIA_ORB_VWAP.md`.

## Estructura
```
nt8/
├─ Strategies/
│  ├─ OrbVwapMes.cs            # Strategy delgada: series, ET/UTC, órdenes gestionadas, heartbeat (depende de NT8)
│  ├─ CarteraBase.cs            # base de la cartera (ADR 0017): backtest y demo en cuentas simuladas, registro
│  ├─ CarteraCuenta.cs          # cuentas simuladas de la cartera y su límite de caída común
│  ├─ CarteraRuptura.cs, CarteraRuidoDia.cs, CarteraCaidas.cs  # partes 1, 2 y 3
│  └─ Modules/
│     ├─ OrbEngine.cs          # puro (máquina de estados §8: eventos ⇒ comandos + filas del bus)
│     ├─ SessionFilter.cs      # puro
│     ├─ SignalORB.cs          # puro (OpeningRange, bracket en ticks, regla de entrada y orden de rechazo)
│     ├─ VwapCalc.cs           # puro (VWAP 1m anclado 09:30 ET + pendiente 3×5m)
│     ├─ PreMarketLevels.cs    # puro (PDH/PDL/PDC, ONH/ONL, espacio al próximo nivel)
│     ├─ TradeManager.cs       # puro (break-even, time stop, MAE/MFE, slippage)
│     ├─ RiskGuard.cs          # puro (lógica de límites)
│     ├─ LinkGuard.cs          # puro (estado del enlace, docs/02 §7.1)
│     ├─ AccountReconciler.cs  # puro (tabla motor/cuenta al volver de un corte)
│     ├─ LinkRecovery.cs       # puro (une enlace, cuenta, velas y cierre seguro con el motor; ciclo de 1 s)
│     ├─ BarRecovery.cs        # puro (velas del corte: completas, sin look-ahead, 5m desde 1m)
│     ├─ NewsBlock.cs          # puro (parseo/evaluación de ventanas ET)
│     ├─ BusIO.cs              # puro (System.IO, escritura atómica)
│     ├─ BusRows.cs            # puro (filas del bus validadas con TryCreate)
│     ├─ BusJson.cs            # puro (parser JSON estricto, sin DLL)
│     ├─ DayConfigReader.cs    # puro (day_config fail-closed, ADR 0006/0008)
│     ├─ DayStateReader.cs     # puro (day_state.json: protocolo de lectura y schema, ADR 0010/0011)
│     ├─ SessionLookup.cs      # puro (horario de mercado en cualquier orden: SessionIterator de NT8 solo avanza)
│     ├─ SafeClose.cs          # puro (cierre seguro con presupuesto de 48 s; posición abierta al arrancar)
│     ├─ ControlReader.cs      # puro (control.json, anti-replay de nonce)
│     ├─ BreakoutEngine.cs, NoiseAreaEngine.cs, DipEngine.cs  # puros (reglas congeladas de la cartera)
│     ├─ PortfolioGuard.cs     # puro (límites 18%/23% de la cartera y día de cambio de contrato)
│     ├─ MarketCalendar.cs     # puro (ruedas de Nueva York y Tokio)
│     └─ (órdenes y grabación de velas viven en OrbVwapMes.cs; separar si crecen)
└─ tests/
   └─ SuperBot.Tests.csproj    # xUnit, net48, LangVersion 7.3; vincula los .cs puros
```

## Reglas del componente
- **Puro** = sin `using NinjaTrader.*`, recibe primitivos/DTOs y devuelve decisiones. Toda la lógica de la spec vive en módulos puros.
- Sintaxis **C# 7.3** (lo que compila NT8). El proyecto de tests lo fuerza.
- Namespace: `NinjaTrader.NinjaScript.Strategies.SuperBot`.
- Tiempo: convertir siempre a ET con `TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time")`. Tests de cambio de horario de verano obligatorios.
- Sim/vivo (`RequireDayState`): el día de sesión y los archivos del día van por reloj (`OrbEngine.OnClock`), no por velas. Backtest y Playback, por velas.
- Sim/vivo: `LinkRecovery` decide cuándo hay corte y cuándo se vuelve a operar; el motor solo recibe el resultado (`TradeLink`). En la Strategy, ningún evento de mercado entra al motor sin pasar antes por `BeforeMarketEvent`.
- Un motivo nuevo para no enviar entradas se agrega a `EntryImpediments`; no se duplica la condición en otro lado.
- Sin look-ahead: OR y señales solo con barras cerradas.
- Parámetros de la spec §9 como `[NinjaScriptProperty]`. **Cambiar valores por defecto requiere aprobación.**

## Verificación
- CI / local (Windows): `dotnet test nt8/tests -c Release`.
- Compilación real y Playback: **solo en hilo local** en la PC con NT8:
  `powershell -ExecutionPolicy Bypass -File scripts/deploy-nt8.ps1`, luego NinjaScript Editor → F5, luego Playback.

## Antes de pedir merge
Subagente `risk-reviewer` sobre el diff + resumen de tests en el PR.
