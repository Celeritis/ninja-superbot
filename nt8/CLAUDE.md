# nt8/ — Bot de trading (NinjaScript C#)

Skill obligatoria: `.claude/skills/ninjascript-dev/SKILL.md`. Spec: `docs/02_ESTRATEGIA_ORB_VWAP.md`.

## Estructura
```
nt8/
├─ Strategies/
│  ├─ OrbVwapMes.cs            # Strategy delgada: orquesta módulos (depende de NT8)
│  └─ Modules/
│     ├─ SessionFilter.cs      # puro
│     ├─ SignalORB.cs          # puro
│     ├─ VwapCalc.cs           # puro
│     ├─ RiskGuard.cs          # puro (lógica de límites)
│     ├─ NewsBlock.cs          # puro (parseo/evaluación de ventanas ET)
│     ├─ BusIO.cs              # puro (System.IO, escritura atómica)
│     ├─ BusRows.cs            # puro (filas del bus validadas con TryCreate)
│     ├─ BusJson.cs            # puro (parser JSON estricto, sin DLL)
│     ├─ DayConfigReader.cs    # puro (day_config fail-closed, ADR 0006/0008)
│     ├─ ControlReader.cs      # puro (control.json, anti-replay de nonce)
│     ├─ OrderManager.cs       # depende de NT8
│     └─ BarRecorder.cs        # depende de NT8
└─ tests/
   └─ SuperBot.Tests.csproj    # xUnit, net48, LangVersion 7.3; vincula los .cs puros
```

## Reglas del componente
- **Puro** = sin `using NinjaTrader.*`, recibe primitivos/DTOs y devuelve decisiones. Toda la lógica de la spec vive en módulos puros.
- Sintaxis **C# 7.3** (lo que compila NT8). El proyecto de tests lo fuerza.
- Namespace: `NinjaTrader.NinjaScript.Strategies.SuperBot`.
- Tiempo: convertir siempre a ET con `TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time")`. Tests de cambio de horario de verano obligatorios.
- Sin look-ahead: OR y señales solo con barras cerradas.
- Parámetros de la spec §9 como `[NinjaScriptProperty]`. **Cambiar valores por defecto requiere aprobación.**

## Verificación
- CI / local (Windows): `dotnet test nt8/tests -c Release`.
- Compilación real y Playback: **solo en hilo local** en la PC con NT8:
  `powershell -ExecutionPolicy Bypass -File scripts/deploy-nt8.ps1`, luego NinjaScript Editor → F5, luego Playback.

## Antes de pedir merge
Subagente `risk-reviewer` sobre el diff + resumen de tests en el PR.
