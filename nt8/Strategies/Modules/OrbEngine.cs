using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Configuración del motor: parámetros de docs/02 §9 y datos de la corrida.</summary>
    public sealed class EngineSettings
    {
        public OrbParams Params = new OrbParams();
        /// <summary>DailyLossUSD / WeeklyLossUSD / EquityFloorUSD de §9.</summary>
        public RiskLimits ParamLimits = new RiskLimits(50, 100, 350);
        /// <summary>NewsBlockSource = DayConfig (sim/vivo). False = Manual (backtest/Playback): no se lee day_config.</summary>
        public bool NewsFromDayConfig = true;
        /// <summary>Parámetro NewsBlockWindows (se usa con NewsBlockSource = Manual).</summary>
        public string ManualNewsWindows = "09:58-10:05";
        /// <summary>EntryMode ≠ CloseConfirm o ExitMode ≠ FixedTarget (variante B, fuera de F1a).</summary>
        public bool VariantB;
        /// <summary>Error de parámetros detectado por la Strategy (hora inválida, serie primaria no 5m): día sin operar.</summary>
        public string ParamError;
        public string Instrument = "MES 03-27";
        public RunMode RunMode = RunMode.Sim;
        public string StrategyVersion = "0.1.0";
    }

    public enum EngineCommandKind
    {
        /// <summary>Entrada a mercado con bracket en ticks (stop y target anclados al fill).</summary>
        Enter,
        /// <summary>Mover el stop a <see cref="EngineCommand.StopPx"/>.</summary>
        MoveStop,
        /// <summary>Cerrar la posición a mercado con <see cref="EngineCommand.Reason"/>.</summary>
        Exit,
        /// <summary>Cerrar toda la posición real de NT8 (conciliación), sin importar la señal de entrada.</summary>
        FlattenAll
    }

    /// <summary>Orden que la Strategy traduce a NT8. El signal name de la entrada es <see cref="TradeUuid"/>.</summary>
    public sealed class EngineCommand
    {
        public EngineCommandKind Kind;
        public Direction Side;
        public Guid TradeUuid;
        public int StopTicks;
        public int TargetTicks;
        public double StopPx;
        public ExitReason Reason;

        public override string ToString()
        {
            return Kind + " " + Side + " " + TradeUuid.ToString("D") + " stop=" + StopTicks + "t target=" + TargetTicks +
                   "t stopPx=" + StopPx + " reason=" + Reason;
        }
    }

    /// <summary>
    /// Máquina de estados de docs/02 §8 (diseño F1a aprobado el 21/12). Puro: recibe eventos con horas ET
    /// (Kind Unspecified) y UTC (Kind Utc), devuelve comandos y escribe filas en <see cref="IBusWriter"/>.
    /// <para>Orden de eventos: la vela 5m se procesa recién cuando el VWAP incluye la vela 1m que cierra a la misma hora
    /// (sin importar en qué orden las entregue NT8). Si esa vela 1m no existe, la 5m se procesa antes de agregar la
    /// siguiente 1m: nunca entra al VWAP un minuto posterior a la señal (sin look-ahead).</para>
    /// <para>No es thread-safe: la Strategy lo llama desde los callbacks de NT8 (un solo hilo por instrumento).</para>
    /// </summary>
    public sealed class OrbEngine
    {
        /// <summary>Hora ET a partir de la cual se lee <c>day_config.json</c> (el RPA lo escribe a las 08:00, docs/03 §2).</summary>
        public static readonly TimeSpan ConfigLoadEt = new TimeSpan(9, 30, 0);

        /// <summary>Espera antes de reintentar una salida rechazada o cancelada, por intento (segundos).</summary>
        public static readonly int[] ExitRetryDelaysSec = { 1, 2, 5, 10, 30 };

        /// <summary>Tope de <c>room_r</c> en <c>filters_json</c> cuando no hay nivel en la dirección (espacio infinito).</summary>
        public const double RoomRCap = 99.0;

        private readonly EngineSettings _s;
        private readonly OrbParams _p;
        private readonly IBusWriter _bus;
        private readonly Func<DateTime, DayConfigResult> _loadDayConfig;
        private readonly Action<string> _log;
        private readonly SessionFilter _session;
        private readonly VwapCalc _vwap = new VwapCalc();
        private readonly PreMarketLevels _levelsCalc = new PreMarketLevels();

        private DateTime _sessionDateEt = DateTime.MinValue;
        private bool _configLoaded;
        private NewsBlock _news = NewsBlock.None;
        private RiskLimits _limits;
        private OpeningRange _or;
        private Levels _levels;
        private int _tradesToday;
        private bool _longUsed;
        private bool _shortUsed;
        private double _realizedTodayUsd;
        private double _weekRealizedBeforeTodayUsd;
        private DateTime _lastBarEt = DateTime.MinValue;
        private double _lastEquityUsd = double.NaN;

        private Bar5m _pending5m;
        private PendingEntry _pendingEntry;
        private TradeManager _trade;
        private double _entryCommissionUsd;
        private bool _exitRequested;
        private ExitReason? _exitReason;
        private ExitReason? _retryExit;
        private int _exitFailures;
        private DateTime _retryNotBeforeEt = DateTime.MinValue;
        private bool _manualLock;
        private double _exitReferencePx;

        private BotState _state = BotState.PreMarket;
        private StateReason _reason = StateReason.None;
        private string _detail;
        private BotState _stateBeforeLock = BotState.PreMarket;
        private StateReason _reasonBeforeLock = StateReason.None;
        private string _detailBeforeLock;

        private sealed class Bar5m
        {
            public DateTime CloseEt;
            public DateTime CloseUtc;
            public double High;
            public double Low;
            public double Close;
        }

        private sealed class PendingEntry
        {
            public Guid TradeUuid;
            public Guid SignalId;
            public Direction Side;
            public double SignalClose;
            public int StopTicks;
            public int TargetTicks;
        }

        /// <param name="loadDayConfig">Lee <c>day_config.json</c> para el día de sesión ET dado (DayConfigReader.Load).</param>
        /// <param name="log">Mensajes para el log de NT8 (errores de filas o del bus).</param>
        public OrbEngine(EngineSettings settings, IBusWriter bus, Func<DateTime, DayConfigResult> loadDayConfig,
                         Action<string> log)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            if (bus == null) throw new ArgumentNullException("bus");
            if (loadDayConfig == null) throw new ArgumentNullException("loadDayConfig");
            _s = settings;
            _p = settings.Params;
            _bus = bus;
            _loadDayConfig = loadDayConfig;
            _log = log ?? (m => { });
            _session = new SessionFilter(_p.OrMinutes, _p.LastEntryEt, _p.FlatEt);
            _limits = settings.ParamLimits;
            _or = new OpeningRange(_p.OrMinutes);
            EmitRows = true;
            AllowEntries = true;
        }

        /// <summary>
        /// Escribir filas al bus. En backtest siempre; en sim/vivo la Strategy lo habilita recién en Realtime para no
        /// duplicar <c>signal_id</c> al reprocesar el histórico del día.
        /// </summary>
        public bool EmitRows { get; set; }

        /// <summary>
        /// Permitir entradas nuevas. En sim/vivo la Strategy lo deja en false durante el histórico: las órdenes ahí son
        /// virtuales y un trade virtual abierto al pasar a Realtime no existe en la cuenta (filas y PnL fantasma).
        /// </summary>
        public bool AllowEntries { get; set; }

        public BotState State { get { return _state; } }
        public StateReason Reason { get { return _reason; } }
        public string Detail { get { return _detail; } }
        public DateTime SessionDateEt { get { return _sessionDateEt; } }
        public int TradesToday { get { return _tradesToday; } }
        public RiskLimits Limits { get { return _limits; } }
        public OpeningRange OpeningRange { get { return _or; } }
        public double RealizedTodayUsd { get { return _realizedTodayUsd; } }
        public double WeekRealizedBeforeTodayUsd { get { return _weekRealizedBeforeTodayUsd; } }
        public bool HasPendingEntry { get { return _pendingEntry != null; } }
        /// <summary>LOCK manual vigente (hasta un RESUME), aunque el motivo visible sea uno de riesgo más grave.</summary>
        public bool ManualLockActive { get { return _manualLock; } }
        /// <summary>Se agotaron los reintentos de la salida: hace falta FLATTEN por ATI (docs/03 §4 capa 3).</summary>
        public bool FlattenFailed { get { return _exitFailures >= ExitRetryDelaysSec.Length; } }

        /// <summary>Posición: 1 long, −1 short, 0 flat.</summary>
        public int Position
        {
            get { return _trade == null ? 0 : (_trade.Side == Direction.Long ? 1 : -1); }
        }

        /// <summary>Precio promedio de la posición o null si flat.</summary>
        public double? AvgPx { get { return _trade == null ? (double?)null : _trade.EntryPx; } }

        /// <summary>PnL neto del día: realizado neto + no realizado − comisión de la entrada abierta.</summary>
        public double DailyPnlUsd
        {
            get
            {
                double open = _trade == null ? 0 : _trade.UnrealizedUsd - _entryCommissionUsd;
                return _realizedTodayUsd + open;
            }
        }

        // ------------------------------------------------------------------ eventos de mercado

        /// <summary>Vela 1m cerrada (BIP 1). <paramref name="equityUsd"/>: equity de la cuenta (NaN si no se conoce).</summary>
        public List<EngineCommand> OnBar1m(DateTime closeEt, DateTime closeUtc, double o, double h, double l, double c,
                                           long v, double equityUsd)
        {
            var cmds = new List<EngineCommand>();
            if (closeEt <= _lastBarEt) return cmds; // repetida o fuera de orden
            _lastEquityUsd = equityUsd;

            // Una 5m pendiente cuya 1m de cierre no llegó: procesarla antes de que entre un minuto posterior.
            if (_pending5m != null && closeEt > _pending5m.CloseEt) ProcessPending5m(cmds);

            EnsureSession(closeEt, cmds);
            _vwap.AddBar1m(closeEt, h, l, c, v);
            _levelsCalc.AddBar1m(closeEt, h, l, c);
            _lastBarEt = closeEt;
            EmitBar(closeUtc, o, h, l, c, v);
            EnsureConfig(closeEt, cmds);

            if (_pending5m != null && closeEt >= _pending5m.CloseEt) ProcessPending5m(cmds);

            if (_trade != null && _session.IsFlatTime(closeEt.TimeOfDay))
                RequestExit(ExitReason.FlatEod, _trade.LastPrice, cmds);

            RetryExit(cmds, closeEt);
            CheckRisk(cmds);
            return cmds;
        }

        /// <summary>Vela 5m cerrada (BIP 0).</summary>
        public List<EngineCommand> OnBar5m(DateTime closeEt, DateTime closeUtc, double o, double h, double l, double c)
        {
            var cmds = new List<EngineCommand>();
            if (_pending5m != null && closeEt > _pending5m.CloseEt) ProcessPending5m(cmds);
            _pending5m = new Bar5m { CloseEt = closeEt, CloseUtc = closeUtc, High = h, Low = l, Close = c };
            if (_lastBarEt >= closeEt) ProcessPending5m(cmds); // la 1m de la misma hora ya entró al VWAP
            return cmds;
        }

        /// <summary>Tick (BIP 2) con posición abierta: break-even, time stop, MAE/MFE y RiskGuard.</summary>
        public List<EngineCommand> OnTick(double price, DateTime et, double equityUsd)
        {
            var cmds = new List<EngineCommand>();
            _lastEquityUsd = equityUsd;
            if (_trade == null) return cmds;
            if (_exitRequested)
            {
                _trade.Observe(price);
                return cmds;
            }
            if (RetryExit(cmds, et)) return cmds;

            ManageAction a = _trade.OnPrice(price, et);
            if (a == ManageAction.MoveStopToBreakeven)
            {
                cmds.Add(new EngineCommand
                {
                    Kind = EngineCommandKind.MoveStop, Side = _trade.Side, TradeUuid = _trade.TradeUuid, StopPx = _trade.StopPx
                });
            }
            else if (a == ManageAction.ExitTimeStop)
            {
                RequestExit(ExitReason.TimeStop, price, cmds);
            }
            CheckRisk(cmds);
            return cmds;
        }

        // ------------------------------------------------------------------ eventos de órdenes

        /// <summary>Fill de la entrada (OnExecutionUpdate). <paramref name="commissionUsd"/> de esa ejecución.</summary>
        public List<EngineCommand> OnEntryFilled(Guid tradeUuid, Direction side, double fillPx, DateTime fillEt,
                                                 DateTime fillUtc, double commissionUsd)
        {
            var cmds = new List<EngineCommand>();
            if (_trade != null || _pendingEntry == null || _pendingEntry.TradeUuid != tradeUuid)
            {
                // Posición que el motor no pidió: se toma para cerrarla y contar su PnL, y se bloquea el día.
                _log("Fill de entrada desconocido " + tradeUuid.ToString("D") + ": flatten + LOCKED.");
                if (_trade == null)
                {
                    int st = (int)Math.Floor(_p.StopMax / _p.TickSize + 1e-9);
                    _trade = new TradeManager(tradeUuid, Guid.NewGuid(), side, fillPx, fillPx, fillEt, fillUtc, st,
                                              OrbMath.TargetTicks(st, _p), _p);
                    _entryCommissionUsd = commissionUsd;
                    _exitRequested = false;
                    _exitReason = null;
                }
                _pendingEntry = null;
                Lock(StateReason.OrderRejected, "Fill de entrada desconocido.", cmds);
                return cmds;
            }
            PendingEntry pe = _pendingEntry;
            _pendingEntry = null;
            _trade = new TradeManager(pe.TradeUuid, pe.SignalId, pe.Side, pe.SignalClose, fillPx, fillEt, fillUtc,
                                      pe.StopTicks, pe.TargetTicks, _p);
            _entryCommissionUsd = commissionUsd;
            _exitRequested = false;
            _exitReason = null;
            _retryExit = null;
            _exitFailures = 0;
            _retryNotBeforeEt = DateTime.MinValue;

            if (_state == BotState.Locked)
            {
                _stateBeforeLock = BotState.InPosition;
                RequestExit(LockExitReason(), fillPx, cmds);
                return cmds;
            }
            SetState(BotState.InPosition, StateReason.None, null);
            CheckRisk(cmds);
            return cmds;
        }

        /// <summary>Fill de salida (stop, target, salida del motor, cierre de sesión o externa).</summary>
        public List<EngineCommand> OnExitFilled(double fillPx, DateTime fillEt, DateTime fillUtc, double commissionUsd,
                                                ExitSource source)
        {
            var cmds = new List<EngineCommand>();
            if (_trade == null)
            {
                // Fill cruzado (p. ej. target y salida a mercado a la vez) o cierre externo: la conciliación de posición
                // de la Strategy cierra lo que quede abierto.
                Lock(StateReason.OrderRejected, "Fill de salida sin trade del motor.", cmds);
                return cmds;
            }
            TradeManager t = _trade;
            t.Observe(fillPx);
            ExitReason reason = t.ClassifyExit(source, _exitReason);

            double refPx;
            switch (source)
            {
                case ExitSource.StopLoss: refPx = t.StopPx; break;
                case ExitSource.ProfitTarget: refPx = t.TargetPx; break;
                case ExitSource.Engine: refPx = _exitRequested ? _exitReferencePx : fillPx; break;
                default: refPx = fillPx; break;
            }
            double fees = Math.Round(_entryCommissionUsd + commissionUsd, 2, MidpointRounding.AwayFromZero);
            double netUsd = t.PnlPts(fillPx) * _p.PointValue - fees;

            TradeRow row;
            string err;
            if (TradeRow.TryCreate(t.TradeUuid, t.SignalId, t.Side, t.EntryUtc, t.EntryPx, fillUtc, fillPx,
                    t.InitialStopPx, t.TargetPx, t.StopPts, Round2(t.Mae), Round2(t.Mfe), t.SlippageTicks(fillPx, refPx),
                    fees, reason, _s.RunMode, _s.StrategyVersion, out row, out err))
            {
                if (EmitRows) Report(_bus.Enqueue(row));
            }
            else
            {
                _log("trades: fila inválida (" + err + ").");
            }

            _realizedTodayUsd += netUsd;
            _trade = null;
            _entryCommissionUsd = 0;
            _exitRequested = false;
            _exitReason = null;
            _retryExit = null;
            _exitFailures = 0;
            _retryNotBeforeEt = DateTime.MinValue;

            // Veredicto post-trade (§5). Con LOCK activo se guarda como estado previo: un RESUME nunca saltea un
            // ganador, el cupo ni la ventana.
            BotState next;
            StateReason nextReason;
            if (netUsd > 0) { next = BotState.Done; nextReason = StateReason.Winner; }
            else if (_tradesToday >= _p.MaxTradesDay || (_longUsed && _shortUsed)) { next = BotState.Done; nextReason = StateReason.MaxTrades; }
            else if (fillEt.TimeOfDay >= _p.LastEntryEt) { next = BotState.Done; nextReason = StateReason.WindowClosed; }
            else { next = BotState.Armed; nextReason = StateReason.None; }

            if (_state == BotState.Locked) SetBeforeLock(next, nextReason, null);
            else SetState(next, nextReason, null);
            CheckRisk(cmds);
            if (EmitRows) Report(_bus.Flush());
            return cmds;
        }

        /// <summary>Orden rechazada ⇒ flatten + LOCKED (docs/02 §7).</summary>
        public List<EngineCommand> OnOrderRejected(string detail)
        {
            var cmds = new List<EngineCommand>();
            Lock(StateReason.OrderRejected, detail, cmds);
            return cmds;
        }

        /// <summary>
        /// Una orden de salida del motor fue rechazada (bloquea ORDER_REJECTED) o cancelada sin llenar (no bloquea).
        /// La salida se reintenta con espera creciente (<see cref="ExitRetryDelaysSec"/>) en ticks o velas 1m
        /// posteriores, nunca en el mismo evento. Agotados los intentos se deja de enviar órdenes y el detalle pide
        /// FLATTEN por ATI (docs/03 §4).
        /// </summary>
        public List<EngineCommand> OnExitOrderFailed(string detail, DateTime et, bool rejected)
        {
            var cmds = new List<EngineCommand>();
            ExitReason? pending = _exitReason;
            if (rejected)
            {
                Lock(StateReason.OrderRejected, detail, cmds);
                cmds.Clear();
            }
            if (_trade == null) return cmds;
            _exitRequested = false;
            _retryExit = pending ?? ExitReason.RiskFlatten;
            int i = Math.Min(_exitFailures, ExitRetryDelaysSec.Length - 1);
            _retryNotBeforeEt = et.AddSeconds(ExitRetryDelaysSec[i]);
            _exitFailures++;
            if (FlattenFailed)
            {
                string msg = "Flatten fallido tras " + _exitFailures + " intentos: requiere FLATTEN por ATI.";
                _log(msg);
                if (_state != BotState.Locked) Lock(StateReason.OrderRejected, msg, cmds);
                else SetState(BotState.Locked, _reason, msg);
                cmds.Clear();
            }
            return cmds;
        }

        /// <summary>
        /// La posición de NT8 no coincide con la del motor (fill cruzado, salida sin trade, intervención externa):
        /// LOCKED/ORDER_REJECTED y cierre de toda la posición real (docs/02 §7, docs/03 §4 capa 2).
        /// </summary>
        public List<EngineCommand> OnPositionMismatch(int ntPosition, string detail)
        {
            var cmds = new List<EngineCommand>();
            if (ntPosition == Position) return cmds;
            Lock(StateReason.OrderRejected, detail, cmds);
            cmds.Clear();
            if (ntPosition != 0)
            {
                cmds.Add(new EngineCommand
                {
                    Kind = EngineCommandKind.FlattenAll,
                    Side = ntPosition > 0 ? Direction.Long : Direction.Short,
                    Reason = ExitReason.RiskFlatten
                });
            }
            return cmds;
        }

        /// <summary>Entrada cancelada sin fill (p. ej. por NT8 al cierre): se descarta, sin bloquear.</summary>
        public void OnEntryCancelled(Guid tradeUuid)
        {
            if (_pendingEntry != null && _pendingEntry.TradeUuid == tradeUuid) _pendingEntry = null;
        }

        /// <summary>Rechazo de la orden de entrada: se descarta la entrada pendiente y se bloquea (docs/02 §7).</summary>
        public List<EngineCommand> OnEntryRejected(Guid tradeUuid, string detail)
        {
            var cmds = new List<EngineCommand>();
            if (_pendingEntry != null && _pendingEntry.TradeUuid == tradeUuid) _pendingEntry = null;
            Lock(StateReason.OrderRejected, detail, cmds);
            return cmds;
        }

        /// <summary>Desconexión de datos o de la cuenta ⇒ flatten + LOCKED (docs/02 §7).</summary>
        public List<EngineCommand> OnConnectionLost(string detail)
        {
            var cmds = new List<EngineCommand>();
            Lock(StateReason.Disconnected, detail, cmds);
            return cmds;
        }

        /// <summary>
        /// Comando de <c>control.json</c> (<see cref="ControlResult.ToApply"/>). LOCK ⇒ flatten + LOCKED/MANUAL_LOCK.
        /// RESUME solo levanta MANUAL_LOCK y vuelve al estado previo si sigue vigente.
        /// </summary>
        public List<EngineCommand> OnControl(ControlCommand cmd)
        {
            var cmds = new List<EngineCommand>();
            if (cmd == ControlCommand.Lock)
            {
                _manualLock = true;
                Lock(StateReason.ManualLock, "control.json LOCK", cmds);
                return cmds;
            }
            // RESUME apaga el LOCK manual; solo levanta el estado si el motivo visible es el manual (nunca uno de riesgo).
            _manualLock = false;
            if (_state != BotState.Locked || !ControlReader.CanResume(_reason)) return cmds;
            Resume();
            return cmds;
        }

        // ------------------------------------------------------------------ heartbeat

        /// <summary>Arma el heartbeat del estado actual (la Strategy lo escribe cada 10 s en Realtime).</summary>
        public bool TryBuildHeartbeat(DateTime tsUtc, bool connected, out Heartbeat hb, out string error)
        {
            return Heartbeat.TryCreate(tsUtc, _state, Position, AvgPx, Round2(DailyPnlUsd), connected,
                                       _s.StrategyVersion, _reason, _detail, out hb, out error);
        }

        // ------------------------------------------------------------------ internos

        private void EnsureSession(DateTime et, List<EngineCommand> cmds)
        {
            DateTime d = et.Date;
            if (d == _sessionDateEt) return;

            DateTime prev = _sessionDateEt;
            bool sameWeek = prev != DateTime.MinValue && RiskGuard.WeekStart(prev) == RiskGuard.WeekStart(d);
            _weekRealizedBeforeTodayUsd = sameWeek ? _weekRealizedBeforeTodayUsd + _realizedTodayUsd : 0;

            _sessionDateEt = d;
            _vwap.StartSession(d);
            _or = new OpeningRange(_p.OrMinutes);
            _levels = null;
            _configLoaded = false;
            _news = NewsBlock.None;
            _limits = _s.ParamLimits;
            _tradesToday = 0;
            _longUsed = false;
            _shortUsed = false;
            _realizedTodayUsd = 0;
            _pendingEntry = null;

            // Bloqueos que sobreviven al cambio de día: piso de equity (revisión manual), semanal en la misma semana y
            // MANUAL_LOCK hasta un RESUME.
            if (_state == BotState.Locked &&
                (_reason == StateReason.EquityFloor || (_reason == StateReason.WeeklyLoss && sameWeek)))
                return;
            if (_manualLock)
            {
                // El LOCK manual sigue hasta un RESUME, aunque el día anterior lo tapara un motivo de riesgo.
                SetBeforeLock(BotState.PreMarket, StateReason.None, null);
                SetState(BotState.Locked, StateReason.ManualLock, "control.json LOCK");
                return;
            }
            SetState(BotState.PreMarket, StateReason.None, null);
        }

        private void EnsureConfig(DateTime et, List<EngineCommand> cmds)
        {
            if (_configLoaded || et.Date != _sessionDateEt || et.TimeOfDay < ConfigLoadEt) return;
            _configLoaded = true;

            string detail;
            NewsBlock news;
            DayConfig cfg = null;

            if (!string.IsNullOrEmpty(_s.ParamError))
            {
                ConfigInvalid(_s.ParamError);
                return;
            }

            if (_s.VariantB)
            {
                ConfigInvalid("Variante B (StopOrder/VwapTrail) no implementada en F1a.");
                return;
            }

            if (_s.NewsFromDayConfig)
            {
                DayConfigResult r = _loadDayConfig(_sessionDateEt);
                if (r == null || r.Status == DayConfigStatus.Invalid)
                {
                    ConfigInvalid(r == null ? "day_config: sin resultado." : r.Error);
                    return;
                }
                if (r.Status == DayConfigStatus.Missing)
                {
                    // docs/02 v0.4 §1: con NewsBlockSource = DayConfig, ausente ⇒ día sin operar.
                    ConfigInvalid("day_config.json ausente (NewsBlockSource = DayConfig).");
                    return;
                }
                cfg = r.Config;
                news = cfg.NewsBlock ?? NewsBlock.None;
            }
            else if (!NewsBlock.TryParse(_s.ManualNewsWindows, out news, out detail))
            {
                ConfigInvalid("NewsBlockWindows: " + detail);
                return;
            }

            _news = news;
            _limits = RiskLimits.Effective(_s.ParamLimits, cfg);

            if (cfg != null && !cfg.TradeMode)
            {
                DayVerdict(StateReason.ModeNoTrade, null);
                return;
            }
            CheckRisk(cmds);
        }

        private void ConfigInvalid(string detail)
        {
            _log("CONFIG_INVALID: " + detail);
            DayVerdict(StateReason.ConfigInvalid, detail);
        }

        /// <summary>DONE del día por configuración. Con LOCK activo queda como estado previo: un RESUME no lo saltea.</summary>
        private void DayVerdict(StateReason reason, string detail)
        {
            if (_state == BotState.Locked) SetBeforeLock(BotState.Done, reason, detail);
            else SetState(BotState.Done, reason, detail);
        }

        private void SetBeforeLock(BotState s, StateReason r, string detail)
        {
            _stateBeforeLock = s;
            _reasonBeforeLock = r;
            _detailBeforeLock = r == StateReason.None ? null : detail;
        }

        private void ProcessPending5m(List<EngineCommand> cmds)
        {
            Bar5m b = _pending5m;
            _pending5m = null;
            if (b == null) return;

            EnsureSession(b.CloseEt, cmds);
            EnsureConfig(b.CloseEt, cmds);
            TimeSpan t = b.CloseEt.TimeOfDay;
            if (t > VwapCalc.AnchorEt) _vwap.Snapshot5m();

            // 1) OR: la vela que cierra el OR se agrega y el OR se cierra ANTES de evaluar señal con esa misma vela.
            if (_state == BotState.PreMarket && _session.IsOpeningRangeBar(t))
                SetState(BotState.BuildingOr, StateReason.None, null);

            if (_state == BotState.BuildingOr && _session.IsOpeningRangeBar(t))
                _or.Add(b.CloseEt, b.High, b.Low);

            if ((_state == BotState.BuildingOr || _state == BotState.PreMarket) && t >= _session.OrEndEt)
                CloseOpeningRange();

            // 2) Señal (ya con ORH/ORL cerrados).
            if (_state == BotState.Armed && _pendingEntry == null && _trade == null)
            {
                EvaluateSignal(b, cmds);
                if (_state == BotState.Armed && _pendingEntry == null && t >= _p.LastEntryEt)
                    SetState(BotState.Done, StateReason.WindowClosed, null);
            }

            if (EmitRows) Report(_bus.Flush());
        }

        private void CloseOpeningRange()
        {
            if (!_or.IsComplete)
            {
                SetState(BotState.Done, StateReason.FilterFail,
                         "OR incompleto (" + _or.Count + "/" + _or.ExpectedBars + " velas).");
                return;
            }
            SetState(BotState.FilterCheck, StateReason.None, null);

            if (!OrbMath.WidthOk(_or.Width, _p))
            {
                SetState(BotState.Done, StateReason.FilterFail,
                         "ORw " + _or.Width.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                         " fuera de [" + _p.OrwMin + ", " + _p.OrwMax + "].");
                return;
            }

            Levels lv;
            string err;
            if (!_levelsCalc.TryGetLevels(_sessionDateEt, out lv, out err))
            {
                // Sin niveles no se puede verificar el espacio ≥ 1R: fail-closed.
                SetState(BotState.Done, StateReason.FilterFail, err);
                return;
            }
            _levels = lv;
            SetState(BotState.Armed, StateReason.None, null);
        }

        private void EvaluateSignal(Bar5m b, List<EngineCommand> cmds)
        {
            Direction? cand = SignalOrb.Candidate(b.Close, _or.High, _or.Low);
            if (!cand.HasValue) return;
            Direction dir = cand.Value;

            int stopTicks = OrbMath.StopTicks(_or.Width, _p);
            int targetTicks = OrbMath.TargetTicks(stopTicks, _p);
            double stopPts = stopTicks * _p.TickSize;
            double slope;
            if (!_vwap.TryGetSlope(out slope)) slope = double.NaN;

            var ctx = new SignalContext
            {
                Close = b.Close,
                Orh = _or.High,
                Orl = _or.Low,
                Vwap = _vwap.Value,
                VwapSlope = slope,
                RoomPts = _levels.RoomPts(dir, b.Close),
                StopPts = stopPts,
                InEntryWindow = _session.IsInEntryWindow(b.CloseEt.TimeOfDay),
                MaxTradesReached = _tradesToday >= _p.MaxTradesDay,
                DirectionDone = dir == Direction.Long ? _longUsed : _shortUsed,
                // Ejecución a mercado en la apertura siguiente = hora de cierre de la vela de señal.
                InNewsBlock = _news.IsBlocked(b.CloseEt.TimeOfDay)
            };
            RejectReason? reject = SignalOrb.Evaluate(dir, ctx);
            if (!AllowEntries) return; // histórico en sim/vivo: solo se reconstruyen OR/VWAP/niveles
            Guid signalId = Guid.NewGuid();
            EmitSignal(signalId, b, dir, reject, ctx);
            if (reject.HasValue) return;

            var pe = new PendingEntry
            {
                TradeUuid = Guid.NewGuid(), SignalId = signalId, Side = dir, SignalClose = b.Close,
                StopTicks = stopTicks, TargetTicks = targetTicks
            };
            _pendingEntry = pe;
            _tradesToday++;
            if (dir == Direction.Long) _longUsed = true; else _shortUsed = true;
            cmds.Add(new EngineCommand
            {
                Kind = EngineCommandKind.Enter, Side = dir, TradeUuid = pe.TradeUuid, StopTicks = stopTicks,
                TargetTicks = targetTicks
            });
        }

        private void EmitSignal(Guid signalId, Bar5m b, Direction dir, RejectReason? reject, SignalContext c)
        {
            if (!EmitRows) return;
            double roomR = double.IsPositiveInfinity(c.RoomPts) ? RoomRCap : Math.Min(RoomRCap, c.RoomPts / c.StopPts);
            SignalFilters f;
            SignalRow row;
            string err;
            if (!SignalFilters.TryCreate(c.Close, c.Orh, c.Orl, c.Vwap, c.VwapSlope, roomR, c.StopPts, c.InNewsBlock,
                                         out f, out err) ||
                !SignalRow.TryCreate(signalId, b.CloseUtc, dir, !reject.HasValue, reject, f, _s.RunMode,
                                     _s.StrategyVersion, out row, out err))
            {
                _log("signals: fila inválida (" + err + ").");
                return;
            }
            Report(_bus.Enqueue(row));
        }

        private void EmitBar(DateTime closeUtc, double o, double h, double l, double c, long v)
        {
            if (!EmitRows) return;
            BarRow row;
            string err;
            if (!BarRow.TryCreate(_s.Instrument, closeUtc, o, h, l, c, v, out row, out err))
            {
                _log("bars_1m: fila inválida (" + err + ").");
                return;
            }
            Report(_bus.Enqueue(row));
        }

        private void RequestExit(ExitReason reason, double referencePx, List<EngineCommand> cmds)
        {
            if (_trade == null || _exitRequested) return;
            _exitRequested = true;
            _exitReason = reason;
            _exitReferencePx = referencePx;
            cmds.Add(new EngineCommand
            {
                Kind = EngineCommandKind.Exit, Side = _trade.Side, TradeUuid = _trade.TradeUuid, Reason = reason
            });
        }

        private void CheckRisk(List<EngineCommand> cmds)
        {
            if (_sessionDateEt == DateTime.MinValue) return;
            StateReason r = RiskGuard.Check(_limits, DailyPnlUsd, _weekRealizedBeforeTodayUsd, _lastEquityUsd);
            if (r == StateReason.None) return;
            // Con LOCK activo solo se escala a un motivo más grave (EQUITY_FLOOR > WEEKLY_LOSS > DAILY_LOSS > resto).
            if (_state == BotState.Locked && Severity(r) <= Severity(_reason)) return;
            string detail = double.IsNaN(_lastEquityUsd) || double.IsInfinity(_lastEquityUsd) ||
                            double.IsNaN(DailyPnlUsd) || double.IsInfinity(DailyPnlUsd)
                ? "Equity o PnL no disponible (fail-closed)."
                : null;
            Lock(r, detail, cmds);
        }

        private static int Severity(StateReason r)
        {
            switch (r)
            {
                case StateReason.EquityFloor: return 4;
                case StateReason.WeeklyLoss: return 3;
                case StateReason.DailyLoss: return 2;
                case StateReason.ManualLock: return 0;
                default: return 1; // ORDER_REJECTED, DISCONNECTED
            }
        }

        private void Lock(StateReason reason, string detail, List<EngineCommand> cmds)
        {
            if (_state != BotState.Locked)
            {
                SetBeforeLock(_state, _reason, _detail);
                SetState(BotState.Locked, reason, detail);
            }
            else if (Severity(reason) > Severity(_reason))
            {
                SetState(BotState.Locked, reason, detail);
            }
            _log("LOCKED " + _reason + (detail == null ? "" : ": " + detail));
            if (_trade != null) RequestExit(LockExitReason(), _trade.LastPrice, cmds);
            // Entrada pendiente sin fill: se cierra en OnEntryFilled.
        }

        /// <summary>Reenvía una salida rechazada, o el flatten de un LOCK con posición abierta. True si pidió salida.</summary>
        private bool RetryExit(List<EngineCommand> cmds, DateTime nowEt)
        {
            if (_trade == null || _exitRequested) return false;
            ExitReason? reason = _retryExit;
            if (!reason.HasValue && _state == BotState.Locked) reason = LockExitReason();
            if (!reason.HasValue) return false;
            if (FlattenFailed || nowEt < _retryNotBeforeEt) return false;
            _retryExit = null;
            RequestExit(reason.Value, _trade.LastPrice, cmds);
            return true;
        }

        private ExitReason LockExitReason()
        {
            return _reason == StateReason.ManualLock ? ExitReason.Manual : ExitReason.RiskFlatten;
        }

        private void Resume()
        {
            BotState prev = _stateBeforeLock;
            if (prev == BotState.InPosition && _trade != null)
            {
                // El flatten del LOCK todavía no llenó: sigue en posición con su bracket.
                SetState(BotState.InPosition, StateReason.None, null);
                return;
            }
            if (prev == BotState.InPosition || prev == BotState.Armed)
            {
                if (_tradesToday >= _p.MaxTradesDay || (_longUsed && _shortUsed))
                    SetState(BotState.Done, StateReason.MaxTrades, null);
                else if (_lastBarEt.Date == _sessionDateEt && _lastBarEt.TimeOfDay >= _p.LastEntryEt)
                    SetState(BotState.Done, StateReason.WindowClosed, null);
                else
                    SetState(BotState.Armed, StateReason.None, null);
                return;
            }
            SetState(prev, _reasonBeforeLock, _detailBeforeLock);
        }

        private void SetState(BotState s, StateReason r, string detail)
        {
            _state = s;
            _reason = r;
            _detail = r == StateReason.None ? null : detail;
        }

        private void Report(BusResult r)
        {
            if (!r.Ok) _log("bus: " + r.Error);
        }

        private static double Round2(double x)
        {
            return Math.Round(x, 2, MidpointRounding.AwayFromZero);
        }
    }
}
