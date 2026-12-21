#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>EntryMode (docs/02 §9). StopOrder es la variante B (fuera de F1a).</summary>
    public enum OrbEntryMode { CloseConfirm, StopOrder }

    /// <summary>ExitMode (docs/02 §9). VwapTrail es la variante B (fuera de F1a).</summary>
    public enum OrbExitMode { FixedTarget, VwapTrail }

    /// <summary>NewsBlockSource (docs/02 §9).</summary>
    public enum OrbNewsBlockSource { DayConfig, Manual }

    /// <summary>
    /// ORB 15 min + VWAP en MES (docs/02 v0.4). Strategy delgada: convierte eventos de NT8 a ET/UTC, los pasa a
    /// <see cref="OrbEngine"/> (toda la lógica, testeada con xUnit) y traduce sus comandos a órdenes gestionadas.
    /// Series: BIP 0 = 5 min (primaria, señal), BIP 1 = 1 min (VWAP, niveles, bars_1m, flat, RiskGuard),
    /// BIP 2 = 1 tick (break-even, time stop, MAE/MFE). Heartbeat cada 10 s solo en Realtime.
    /// </summary>
    public class OrbVwapMes : Strategy
    {
        /// <summary>Versión semver de la estrategia (strategy_version en el bus).</summary>
        public const string StrategyVersionValue = "0.1.0";

        /// <summary>Cuenta de referencia para el piso de equity en backtest (docs/02 §7, "cuenta $500").</summary>
        private const double BacktestAccountUsd = 500.0;

        private const int HeartbeatSeconds = 10;
        private const string ExitPrefix = "SB_EXIT_";
        private const int TickBip = 2;

        private OrbEngine _engine;
        private BusWriter _bus;
        private ControlReader _control;
        private TimeZoneInfo _ntZone;
        private RunMode _runMode;
        private Timer _heartbeatTimer;
        private volatile bool _connected = true;
        private readonly ConnectionGate _connectionGate = new ConnectionGate();

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "OrbVwapMes";
                Description = "ORB 15 min + filtro VWAP en MES (Ninja SuperBot, docs/02).";
                Calculate = Calculate.OnBarClose;
                EntriesPerDirection = 1;
                EntryHandling = EntryHandling.AllEntries;
                IsExitOnSessionCloseStrategy = true;
                ExitOnSessionCloseSeconds = 600;
                BarsRequiredToTrade = 0;
                StartBehavior = StartBehavior.WaitUntilFlat;
                TimeInForce = TimeInForce.Day;
                // Los rechazos los maneja el motor (flatten + LOCKED/ORDER_REJECTED); NT8 no debe detener la estrategia
                // porque se perdería el heartbeat.
                RealtimeErrorHandling = RealtimeErrorHandling.IgnoreAllErrors;
                IsInstantiatedOnEachOptimizationIteration = true;
                // Recalculate (default) recrearía el motor al reconectar y perdería un LOCKED del día.
                ConnectionLossHandling = ConnectionLossHandling.KeepRunning;

                // docs/02 §9: valores por defecto aprobados. Cambiarlos requiere aprobación.
                ORMinutes = 15;
                ORwMin = 4;
                ORwMax = 14;
                StopFactor = 0.5;
                StopMin = 3;
                StopMax = 6;
                TargetR = 1.8;
                BEatR = 1.0;
                TimeStopMin = 60;
                LastEntryET = "11:00";
                FlatET = "15:50";
                MaxTradesDay = 2;
                DailyLossUSD = 50;
                WeeklyLossUSD = 100;
                EquityFloorUSD = 350;
                EntryMode = OrbEntryMode.CloseConfirm;
                ExitMode = OrbExitMode.FixedTarget;
                NewsBlockWindows = "09:58-10:05";
                NewsBlockSource = OrbNewsBlockSource.DayConfig;
                BusDirectory = @"C:\SuperBot\bus\";
            }
            else if (State == State.Configure)
            {
                AddDataSeries(BarsPeriodType.Minute, 1);
                AddDataSeries(BarsPeriodType.Tick, 1);
            }
            else if (State == State.DataLoaded)
            {
                _ntZone = Core.Globals.GeneralOptions.TimeZoneInfo;
                _runMode = ResolveRunMode(Account == null ? null : Account.Name);
                _bus = new BusWriter(BusDirectory, () => DateTime.UtcNow);
                _control = new ControlReader();
                _engine = new OrbEngine(BuildSettings(), _bus, LoadDayConfig, msg => Log("OrbVwapMes: " + msg, LogLevel.Warning));
                // En sim/vivo el histórico solo reconstruye el estado del día: sin filas al bus hasta Realtime.
                _engine.EmitRows = _runMode == RunMode.Backtest;
                _engine.AllowEntries = _runMode == RunMode.Backtest;
            }
            else if (State == State.Realtime)
            {
                _engine.EmitRows = true;
                _engine.AllowEntries = true;
                _heartbeatTimer = new Timer(_ => TriggerCustomEvent(o => OnHeartbeat(), null), null,
                                            TimeSpan.Zero, TimeSpan.FromSeconds(HeartbeatSeconds));
            }
            else if (State == State.Terminated)
            {
                if (_heartbeatTimer != null)
                {
                    _heartbeatTimer.Dispose();
                    _heartbeatTimer = null;
                }
                if (_bus != null)
                {
                    BusResult r = _bus.Flush();
                    if (!r.Ok) Log("OrbVwapMes: bus: " + r.Error, LogLevel.Warning);
                }
            }
        }

        protected override void OnBarUpdate()
        {
            if (_engine == null || CurrentBars[BarsInProgress] < 0) return;

            DateTime et = ToEt(Time[0]);
            DateTime utc = ToUtc(Time[0]);

            if (BarsInProgress == 0)
            {
                Apply(_engine.OnBar5m(et, utc, Open[0], High[0], Low[0], Close[0]));
            }
            else if (BarsInProgress == 1)
            {
                if (State == State.Realtime) _connectionGate.MarkConnected();
                Apply(_engine.OnBar1m(et, utc, Open[0], High[0], Low[0], Close[0], (long)Volume[0], Equity()));
            }
            else if (BarsInProgress == 2)
            {
                if (Position.MarketPosition != MarketPosition.Flat)
                    Apply(_engine.OnTick(Close[0], et, Equity()));
            }
        }

        protected override void OnExecutionUpdate(Execution execution, string executionId, double price, int quantity,
                                                  MarketPosition marketPosition, string orderId, DateTime time)
        {
            if (_engine == null || execution == null || execution.Order == null) return;
            Order order = execution.Order;
            if (order.OrderState != OrderState.Filled) return; // 1 contrato: se procesa el fill completo

            DateTime et = ToEt(time);
            DateTime utc = ToUtc(time);
            Guid tradeUuid;
            if ((order.OrderAction == OrderAction.Buy || order.OrderAction == OrderAction.SellShort) &&
                Guid.TryParseExact(order.Name, "D", out tradeUuid))
            {
                Direction side = order.OrderAction == OrderAction.Buy ? Direction.Long : Direction.Short;
                Apply(_engine.OnEntryFilled(tradeUuid, side, price, et, utc, execution.Commission));
                return;
            }
            Apply(_engine.OnExitFilled(price, et, utc, execution.Commission, ClassifyExitOrder(order.Name)));
        }

        protected override void OnOrderUpdate(Order order, double limitPrice, double stopPrice, int quantity, int filled,
                                              double averageFillPrice, OrderState orderState, DateTime time,
                                              ErrorCode error, string comment)
        {
            if (_engine == null || order == null) return;
            if (orderState != OrderState.Rejected && orderState != OrderState.Cancelled) return;
            string name = order.Name;
            bool rejected = orderState == OrderState.Rejected;
            bool isExit = name != null && name.StartsWith(ExitPrefix, StringComparison.Ordinal);
            Guid tradeUuid;
            bool isEntry = name != null && Guid.TryParseExact(name, "D", out tradeUuid);

            if (!rejected)
            {
                // Cancelada sin llenar: una salida con posición abierta se reintenta; una entrada se descarta.
                if (isExit && Position.MarketPosition != MarketPosition.Flat)
                    Apply(_engine.OnExitOrderFailed("Salida cancelada: " + name, ToEt(time), false));
                else if (isEntry && Guid.TryParseExact(name, "D", out tradeUuid))
                    _engine.OnEntryCancelled(tradeUuid);
                return;
            }

            string detail = "Orden rechazada: " + (name ?? "?") + " (" + error + ")";
            if (isExit)
                Apply(_engine.OnExitOrderFailed(detail, ToEt(time), true)); // reintento con espera creciente
            else if (isEntry && Guid.TryParseExact(name, "D", out tradeUuid))
                Apply(_engine.OnEntryRejected(tradeUuid, detail));          // sin posición: LOCKED
            else
                Apply(_engine.OnOrderRejected(detail));                     // stop/target rechazado ⇒ flatten + LOCKED
        }

        protected override void OnPositionUpdate(Position position, double averagePrice, int quantity,
                                                 MarketPosition marketPosition)
        {
            // Conciliación: la posición real de NT8 tiene que coincidir con la del motor (OnExecutionUpdate ya corrió).
            if (_engine == null) return;
            if (State == State.Historical && _runMode != RunMode.Backtest) return;
            int nt = marketPosition == MarketPosition.Long ? quantity
                   : marketPosition == MarketPosition.Short ? -quantity : 0;
            if (nt != _engine.Position)
                Apply(_engine.OnPositionMismatch(nt, "Posición NT8 " + nt + " ≠ motor " + _engine.Position + "."));
        }

        protected override void OnConnectionStatusUpdate(ConnectionStatusEventArgs connectionStatusUpdate)
        {
            if (_engine == null || State != State.Realtime) return;
            ConnectionStatus st = connectionStatusUpdate.Status;
            ConnectionStatus price = connectionStatusUpdate.PriceStatus;
            bool ok = st == ConnectionStatus.Connected && price == ConnectionStatus.Connected;
            _connected = ok;
            if (_connectionGate.ShouldLock(ToLink(st), ToLink(price)))
            {
                // El motor no es thread-safe: se ejecuta en el hilo de la estrategia.
                TriggerCustomEvent(o => Apply(_engine.OnConnectionLost("Conexión " + st + " / datos " + price)), null);
            }
        }

        private static LinkState ToLink(ConnectionStatus s)
        {
            if (s == ConnectionStatus.Connected) return LinkState.Connected;
            return s == ConnectionStatus.Connecting ? LinkState.Connecting : LinkState.Down;
        }

        // ------------------------------------------------------------------ heartbeat y control

        private void OnHeartbeat()
        {
            if (_engine == null || State != State.Realtime) return;

            ControlResult c = _control.Poll(Path.Combine(BusDirectory, ControlReader.FileName));
            if (c.ToApply.HasValue)
            {
                if (c.Status == ControlStatus.Invalid) Log("OrbVwapMes: control.json inválido ⇒ LOCK: " + c.Error, LogLevel.Warning);
                Apply(_engine.OnControl(c.ToApply.Value));
            }

            Heartbeat hb;
            string err;
            if (!_engine.TryBuildHeartbeat(DateTime.UtcNow, _connected, out hb, out err))
            {
                Log("OrbVwapMes: heartbeat inválido: " + err, LogLevel.Warning);
                return;
            }
            BusResult r = _bus.WriteHeartbeat(hb);
            if (!r.Ok) Log("OrbVwapMes: heartbeat: " + r.Error, LogLevel.Warning);
        }

        // ------------------------------------------------------------------ comandos del motor

        private void Apply(List<EngineCommand> cmds)
        {
            if (cmds == null) return;
            for (int i = 0; i < cmds.Count; i++)
            {
                EngineCommand c = cmds[i];
                string signal = c.TradeUuid.ToString("D");
                switch (c.Kind)
                {
                    case EngineCommandKind.Enter:
                        // Bracket en ticks antes de la entrada: NT8 lo ancla al precio de fill real.
                        SetStopLoss(signal, CalculationMode.Ticks, c.StopTicks, false);
                        SetProfitTarget(signal, CalculationMode.Ticks, c.TargetTicks);
                        // BIP 2 (1 tick): en histórico, entrada, stop y target se resuelven con ticks (docs/05 §2).
                        if (c.Side == Direction.Long) EnterLong(TickBip, 1, signal);
                        else EnterShort(TickBip, 1, signal);
                        break;
                    case EngineCommandKind.MoveStop:
                        SetStopLoss(signal, CalculationMode.Price, c.StopPx, false);
                        break;
                    case EngineCommandKind.FlattenAll:
                        // Sin fromEntrySignal: cierra toda la posición de la estrategia en esa dirección.
                        if (c.Side == Direction.Long) ExitLong(TickBip, Position.Quantity, ExitPrefix + "Reconcile", "");
                        else ExitShort(TickBip, Position.Quantity, ExitPrefix + "Reconcile", "");
                        break;
                    case EngineCommandKind.Exit:
                        if (c.Side == Direction.Long) ExitLong(TickBip, 1, ExitPrefix + c.Reason, signal);
                        else ExitShort(TickBip, 1, ExitPrefix + c.Reason, signal);
                        break;
                }
            }
        }

        private static ExitSource ClassifyExitOrder(string orderName)
        {
            if (orderName == "Stop loss") return ExitSource.StopLoss;
            if (orderName == "Profit target") return ExitSource.ProfitTarget;
            if (orderName == "Exit on session close") return ExitSource.SessionClose;
            if (orderName != null && orderName.StartsWith(ExitPrefix, StringComparison.Ordinal)) return ExitSource.Engine;
            return ExitSource.External;
        }

        // ------------------------------------------------------------------ utilidades

        private EngineSettings BuildSettings()
        {
            var p = new OrbParams
            {
                OrMinutes = ORMinutes,
                OrwMin = ORwMin,
                OrwMax = ORwMax,
                StopFactor = StopFactor,
                StopMin = StopMin,
                StopMax = StopMax,
                TargetR = TargetR,
                BeAtR = BEatR,
                TimeStopMin = TimeStopMin,
                MaxTradesDay = MaxTradesDay,
                TickSize = Instrument.MasterInstrument.TickSize,
                PointValue = Instrument.MasterInstrument.PointValue
            };

            string paramError = null;
            TimeSpan lastEntry, flat;
            if (!TryParseHm(LastEntryET, out lastEntry)) paramError = "LastEntryET inválido (HH:mm).";
            else p.LastEntryEt = lastEntry;
            if (!TryParseHm(FlatET, out flat)) paramError = "FlatET inválido (HH:mm).";
            else p.FlatEt = flat;
            if (BarsPeriod.BarsPeriodType != BarsPeriodType.Minute || BarsPeriod.Value != 5)
                paramError = "La serie primaria debe ser de 5 minutos.";
            if (ORMinutes % 5 != 0) paramError = "ORMinutes debe ser múltiplo de 5.";

            return new EngineSettings
            {
                Params = p,
                ParamLimits = new RiskLimits(DailyLossUSD, WeeklyLossUSD, EquityFloorUSD),
                NewsFromDayConfig = NewsBlockSource == OrbNewsBlockSource.DayConfig,
                ManualNewsWindows = NewsBlockWindows,
                VariantB = EntryMode != OrbEntryMode.CloseConfirm || ExitMode != OrbExitMode.FixedTarget,
                ParamError = paramError,
                Instrument = BusInstrumentName(),
                RunMode = _runMode,
                StrategyVersion = StrategyVersionValue
            };
        }

        /// <summary>
        /// Nombre "MES MM-YY" del contrato del bus (bars_1m). FullName no sirve: NT8 8.1.9.3 devuelve "MES MAR27".
        /// </summary>
        private string BusInstrumentName()
        {
            // Contrato continuo ("MES ##-##"): no es un contrato real; se deja FullName para que BarRow lo rechace.
            if (Instrument.FullName.IndexOf('#') >= 0) return Instrument.FullName;
            return Instrument.MasterInstrument.Name + " " + Instrument.Expiry.ToString("MM-yy", CultureInfo.InvariantCulture);
        }

        private DayConfigResult LoadDayConfig(DateTime sessionDateEt)
        {
            return DayConfigReader.Load(Path.Combine(BusDirectory, DayConfigReader.FileName), sessionDateEt);
        }

        /// <summary>Equity para RiskGuard: cuenta real en sim/vivo; en backtest, $500 + resultado de la corrida.</summary>
        private double Equity()
        {
            double unrealized = Position.MarketPosition == MarketPosition.Flat
                ? 0
                : Position.GetUnrealizedProfitLoss(PerformanceUnit.Currency,
                                                   BarsInProgress == TickBip ? Closes[TickBip][0] : Closes[1][0]);
            if (_runMode == RunMode.Backtest)
                return BacktestAccountUsd + SystemPerformance.AllTrades.TradesPerformance.Currency.CumProfit + unrealized;
            return Account.Get(AccountItem.CashValue, Currency.UsDollar) + unrealized;
        }

        private DateTime ToEt(DateTime ntTime)
        {
            return SessionFilter.ToEt(DateTime.SpecifyKind(ntTime, DateTimeKind.Unspecified), _ntZone);
        }

        private DateTime ToUtc(DateTime ntTime)
        {
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(ntTime, DateTimeKind.Unspecified), _ntZone);
        }

        private static RunMode ResolveRunMode(string accountName)
        {
            if (accountName == "Backtest") return RunMode.Backtest;
            if (accountName != null &&
                (accountName.StartsWith("Sim", StringComparison.Ordinal) ||
                 accountName.StartsWith("Playback", StringComparison.Ordinal)))
                return RunMode.Sim;
            return RunMode.Live;
        }

        private static bool TryParseHm(string s, out TimeSpan t)
        {
            DateTime d;
            t = TimeSpan.Zero;
            if (s == null || s.Length != 5 ||
                !DateTime.TryParseExact(s, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                return false;
            t = d.TimeOfDay;
            return true;
        }

        #region Properties (docs/02 §9)

        [NinjaScriptProperty]
        [Range(5, 60)]
        [Display(Name = "ORMinutes", Order = 1, GroupName = "1. Opening Range")]
        public int ORMinutes { get; set; }

        [NinjaScriptProperty]
        [Range(0.25, 100)]
        [Display(Name = "ORwMin", Order = 2, GroupName = "1. Opening Range")]
        public double ORwMin { get; set; }

        [NinjaScriptProperty]
        [Range(0.25, 100)]
        [Display(Name = "ORwMax", Order = 3, GroupName = "1. Opening Range")]
        public double ORwMax { get; set; }

        [NinjaScriptProperty]
        [Range(0.05, 5)]
        [Display(Name = "StopFactor", Order = 1, GroupName = "2. Salidas")]
        public double StopFactor { get; set; }

        [NinjaScriptProperty]
        [Range(0.25, 50)]
        [Display(Name = "StopMin", Order = 2, GroupName = "2. Salidas")]
        public double StopMin { get; set; }

        [NinjaScriptProperty]
        [Range(0.25, 50)]
        [Display(Name = "StopMax", Order = 3, GroupName = "2. Salidas")]
        public double StopMax { get; set; }

        [NinjaScriptProperty]
        [Range(0.1, 10)]
        [Display(Name = "TargetR", Order = 4, GroupName = "2. Salidas")]
        public double TargetR { get; set; }

        [NinjaScriptProperty]
        [Range(0.1, 10)]
        [Display(Name = "BEatR", Order = 5, GroupName = "2. Salidas")]
        public double BEatR { get; set; }

        [NinjaScriptProperty]
        [Range(1, 390)]
        [Display(Name = "TimeStopMin", Order = 6, GroupName = "2. Salidas")]
        public int TimeStopMin { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "LastEntryET (HH:mm)", Order = 1, GroupName = "3. Horario ET")]
        public string LastEntryET { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "FlatET (HH:mm)", Order = 2, GroupName = "3. Horario ET")]
        public string FlatET { get; set; }

        [NinjaScriptProperty]
        [Range(1, 10)]
        [Display(Name = "MaxTradesDay", Order = 1, GroupName = "4. RiskGuard")]
        public int MaxTradesDay { get; set; }

        [NinjaScriptProperty]
        [Range(1, 100000)]
        [Display(Name = "DailyLossUSD", Order = 2, GroupName = "4. RiskGuard")]
        public double DailyLossUSD { get; set; }

        [NinjaScriptProperty]
        [Range(1, 100000)]
        [Display(Name = "WeeklyLossUSD", Order = 3, GroupName = "4. RiskGuard")]
        public double WeeklyLossUSD { get; set; }

        [NinjaScriptProperty]
        [Range(1, 10000000)]
        [Display(Name = "EquityFloorUSD", Order = 4, GroupName = "4. RiskGuard")]
        public double EquityFloorUSD { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "EntryMode", Order = 1, GroupName = "5. Variante")]
        public OrbEntryMode EntryMode { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "ExitMode", Order = 2, GroupName = "5. Variante")]
        public OrbExitMode ExitMode { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "NewsBlockWindows", Order = 1, GroupName = "6. Noticias")]
        public string NewsBlockWindows { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "NewsBlockSource", Order = 2, GroupName = "6. Noticias")]
        public OrbNewsBlockSource NewsBlockSource { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "BusDirectory", Order = 1, GroupName = "7. Bus")]
        public string BusDirectory { get; set; }

        #endregion
    }
}
