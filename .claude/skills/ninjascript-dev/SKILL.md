---
name: ninjascript-dev
description: Desarrollar la estrategia OrbVwapMes y sus módulos en NinjaScript C# para NinjaTrader 8 del proyecto Ninja SuperBot. Usar al escribir, revisar o depurar código C# de NT8.
---

# NinjaScript — reglas de desarrollo

## Estructura
- `nt8/Strategies/OrbVwapMes.cs` — clase `Strategy` delgada que orquesta.
- `nt8/Strategies/Modules/`: `SessionFilter`, `SignalORB`, `VwapCalc`, `OrderManager`, `RiskGuard`, `BusIO`, `BarRecorder`.
- Namespace: `NinjaTrader.NinjaScript.Strategies.SuperBot`.

## Módulos puros y tests (D10)
- **Puros** (sin `using NinjaTrader.*`, reciben primitivos/DTOs): `SessionFilter`, `SignalORB`, `VwapCalc`, `RiskGuard` (lógica de límites), `NewsBlock` (parseo y evaluación de ventanas), `BusIO`.
- **Dependientes de NT8**: `OrbVwapMes.cs`, `OrderManager`, `BarRecorder`. Delegan toda decisión en los módulos puros.
- Tests: `nt8/tests/SuperBot.Tests.csproj` (xUnit, `net48`, `LangVersion 7.3`) **vincula** los `.cs` puros con `<Compile Include=… Link=…>`; no hay DLL externa. Si compila en el test con C# 7.3, compila en NT8.
- Cada regla de la spec con un test: OR en el borde 9:45, ventana de noticias con ejecución 10:00 vs 10:05, stop sin tope y presupuesto previo, break-even, time stop, límites diario/semanal/equity, cambio de horario de verano ET.
- Deploy local: `scripts/deploy-nt8.ps1` copia `nt8/Strategies/` a `Documents\NinjaTrader 8\bin\Custom\Strategies\SuperBot\`.

## OnStateChange
- `SetDefaults`: `Calculate = Calculate.OnBarClose`, `EntriesPerDirection = 1`, `IsExitOnSessionCloseStrategy = true`, `ExitOnSessionCloseSeconds = 600`, `BarsRequiredToTrade` mínimo necesario, `IsInstantiatedOnEachOptimizationIteration = false` si se cuida el estado.
- `Configure`: `AddDataSeries(BarsPeriodType.Minute, 1)` para VWAP, gestión y grabación de velas.
- `DataLoaded`: instanciar módulos; cargar `day_config.json`.
- `Realtime`: recién aquí habilitar escritura de heartbeat.

## Reglas
1. Convertir siempre el tiempo de vela a ET con `TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time")`. Nunca asumir la zona de la PC.
2. Lógica de señal solo en `BarsInProgress == 0` (5 min). Gestión intra-trade en `BarsInProgress == 1` o en `OnExecutionUpdate`/`OnOrderUpdate`.
3. Sin look-ahead: usar solo barras cerradas para el OR y la señal.
4. Todo parámetro de la spec (`docs/02_ESTRATEGIA_ORB_VWAP.md` §9) como `[NinjaScriptProperty]` con `[Range]` y `[Display(GroupName=…)]`.
5. Órdenes gestionadas (`SetStopLoss`, `SetProfitTarget`, `EnterLong/Short` con signal name). Mover stop con `SetStopLoss(CalculationMode.Price, …)`.
6. `trade_uuid` = `Guid.NewGuid()` al enviar la entrada; viaja en el signal name y en `trades.csv`.
7. `BusIO`: escritura atómica (`.tmp` + `File.Replace`/`File.Move`), `try/catch` sin romper la estrategia; en historical no escribir heartbeat.
8. `RiskGuard` consulta PnL realizado + no realizado del día; al violar ⇒ `ExitLong/ExitShort`, estado `LOCKED`.
9. Toda transición a `DONE` o `LOCKED` fija `state_reason` (y `state_detail` si aporta) en el heartbeat (contrato v1.1.0); configuración inválida ⇒ `DONE` + `CONFIG_INVALID` (docs/02 §1).
10. Ante `OrderState.Rejected` ⇒ flatten + `LOCKED` + evento al bus. Un corte de conexión o de datos en sim/vivo sigue docs/02 §7.1 (`LinkRecovery`): pausa, verifica y rearma; con el enlace de órdenes caído no se envía ninguna orden. En Playback rige `ConnectionGate`.
11. Logging: `Print` solo en debug; eventos relevantes al bus.

## Entrega
Código completo y compilable por archivo, con ruta de repo. Tests de los módulos puros en verde (`dotnet test nt8/tests`). Indicar qué probar en Playback; la compilación en NT8 y el Playback se hacen en un **hilo local** (Remote Control en la PC con NinjaTrader).
