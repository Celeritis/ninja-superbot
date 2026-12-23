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
        /// <summary>
        /// Cuenta sim o live que no es Playback: exige <c>day_state.json</c>, y el día de sesión, la configuración y el
        /// estado van por reloj (<see cref="OrbEngine.OnClock"/>) y no por velas (docs/02 §1).
        /// </summary>
        public bool RequireDayState;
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

    /// <summary>Motivos por los que hoy no se envía una entrada, aunque haya señal. Se permite solo con None.</summary>
    [Flags]
    public enum EntryImpediments
    {
        None = 0,
        /// <summary>Histórico en sim/vivo.</summary>
        Historical = 1,
        /// <summary>Falta aplicar day_config o day_state del día.</summary>
        DayNotReady = 2,
        /// <summary>La cuenta tenía una posición al arrancar o todavía no se confirmó plana.</summary>
        StartupPosition = 4,
        /// <summary>Equity no finito o ≤ 0.</summary>
        EquityUnknown = 8,
        /// <summary>Corte o verificación en curso (docs/02 §7.1).</summary>
        Link = 16
    }

    /// <summary>Quién gestiona el trade abierto según el enlace (docs/02 §7.1).</summary>
    public enum TradeLink
    {
        /// <summary>El motor, con todas sus reglas.</summary>
        Live,
        /// <summary>Cuenta sin comprobar: no se envía nada; las salidas pedidas quedan anotadas.</summary>
        Held,
        /// <summary>Cuenta comprobada y sin precio: solo TimeStopMin y FlatET, por reloj, y las salidas pedidas.</summary>
        ClockOnly,
        /// <summary>Lo cierra el cierre seguro: el motor no envía órdenes.</summary>
        SafeClose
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

        /// <summary>Espera entre lecturas de day_config y day_state (docs/02 §1).</summary>
        public const int DayFilesPollSec = 5;

        /// <summary>Espera a partir de la cual se deja un aviso en el log (docs/02 §1).</summary>
        public const int DayFilesWarnSec = 120;

        /// <summary>Tope de <c>room_r</c> en <c>filters_json</c> cuando no hay nivel en la dirección (espacio infinito).</summary>
        public const double RoomRCap = 99.0;

        /// <summary>Stop en puntos con el que se registra un fill desconocido si no hay OR (docs/02 §7.2).</summary>
        public const double UnknownFillStopPts = 6.0;

        private readonly EngineSettings _s;
        private readonly OrbParams _p;
        private readonly IBusWriter _bus;
        private readonly Func<DateTime, DayConfigResult> _loadDayConfig;
        private readonly IDayStateSource _dayState;
        private readonly Action<string> _log;
        private readonly SessionFilter _session;
        private readonly VwapCalc _vwap = new VwapCalc();
        private PreMarketLevels _levelsCalc;

        private DateTime _sessionDateEt = DateTime.MinValue;
        private bool _configLoaded;
        private bool _stateLoaded;      // lectura de las 09:30 ET (o del arranque, si es posterior)
        private bool _startRead;        // lectura pendiente por el paso a tiempo real
        private bool _dailyRead;        // ya empezó la lectura de las 09:30 ET
        private bool _dayFailed;        // archivo inválido o plazo vencido: no se vuelve a leer hoy
        private DateTime _nextPollUtc = DateTime.MinValue;
        private DateTime _waitSinceUtc = DateTime.MinValue;
        private bool _waitWarned;
        private string _configWait;
        private string _stateWait;
        private DateTime _readyAtEt = DateTime.MinValue;
        private DateTime _last5mEt = DateTime.MinValue;
        private bool _startupPosition;  // cuenta sin confirmar plana: impedimento de entrada
        private bool _startupFailed;    // no se pudo cerrar: el detalle pide ATI hasta quedar plana
        private bool _startupOpen;      // se vio una posición u orden abierta: el bloqueo no vence a medianoche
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
        private double _lastClosePx;

        private bool _budgetDue; // presupuesto por evaluar con la próxima lectura válida de equity (docs/02 §7.2)

        private Bar5m _pending5m;
        private PendingEntry _pendingEntry;
        // Entradas enviadas por este proceso: un fill tardío (tras cancelación, rechazo o cambio de día) conserva su señal.
        private readonly Dictionary<Guid, PendingEntry> _sentEntries = new Dictionary<Guid, PendingEntry>();
        private bool _tradeHasSignal;
        private TradeManager _trade;
        private double _entryCommissionUsd;
        private bool _exitRequested;
        private ExitReason? _exitReason;
        private ExitReason? _retryExit;
        private int _exitFailures;
        private DateTime _retryNotBeforeEt = DateTime.MinValue;
        private bool _manualLock;
        private double _exitReferencePx;

        // Enlace (docs/02 §7.1). Sin LinkRecovery (backtest y Playback) quedan en sus valores iniciales.
        private bool _linkOk = true;
        private bool _barsLive = true;
        private TradeLink _tradeLink = TradeLink.Live;
        private readonly SortedDictionary<DateTime, EtBar> _history = new SortedDictionary<DateTime, EtBar>();
        private bool _closeFailed;         // cierre seguro agotado: el bloqueo y el pedido de ATI no vencen a medianoche
        private bool _phantom;             // NT8 cree tener una posición que la cuenta no tiene: tampoco vence
        private readonly List<EtBar> _heldBars = new List<EtBar>();
        private DateTime _recoveredToEt = DateTime.MinValue;
        private string _filterFailAtFlat;  // un filtro del día falló al recalcular con un trade abierto
        private bool _barsLostAtFlat;      // LastEntryET sin recuperar las velas, con un trade abierto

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
        /// <param name="dayState">Lector de <c>day_state.json</c>; obligatorio con <see cref="EngineSettings.RequireDayState"/>.</param>
        /// <param name="log">Mensajes para el log de NT8 (errores de filas o del bus).</param>
        public OrbEngine(EngineSettings settings, IBusWriter bus, Func<DateTime, DayConfigResult> loadDayConfig,
                         IDayStateSource dayState, Action<string> log)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            if (bus == null) throw new ArgumentNullException("bus");
            if (loadDayConfig == null) throw new ArgumentNullException("loadDayConfig");
            if (settings.RequireDayState && dayState == null) throw new ArgumentNullException("dayState");
            _s = settings;
            _dayState = dayState;
            _p = settings.Params;
            _bus = bus;
            _loadDayConfig = loadDayConfig;
            _log = log ?? (m => { });
            _session = new SessionFilter(_p.OrMinutes, _p.LastEntryEt, _p.FlatEt);
            _limits = settings.ParamLimits;
            _or = new OpeningRange(_p.OrMinutes);
            _levelsCalc = new PreMarketLevels(Math.Max(1, _p.AtrDays)); // un AtrDays inválido llega como ParamError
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
        /// <summary>day_config y, si corresponde, day_state del día ya aplicados.</summary>
        public bool DayReady { get { return _configLoaded && (_stateLoaded || !_s.RequireDayState); } }

        /// <summary>Todo lo que hoy impide enviar una entrada, además del estado de la máquina de §8.</summary>
        public EntryImpediments Impediments
        {
            get
            {
                EntryImpediments x = EntryImpediments.None;
                if (!AllowEntries) x |= EntryImpediments.Historical;
                if (!DayReady) x |= EntryImpediments.DayNotReady;
                if (_startupPosition) x |= EntryImpediments.StartupPosition;
                if (!RiskGuard.IsEquityKnown(_lastEquityUsd)) x |= EntryImpediments.EquityUnknown;
                if (!_linkOk) x |= EntryImpediments.Link;
                return x;
            }
        }

        /// <summary>
        /// Última comprobación antes de enviar una entrada, con la hora de cierre (UTC) de su vela de señal. False ⇒ no se
        /// envía ni se registra (docs/02 §7.1). La fija <see cref="LinkRecovery"/>.
        /// </summary>
        public Func<DateTime, bool> EntryGate { get; set; }

        public bool LinkOk { get { return _linkOk; } }
        public TradeLink TradeLink { get { return _tradeLink; } }
        /// <summary>Uuid del trade abierto, o null.</summary>
        public Guid? TradeUuid { get { return _trade == null ? (Guid?)null : _trade.TradeUuid; } }
        public double StopPx { get { return _trade == null ? 0 : _trade.StopPx; } }
        public double TargetPx { get { return _trade == null ? 0 : _trade.TargetPx; } }

        /// <summary>Hay una salida pedida cuya ejecución todavía no llegó.</summary>
        public bool ExitRequested { get { return _exitRequested; } }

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

        // ------------------------------------------------------------------ reloj (sim/vivo)

        /// <summary>
        /// Paso a tiempo real: habilita filas y entradas. Con <see cref="EngineSettings.RequireDayState"/> pide además una
        /// lectura de <c>day_state.json</c>. <paramref name="checkAccount"/>: impedir entradas hasta
        /// <see cref="OnStartupFlat"/>.
        /// </summary>
        public void OnRealtime(DateTime nowEt, bool checkAccount)
        {
            EmitRows = true;
            AllowEntries = true;
            _startupPosition = checkAccount;
            if (!_s.RequireDayState) return;
            EnsureSession(nowEt, new List<EngineCommand>()); // todavía no hay trade propio: no genera comandos
            _startRead = true;
            double atr;
            string err;
            if (!_levelsCalc.TryGetAtr(_sessionDateEt, out atr, out err))
                _log(err + " Hoy no se va a operar: cargar 30 días corridos o más.");
            // Arranque después de la última entrada: hoy no hay nada que esperar ni archivo que falte.
            if (nowEt.TimeOfDay >= _p.LastEntryEt)
                DayVerdict(StateReason.WindowClosed, "Arranque después de LastEntryET.");
        }

        /// <summary>
        /// Reloj de la Strategy (cada ~1 s en tiempo real), antes de escribir el heartbeat: cambia el día de sesión a las
        /// 00:00 ET y lee day_config y day_state. No hace nada sin <see cref="EngineSettings.RequireDayState"/>.
        /// </summary>
        /// <param name="equityUsd">Equity de la cuenta; solo se usa sin trade ni entrada en vuelo (ahí lo traen velas y ticks).</param>
        public List<EngineCommand> OnClock(DateTime nowEt, DateTime nowUtc, double equityUsd)
        {
            var cmds = new List<EngineCommand>();
            if (!_s.RequireDayState || !AllowEntries) return cmds;
            EnsureSession(nowEt, cmds);
            // Con una entrada en vuelo la lectura puede mezclar el antes y el después del fill.
            if (_trade == null && _pendingEntry == null) _lastEquityUsd = equityUsd;
            if (nowUtc >= _nextPollUtc || nowUtc < _nextPollUtc.AddSeconds(-DayFilesPollSec))
            {
                _nextPollUtc = nowUtc.AddSeconds(DayFilesPollSec);
                PollDayFiles(nowEt, nowUtc, cmds);
            }
            StepTradeClock(nowEt, cmds);
            if (!_barsLive && DayReady && nowEt.Date == _sessionDateEt && nowEt.TimeOfDay >= _p.LastEntryEt)
            {
                if (_trade != null || _pendingEntry != null) _barsLostAtFlat = true;
                else DayVerdict(StateReason.WindowClosed, BarsLostDetail);
            }
            CheckRisk(cmds);
            CheckBudget();
            return cmds;
        }

        private const string BarsLostDetail = "Velas del corte sin recuperar";

        /// <summary>Salidas por reloj: no dependen de que llegue una vela o un tick.</summary>
        private void StepTradeClock(DateTime nowEt, List<EngineCommand> cmds)
        {
            if (_trade == null) return;
            // Con intentos fallidos manda la espera creciente de RetryExit.
            if (!_exitRequested && !_retryExit.HasValue && _exitFailures == 0)
            {
                if (_session.IsFlatTime(nowEt.TimeOfDay)) RequestExit(ExitReason.FlatEod, _trade.LastPrice, cmds);
                else if (_tradeLink == TradeLink.ClockOnly && _trade.TimeStopReached(nowEt))
                    RequestExit(ExitReason.TimeStop, _trade.LastPrice, cmds);
            }
            RetryExit(cmds, nowEt);
        }

        private void PollDayFiles(DateTime nowEt, DateTime nowUtc, List<EngineCommand> cmds)
        {
            if (nowEt.Date != _sessionDateEt) return; // reloj atrasado respecto de las velas
            bool daily = nowEt.TimeOfDay >= ConfigLoadEt;
            if (daily && !_dailyRead)
            {
                _dailyRead = true;
                _dayState.Restart();
                _waitSinceUtc = nowUtc;
            }
            bool wasReady = DayReady;
            bool late = nowEt.TimeOfDay >= _p.LastEntryEt;

            if (daily && !_configLoaded && !_dayFailed && !late) LoadConfig(cmds);

            // El estado se sigue leyendo aunque el día ya esté en DONE: puede traer un bloqueo.
            if (!_dayFailed && (_startRead || (daily && !_stateLoaded))) LoadState(daily, cmds);

            if (DayReady)
            {
                if (!wasReady)
                {
                    _readyAtEt = nowEt;
                    if (_last5mEt.Date == _sessionDateEt) AdvancePreMarket(_last5mEt.TimeOfDay);
                }
                return;
            }
            if (!daily || _dayFailed || (_state == BotState.Done && _configLoaded)) return;
            string wait = Join(_configLoaded ? null : _configWait, _stateLoaded ? null : _stateWait);
            if (late)
            {
                // Con un DONE o un veredicto previo no cambia nada (DayVerdict no lo pisa).
                if (!_configLoaded) _configLoaded = true;
                if (!DayDecided) ConfigInvalid("Sin archivos del día hasta LastEntryET. " + wait);
                return;
            }
            if (!_waitWarned && (nowUtc - _waitSinceUtc).TotalSeconds >= DayFilesWarnSec)
            {
                _waitWarned = true;
                _log("Más de " + DayFilesWarnSec + " s esperando los archivos del día, sin operar. " + wait);
            }
        }

        private void LoadState(bool daily, List<EngineCommand> cmds)
        {
            DayStateResult r = _dayState.Poll(_sessionDateEt);
            if (r == null || r.Status == DayStateStatus.Invalid)
            {
                _dayFailed = true;
                _startRead = false;
                ConfigInvalid(r == null ? "day_state: sin resultado." : r.Detail);
                return;
            }
            if (r.Status == DayStateStatus.Waiting)
            {
                _stateWait = r.Detail;
                return;
            }
            _startRead = false;
            if (daily) _stateLoaded = true;
            ApplyDayState(r.State, cmds);
        }

        /// <summary>El estado leído solo endurece el de memoria (docs/02 §1, paso 4).</summary>
        private void ApplyDayState(DayState d, List<EngineCommand> cmds)
        {
            DayStateRun run = d.For(_s.RunMode);
            _tradesToday = Math.Max(_tradesToday, run.LongTaken + run.ShortTaken);
            _longUsed |= run.LongTaken > 0;
            _shortUsed |= run.ShortTaken > 0;
            _realizedTodayUsd = Math.Min(_realizedTodayUsd, run.RealizedPnlUsd);
            _weekRealizedBeforeTodayUsd = run.WeekPnlBeforeTodayUsd;

            if (d.LockReason != StateReason.None)
                Lock(d.LockReason, "Bloqueo vigente en day_state.json.", cmds);
            else if (run.UnresolvedToday > 0 && _trade == null && _pendingEntry == null)
                Lock(StateReason.OrderRejected, "Señal tomada hoy sin cierre registrado.", cmds);

            // Con un bloqueo queda como estado previo: un RESUME no devuelve el día.
            if (run.Winner) DayVerdict(StateReason.Winner, null);
            else if (_trade == null && _pendingEntry == null && QuotaUsed) DayVerdict(StateReason.MaxTrades, null);
            CheckRisk(cmds);
            _budgetDue = true;
        }

        private bool QuotaUsed
        {
            get { return _tradesToday >= _p.MaxTradesDay || (_longUsed && _shortUsed); }
        }

        private static string Join(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b ?? "";
            return string.IsNullOrEmpty(b) ? a : a + " " + b;
        }

        // ------------------------------------------------------------------ posición al arrancar (docs/02 §7)

        /// <summary>La cuenta tenía una posición al arrancar ⇒ LOCKED/ORDER_REJECTED. La cierran NT8 y la Strategy.</summary>
        public void OnStartupPositionFound()
        {
            _startupPosition = true;
            _startupOpen = true;
            Lock(StateReason.OrderRejected, StartupLockDetail, new List<EngineCommand>());
        }

        /// <summary>Cuenta plana con órdenes activas que NT8 no canceló: se cancelan y el día queda bloqueado (docs/02 §7.1).</summary>
        public void OnStartupOrdersFound()
        {
            _startupPosition = true;
            _startupOpen = true;
            Lock(StateReason.OrderRejected, "Órdenes activas en la cuenta al arrancar: se cancelan.", new List<EngineCommand>());
        }

        /// <summary>Cuenta confirmada plana: se levanta el impedimento. El LOCKED, si hubo, dura el día.</summary>
        public void OnStartupFlat()
        {
            _startupPosition = false;
            _startupOpen = false;
            _startupFailed = false;
        }

        /// <summary>No se pudo cerrar: el detalle pide FLATTEN por ATI (docs/03 §4 capa 3).</summary>
        public void OnStartupCloseFailed()
        {
            _startupPosition = true;
            _startupOpen = true;
            _startupFailed = true;
            _log(StartupFailedDetail);
            if (_state == BotState.Locked) SetState(BotState.Locked, _reason, StartupFailedDetail);
            else Lock(StateReason.OrderRejected, StartupFailedDetail, new List<EngineCommand>());
        }

        private const string StartupFailedDetail = "Posición u órdenes al arrancar sin cerrar: requiere FLATTEN por ATI.";
        private const string StartupLockDetail = "Posición abierta en la cuenta al arrancar: se cierra.";

        // ------------------------------------------------------------------ cortes (docs/02 §7.1, los pide LinkRecovery)

        /// <summary>Corte: sin entradas, sin órdenes de salida hasta comprobar la cuenta, y velas sin usar hasta recuperarlas.</summary>
        public void OnLinkCut()
        {
            _linkOk = false;
            SuspendBars();
            HoldTrade();
        }

        /// <summary>Las velas dejaron de ser confiables: se guardan, pero no entran a OR, VWAP, niveles ni señal.</summary>
        public void SuspendBars()
        {
            _barsLive = false;
        }

        /// <summary>La cuenta dejó de estar comprobada.</summary>
        public void HoldTrade()
        {
            if (_tradeLink != TradeLink.SafeClose) _tradeLink = TradeLink.Held;
        }

        /// <summary>Cuenta comprobada sin precio válido, o el precio se perdió después: la gestión queda por reloj.</summary>
        public void OnTradeWithoutPrice()
        {
            if (_tradeLink == TradeLink.SafeClose) return;
            ReleaseExit();
            _tradeLink = TradeLink.ClockOnly;
        }

        /// <summary>
        /// Cuenta comprobada y plana, o con el trade y un precio válido: el motor vuelve a gestionar. Primero RiskGuard y
        /// después las reglas de §6 con el precio actual.
        /// </summary>
        public List<EngineCommand> OnTradeResumed(double price, DateTime nowEt, double equityUsd)
        {
            var cmds = new List<EngineCommand>();
            if (_tradeLink == TradeLink.SafeClose) return cmds;
            ReleaseExit();
            _tradeLink = TradeLink.Live;
            if (_trade == null) return cmds;
            _lastEquityUsd = equityUsd;
            _trade.Observe(price);
            CheckRisk(cmds);
            if (!_exitRequested) cmds.AddRange(OnTick(price, nowEt, equityUsd));
            return cmds;
        }

        /// <summary>Una salida enviada antes del corte que ya no figura en la cuenta se vuelve a pedir.</summary>
        private void ReleaseExit()
        {
            if (_tradeLink == TradeLink.Held) OnExitNotSent();
        }

        /// <summary>Una salida que la Strategy no pudo enviar porque el enlace cayó en ese instante queda anotada.</summary>
        public void OnExitNotSent()
        {
            if (_trade == null || !_exitRequested || _tradeLink == TradeLink.SafeClose) return;
            _exitRequested = false;
            if (!_retryExit.HasValue) _retryExit = _exitReason;
        }

        /// <summary>
        /// El break-even no se envió porque el enlace cayó en ese instante. Sin deshacerlo, el stop real no coincidiría con
        /// el del motor y la verificación cerraría un trade sano.
        /// </summary>
        public void OnMoveStopNotSent()
        {
            if (_trade != null) _trade.UndoBreakeven();
        }

        /// <summary>
        /// La cuenta y el motor están planos, pero la Strategy conserva una posición interna: la próxima orden gestionada
        /// abriría otra cantidad. LOCKED que no vence hasta <see cref="OnPhantomCleared"/>.
        /// </summary>
        public void OnPhantomPosition(int strategyPosition)
        {
            _phantom = true;
            Lock(StateReason.OrderRejected,
                 "Posición interna de NT8 desfasada (" + strategyPosition + "), cuenta plana: reiniciar la estrategia.",
                 new List<EngineCommand>());
        }

        /// <summary>La posición interna volvió a coincidir. El LOCKED dura el día.</summary>
        public void OnPhantomCleared()
        {
            _phantom = false;
        }

        /// <summary>Enlace en OK. Solo generan señal las velas de 5 min que cierran después.</summary>
        public void OnLinkRestored(DateTime okEt)
        {
            _linkOk = true;
            if (_tradeLink != TradeLink.SafeClose) _tradeLink = TradeLink.Live;
            if (okEt > _readyAtEt) _readyAtEt = okEt;
        }

        /// <summary>LOCKED pedido por la recuperación. No envía órdenes: el cierre es del cierre seguro.</summary>
        public void OnLinkLock(StateReason reason, string detail)
        {
            Lock(reason, detail, new List<EngineCommand>());
        }

        /// <summary>El cierre seguro toma la posición: el motor deja de enviar órdenes.</summary>
        public void OnSafeCloseStarted(ExitReason reason)
        {
            _tradeLink = TradeLink.SafeClose;
            if (_trade == null) return;
            if (!_exitRequested || !_exitReason.HasValue) _exitReason = _retryExit ?? reason;
            _exitRequested = true;
            _retryExit = null;
            _exitReferencePx = _trade.LastPrice;
        }

        /// <summary>Presupuesto agotado: el detalle pide FLATTEN por ATI (docs/03 §4 capa 3).</summary>
        public void OnSafeCloseFailed()
        {
            _closeFailed = true;
            _log(CloseFailedDetail);
            if (_state == BotState.Locked) SetState(BotState.Locked, _reason, CloseFailedDetail);
            else Lock(StateReason.Disconnected, CloseFailedDetail, new List<EngineCommand>());
        }

        private const string CloseFailedDetail = "Cierre seguro sin completar: requiere FLATTEN por ATI.";

        /// <summary>
        /// Cuenta plana al terminar el cierre seguro. Un trade sin ejecución de salida identificada no se escribe en el
        /// bus y cuenta como −1R, igual que en el core (docs/02 §7).
        /// </summary>
        public void OnSafeCloseDone()
        {
            if (_closeFailed && _state == BotState.Locked)
                SetState(BotState.Locked, _reason, "Cuenta plana después de agotar el cierre seguro: revisar.");
            _closeFailed = false;
            _pendingEntry = null;
            if (_trade != null)
            {
                _realizedTodayUsd -= _trade.StopPts * _p.PointValue + _entryCommissionUsd;
                _log("Trade " + _trade.TradeUuid.ToString("D") + " cerrado sin ejecución identificada: cuenta como −1R.");
                _trade = null;
                _entryCommissionUsd = 0;
                _exitRequested = false;
                _exitReason = null;
                _retryExit = null;
                _exitFailures = 0;
                _retryNotBeforeEt = DateTime.MinValue;
                Lock(StateReason.Disconnected, "Trade cerrado sin ejecución de salida identificada.", new List<EngineCommand>());
            }
            _tradeLink = _linkOk ? TradeLink.Live : TradeLink.Held;
            CheckRisk(new List<EngineCommand>());
            _budgetDue = true;
        }

        /// <summary>
        /// Velas 1m del proveedor, ya validadas (<see cref="BarRecovery.Check"/>): reemplazan a las posteriores a
        /// <paramref name="gapStartEt"/> y se recalculan OR, VWAP, niveles y filtros. No cambia stop, target, R ni cupo, ni
        /// revierte un DONE o un LOCKED.
        /// </summary>
        /// <param name="linkBackEt">Vuelta de los datos: una vela en vivo que abrió después está completa.</param>
        public void OnBarsRecovered(IEnumerable<EtBar> bars, DateTime gapStartEt, DateTime linkBackEt, DateTime requestEt)
        {
            DateTime gap = new DateTime(gapStartEt.Ticks - gapStartEt.Ticks % TimeSpan.TicksPerMinute, gapStartEt.Kind);
            var stale = new List<DateTime>();
            foreach (DateTime t in _history.Keys) if (t > gap) stale.Add(t);
            for (int i = 0; i < stale.Count; i++) _history.Remove(stale[i]);

            var fresh = new List<EtBar>();
            foreach (EtBar b in bars)
            {
                if (b.CloseEt > requestEt) continue;
                if (b.CloseEt > gap) fresh.Add(b);
                else if (_history.ContainsKey(b.CloseEt)) continue;
                _history[b.CloseEt] = b;
            }
            // Las de tiempo real posteriores al pedido, y las que el proveedor todavía no había publicado (de noche esa
            // falta no se detecta: un minuto puede no tener operaciones).
            foreach (EtBar b in _heldBars)
            {
                if (b.CloseEt <= gap || _history.ContainsKey(b.CloseEt)) continue;
                if (b.CloseEt <= requestEt && b.CloseEt.AddMinutes(-1) < linkBackEt) continue;
                _history[b.CloseEt] = b;
                fresh.Add(b);
            }
            fresh.Sort((x, y) => x.CloseEt.CompareTo(y.CloseEt));
            _heldBars.Clear();
            _barsLive = true;
            // Un corte que empezó después de LastEntryET no le quitó entradas al día.
            if (gapStartEt.TimeOfDay >= _p.LastEntryEt) _barsLostAtFlat = false;
            _recoveredToEt = requestEt;

            for (int i = 0; i < fresh.Count; i++)
            {
                EtBar b = fresh[i];
                EmitBar(SessionFilter.EtToUtc(b.CloseEt), b.Open, b.High, b.Low, b.Close, b.Volume);
                // La vela que contiene la entrada incluye precios anteriores a ella.
                if (_trade != null && b.CloseEt.AddMinutes(-1) >= _trade.EntryEt) _trade.ObserveRange(b.High, b.Low);
            }
            Rebuild(gap.Date);
            if (EmitRows) Report(_bus.Flush());
        }

        private void Rebuild(DateTime gapDateEt)
        {
            _vwap.StartSession(_sessionDateEt);
            _or = new OpeningRange(_p.OrMinutes);
            PreMarketLevels before = _levelsCalc;
            _levelsCalc = new PreMarketLevels(Math.Max(1, _p.AtrDays));
            _last5mEt = DateTime.MinValue;
            var last5 = new List<EtBar>();
            foreach (EtBar b in _history.Values)
            {
                _vwap.AddBar1m(b.CloseEt, b.High, b.Low, b.Close, b.Volume);
                _levelsCalc.AddBar1m(b.CloseEt, b.High, b.Low, b.Close);
                _lastBarEt = b.CloseEt;
                _lastClosePx = b.Close;
                last5.Add(b);
                if (last5.Count > 5) last5.RemoveAt(0);
                if (b.CloseEt.Date != _sessionDateEt || b.CloseEt.Minute % 5 != 0) continue;
                TimeSpan t = b.CloseEt.TimeOfDay;
                if (t > VwapCalc.AnchorEt) _vwap.Snapshot5m();
                _last5mEt = b.CloseEt;
                EtBar five;
                if (_session.IsOpeningRangeBar(t) && BarRecovery.TryBuild5m(last5, b.CloseEt, out five))
                    _or.Add(five.CloseEt, five.High, five.Low);
            }
            _levelsCalc.MergeRthBefore(before, gapDateEt); // el histórico guardado no alcanza para el ATR
            _budgetDue = true;
            if (_pending5m != null && _pending5m.CloseEt <= _lastBarEt) _pending5m = null; // ya entró con sus velas 1m
            _filterFailAtFlat = null;
            if (_last5mEt == DateTime.MinValue) return;

            TimeSpan last = _last5mEt.TimeOfDay;
            if (last >= _session.OrEndEt)
            {
                Levels lv;
                string fail = FilterFailure(out lv);
                BotState s = _state == BotState.Locked ? _stateBeforeLock : _state;
                if (fail == null) _levels = lv;
                else if (_trade != null || _pendingEntry != null) _filterFailAtFlat = fail;
                else if (s == BotState.Armed || s == BotState.InPosition) DayVerdict(StateReason.FilterFail, fail);
            }
            AdvancePreMarket(last);
            if (_state == BotState.Armed && _trade == null && _pendingEntry == null && last >= _p.LastEntryEt)
                SetState(BotState.Done, StateReason.WindowClosed, null);
        }

        // ------------------------------------------------------------------ eventos de mercado

        /// <summary>Vela 1m cerrada (BIP 1). <paramref name="equityUsd"/>: equity de la cuenta (NaN si no se conoce).</summary>
        public List<EngineCommand> OnBar1m(DateTime closeEt, DateTime closeUtc, double o, double h, double l, double c,
                                           long v, double equityUsd)
        {
            var cmds = new List<EngineCommand>();
            if (!_barsLive)
            {
                _heldBars.Add(new EtBar(closeEt, o, h, l, c, v));
                return cmds;
            }
            if (closeEt <= _lastBarEt) return cmds; // repetida o fuera de orden
            // Con la entrada en vuelo, una lectura vacía es la cuenta a medio actualizar: no puede cerrar un trade sano.
            if (_pendingEntry == null || RiskGuard.IsEquityKnown(equityUsd)) _lastEquityUsd = equityUsd;

            // Una 5m pendiente cuya 1m de cierre no llegó: procesarla antes de que entre un minuto posterior.
            if (_pending5m != null && closeEt > _pending5m.CloseEt) ProcessPending5m(cmds);

            EnsureSession(closeEt, cmds);
            _vwap.AddBar1m(closeEt, h, l, c, v);
            _levelsCalc.AddBar1m(closeEt, h, l, c);
            _lastBarEt = closeEt;
            _lastClosePx = c;
            Remember(new EtBar(closeEt, o, h, l, c, v));
            EmitBar(closeUtc, o, h, l, c, v);
            EnsureConfig(closeEt, cmds);

            if (_pending5m != null && closeEt >= _pending5m.CloseEt) ProcessPending5m(cmds);

            if (_trade != null && _session.IsFlatTime(closeEt.TimeOfDay))
                RequestExit(ExitReason.FlatEod, _trade.LastPrice, cmds);

            RetryExit(cmds, closeEt);
            CheckRisk(cmds);
            CheckBudget();
            return cmds;
        }

        /// <summary>Vela 5m cerrada (BIP 0).</summary>
        public List<EngineCommand> OnBar5m(DateTime closeEt, DateTime closeUtc, double o, double h, double l, double c)
        {
            var cmds = new List<EngineCommand>();
            if (_s.RequireDayState && closeEt <= _last5mEt) return cmds; // ya se armó con las velas recuperadas
            if (_barsLive && _pending5m != null && closeEt > _pending5m.CloseEt) ProcessPending5m(cmds);
            _pending5m = new Bar5m { CloseEt = closeEt, CloseUtc = closeUtc, High = h, Low = l, Close = c };
            if (_barsLive && _lastBarEt >= closeEt) ProcessPending5m(cmds); // la 1m de la misma hora ya entró al VWAP
            return cmds;
        }

        /// <summary>Velas 1m de los últimos días: con ellas se recalcula todo después de un corte.</summary>
        private void Remember(EtBar b)
        {
            if (!_s.RequireDayState) return;
            _history[b.CloseEt] = b;
            DateTime limit = b.CloseEt.Date.AddDays(-PreMarketLevels.KeepDays);
            var old = new List<DateTime>();
            foreach (DateTime t in _history.Keys)
            {
                if (t >= limit) break;
                old.Add(t);
            }
            for (int i = 0; i < old.Count; i++) _history.Remove(old[i]);
        }

        /// <summary>Tick (BIP 2) con posición abierta: break-even, time stop, MAE/MFE y RiskGuard.</summary>
        public List<EngineCommand> OnTick(double price, DateTime et, double equityUsd)
        {
            var cmds = new List<EngineCommand>();
            _lastEquityUsd = equityUsd;
            if (_trade == null) return cmds;
            if (_exitRequested || _tradeLink != TradeLink.Live)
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
                    PendingEntry sent;
                    _tradeHasSignal = _sentEntries.TryGetValue(tradeUuid, out sent);
                    int st = _tradeHasSignal ? sent.StopTicks : UnknownFillStopTicks();
                    _trade = new TradeManager(tradeUuid, _tradeHasSignal ? sent.SignalId : Guid.NewGuid(), side,
                                              _tradeHasSignal ? sent.SignalClose : fillPx, fillPx, fillEt, fillUtc, st,
                                              _tradeHasSignal ? sent.TargetTicks : OrbMath.TargetTicks(st, _p), _p);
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
            _tradeHasSignal = true;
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

        /// <summary>R de una posición que el motor no pidió: el stop del OR vigente o, sin OR, 6 puntos (docs/02 §7.2).</summary>
        private int UnknownFillStopTicks()
        {
            int ticks = _or.IsComplete ? OrbMath.StopTicks(_or.Width, _p) : 0;
            return ticks > 0 ? ticks : (int)Math.Ceiling(UnknownFillStopPts / _p.TickSize - 1e-9);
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
            if (!_barsLive) _log("Salida durante un corte: MAE y MFE con los precios disponibles.");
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
                // Sin señal registrada el core no podría ingerir la fila y el lote frenaría day_state todos los días.
                if (!_tradeHasSignal)
                    _log("trades: trade sin señal propia, no se escribe en el bus. PnL neto " +
                         netUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " USD.");
                else if (EmitRows) Report(_bus.Enqueue(row));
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
            // La última lectura de equity es de antes del fill: el piso se evalúa con la próxima.
            string budgetFail = BudgetFailure(double.NaN);
            _budgetDue = true;
            if (netUsd > 0) { next = BotState.Done; nextReason = StateReason.Winner; }
            else if (QuotaUsed) { next = BotState.Done; nextReason = StateReason.MaxTrades; }
            else if (fillEt.TimeOfDay >= _p.LastEntryEt) { next = BotState.Done; nextReason = StateReason.WindowClosed; }
            else if (_filterFailAtFlat != null || budgetFail != null) { next = BotState.Done; nextReason = StateReason.FilterFail; }
            else { next = BotState.Armed; nextReason = StateReason.None; }

            string nextDetail = nextReason == StateReason.FilterFail ? _filterFailAtFlat ?? budgetFail
                              : nextReason == StateReason.WindowClosed && _barsLostAtFlat ? BarsLostDetail : null;
            _filterFailAtFlat = null;
            _barsLostAtFlat = false;
            if (_state == BotState.Locked) SetBeforeLock(next, nextReason, nextDetail);
            else SetState(next, nextReason, nextDetail);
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
                // Un control.json inválido repite el LOCK en cada lectura.
                if (_manualLock && _state == BotState.Locked) return cmds;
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

        /// <summary>Arma el heartbeat con la posición del motor.</summary>
        public bool TryBuildHeartbeat(DateTime tsUtc, bool connected, out Heartbeat hb, out string error)
        {
            return TryBuildHeartbeat(tsUtc, connected, Position, AvgPx, out hb, out error);
        }

        /// <summary>
        /// Arma el heartbeat con la posición real de la cuenta (docs/02 §7). Si la cuenta no informa el precio medio se usa
        /// el del motor o, sin él, el último cierre: el contrato exige un precio con posición abierta.
        /// </summary>
        public bool TryBuildHeartbeat(DateTime tsUtc, bool connected, int accountPosition, double? accountAvgPx,
                                      out Heartbeat hb, out string error)
        {
            double? avg = null;
            if (accountPosition != 0)
            {
                if (accountAvgPx.HasValue && accountAvgPx.Value > 0) avg = accountAvgPx;
                else avg = AvgPx ?? (_lastClosePx > 0 ? _lastClosePx : (double?)null);
            }
            return Heartbeat.TryCreate(tsUtc, _state, accountPosition, avg, Round2(DailyPnlUsd), connected,
                                       _s.StrategyVersion, _reason, _detail, out hb, out error);
        }

        // ------------------------------------------------------------------ internos

        private void EnsureSession(DateTime et, List<EngineCommand> cmds)
        {
            DateTime d = et.Date;
            // Solo avanza: con el cambio por reloj, la vela de las 23:59 puede llegar después de las 00:00.
            if (d <= _sessionDateEt) return;

            DateTime prev = _sessionDateEt;
            bool prevLocked = _state == BotState.Locked;
            string prevDetail = _detail;
            bool sameWeek = prev != DateTime.MinValue && RiskGuard.WeekStart(prev) == RiskGuard.WeekStart(d);
            _weekRealizedBeforeTodayUsd = sameWeek ? _weekRealizedBeforeTodayUsd + _realizedTodayUsd : 0;

            _sessionDateEt = d;
            _vwap.StartSession(d);
            _or = new OpeningRange(_p.OrMinutes);
            _levels = null;
            _configLoaded = false;
            _stateLoaded = false;
            _dailyRead = false;
            _dayFailed = false;
            _waitWarned = false;
            _configWait = null;
            _stateWait = null;
            _readyAtEt = DateTime.MinValue;
            if (_pending5m != null && _pending5m.CloseEt.Date < d) _pending5m = null;
            _news = NewsBlock.None;
            _limits = _s.ParamLimits;
            _tradesToday = 0;
            _longUsed = false;
            _shortUsed = false;
            _realizedTodayUsd = 0;
            _budgetDue = false;
            _pendingEntry = null;
            _filterFailAtFlat = null;
            _barsLostAtFlat = false;

            // Bloqueos que sobreviven al cambio de día: piso de equity (revisión manual), semanal en la misma semana y
            // MANUAL_LOCK hasta un RESUME.
            if (_state == BotState.Locked &&
                (_reason == StateReason.EquityFloor || (_reason == StateReason.WeeklyLoss && sameWeek)))
                return;
            // Una posición que sigue abierta no es un bloqueo vencido de ayer. Va antes que el LOCK manual: un RESUME no
            // tiene que habilitar el día.
            bool foreignOpen = (_startupOpen || _closeFailed || _phantom) && prevLocked;
            if (foreignOpen || _trade != null)
            {
                SetState(BotState.PreMarket, StateReason.None, null);
                Lock(StateReason.OrderRejected, foreignOpen ? prevDetail : "Posición abierta al cambiar de día.", cmds);
                return;
            }
            if (_manualLock)
            {
                // El LOCK manual sigue hasta un RESUME, aunque el día anterior lo tapara un motivo de riesgo.
                SetBeforeLock(BotState.PreMarket, StateReason.None, null);
                SetState(BotState.Locked, StateReason.ManualLock, "control.json LOCK");
                return;
            }
            SetState(BotState.PreMarket, StateReason.None, null);
        }

        /// <summary>Configuración por velas: backtest y Playback. En sim/vivo la lee <see cref="OnClock"/>.</summary>
        private void EnsureConfig(DateTime et, List<EngineCommand> cmds)
        {
            if (_s.RequireDayState || _configLoaded || et.Date != _sessionDateEt || et.TimeOfDay < ConfigLoadEt) return;
            LoadConfig(cmds);
            if (_configLoaded)
            {
                if (_s.RunMode != RunMode.Backtest) _readyAtEt = et;
                return;
            }
            if (_s.RunMode == RunMode.Backtest || et.TimeOfDay >= _p.LastEntryEt)
            {
                // Backtest: el archivo no va a aparecer durante la corrida.
                _configLoaded = true;
                ConfigInvalid(_configWait);
            }
        }

        /// <summary>Un intento de cargar la configuración. Ausente o de un día anterior ⇒ sigue sin cargar.</summary>
        private void LoadConfig(List<EngineCommand> cmds)
        {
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

            if (_s.RequireDayState && !_s.NewsFromDayConfig)
            {
                ConfigInvalid("NewsBlockSource = Manual no se permite en sim/vivo.");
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
                if (r.Status != DayConfigStatus.Valid)
                {
                    _configLoaded = false;
                    _configWait = r.Status == DayConfigStatus.Stale
                        ? "day_config.json de un día anterior."
                        : "day_config.json ausente (NewsBlockSource = DayConfig).";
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
            _budgetDue = true;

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

        /// <summary>El día ya terminó (DONE), a la vista o como estado previo a un bloqueo.</summary>
        private bool DayDecided
        {
            get { return _state == BotState.Done || (_state == BotState.Locked && _stateBeforeLock == BotState.Done); }
        }

        /// <summary>
        /// DONE del día por configuración o estado leído. Con LOCK activo queda como estado previo: un RESUME no lo
        /// saltea. Un DONE anterior conserva su motivo.
        /// </summary>
        private void DayVerdict(StateReason reason, string detail)
        {
            if (DayDecided) return;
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
            if (b.CloseEt.Date != _sessionDateEt) return; // de un día que el reloj ya cerró
            EnsureConfig(b.CloseEt, cmds);
            TimeSpan t = b.CloseEt.TimeOfDay;
            if (t > VwapCalc.AnchorEt) _vwap.Snapshot5m();

            _last5mEt = b.CloseEt;

            // Con minutos del corte, la vela de la serie primaria puede ser falsa: se arma con las de 1 min.
            bool complete = true;
            if (_s.RequireDayState && b.CloseEt.AddMinutes(-5) < _recoveredToEt)
            {
                EtBar five;
                complete = BarRecovery.TryBuild5m(_history.Values, b.CloseEt, out five);
                if (complete)
                {
                    b.High = five.High;
                    b.Low = five.Low;
                    b.Close = five.Close;
                }
            }

            // 1) OR: la vela que cierra el OR se agrega y el OR se cierra ANTES de evaluar señal con esa misma vela.
            // Se arma siempre, también mientras se esperan los archivos del día.
            if (complete && _session.IsOpeningRangeBar(t)) _or.Add(b.CloseEt, b.High, b.Low);
            AdvancePreMarket(t);

            // 2) Señal (ya con ORH/ORL cerrados).
            // Una vela que cerró antes de aplicar los archivos del día no genera señal (docs/02 §1, paso 5).
            if (_state == BotState.Armed && _pendingEntry == null && _trade == null)
            {
                if (complete && _linkOk && b.CloseEt > _readyAtEt) EvaluateSignal(b, cmds);
                if (_state == BotState.Armed && _pendingEntry == null && t >= _p.LastEntryEt)
                    SetState(BotState.Done, StateReason.WindowClosed, null);
            }

            if (EmitRows) Report(_bus.Flush());
        }

        /// <summary>PRE_MARKET → BUILDING_OR → FILTER_CHECK según la última vela 5m, solo con los archivos del día aplicados.</summary>
        private void AdvancePreMarket(TimeSpan lastCloseEt)
        {
            if (!DayReady) return;
            if (_state == BotState.PreMarket && _session.IsOpeningRangeBar(lastCloseEt))
                SetState(BotState.BuildingOr, StateReason.None, null);
            if ((_state == BotState.BuildingOr || _state == BotState.PreMarket) && lastCloseEt >= _session.OrEndEt)
                CloseOpeningRange();
        }

        private void CloseOpeningRange()
        {
            Levels lv;
            string fail = FilterFailure(out lv);
            if (fail != null)
            {
                SetState(BotState.Done, StateReason.FilterFail, fail);
                return;
            }
            _levels = lv;
            SetState(BotState.Armed, StateReason.None, null);
            _budgetDue = true;
            CheckBudget();
        }

        /// <summary>FILTER_CHECK (docs/02 §3): por qué hoy no se opera, o null si pasan todos los filtros del día.</summary>
        private string FilterFailure(out Levels levels)
        {
            levels = null;
            if (!_or.IsComplete) return "OR incompleto (" + _or.Count + "/" + _or.ExpectedBars + " velas).";
            string err;
            double atr;
            // Sin ATR no se puede verificar el ancho, ni siquiera sin máximo: fail-closed.
            if (!_levelsCalc.TryGetAtr(_sessionDateEt, out atr, out err)) return err;
            if (!OrbMath.WidthOk(_or.Width, atr, _p))
                return "ORw " + F2(_or.Width) + " > " + F2(_p.OrwMaxAtr) + " × ATR " + F2(atr) + " = " +
                       F2(_p.OrwMaxAtr * atr) + ".";
            int stopTicks = OrbMath.StopTicks(_or.Width, _p);
            if (!OrbMath.CostOk(stopTicks, _p))
                return "Costo USD " + F2(_p.CostRtUsd) + " > " + F2(_p.MaxCostR) + " × R USD " +
                       F2(OrbMath.RiskUsd(stopTicks, _p)) + " (ORw " + F2(_or.Width) + ").";
            // Sin niveles no se puede verificar el espacio ≥ 1R: fail-closed.
            return _levelsCalc.TryGetLevels(_sessionDateEt, out levels, out err) ? null : err;
        }

        /// <summary>Por qué la pérdida posible no cabe en el presupuesto (docs/02 §7.2), o null. Requiere el OR cerrado.</summary>
        private string BudgetFailure(double equityUsd)
        {
            if (!_or.IsComplete) return null;
            double loss = OrbMath.PossibleLossUsd(OrbMath.StopTicks(_or.Width, _p), _p);
            string limit;
            double budget = RiskGuard.Budget(_limits, _realizedTodayUsd, _weekRealizedBeforeTodayUsd, equityUsd, out limit);
            if (loss <= budget + 1e-9) return null;
            return "Pérdida posible USD " + F2(loss) + " > presupuesto USD " + F2(budget) + " (" + limit + ").";
        }

        /// <summary>
        /// Evalúa el presupuesto pendiente ⇒ DONE/FILTER_FAIL si no cabe. Sin OR queda para FILTER_CHECK, y con equity
        /// desconocido, para la primera lectura válida.
        /// </summary>
        private void CheckBudget()
        {
            if (!_budgetDue || !AllowEntries || _trade != null || _pendingEntry != null) return;
            if ((_state == BotState.Locked ? _stateBeforeLock : _state) != BotState.Armed) return;
            if (!RiskGuard.IsEquityKnown(_lastEquityUsd)) return;
            _budgetDue = false;
            string fail = BudgetFailure(_lastEquityUsd);
            if (fail != null) DayVerdict(StateReason.FilterFail, fail);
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
            if (EntryGate != null && !EntryGate(b.CloseUtc))
            {
                _log("Señal " + dir + " descartada: el enlace no está en OK o la vela es vieja.");
                return;
            }
            Guid signalId = Guid.NewGuid();
            if (reject.HasValue)
            {
                EmitSignal(signalId, b, dir, reject, ctx);
                return;
            }
            EntryImpediments imp = Impediments;
            if (imp != EntryImpediments.None)
            {
                // Sin fila: reject_reason no tiene un valor para esto y no consume cupo.
                _log("Entrada " + dir + " no enviada: " + imp + ".");
                return;
            }
            string budgetFail = BudgetFailure(_lastEquityUsd); // equity conocido: si no, hay un impedimento
            if (budgetFail != null)
            {
                _log("Entrada " + dir + " no enviada. " + budgetFail);
                DayVerdict(StateReason.FilterFail, budgetFail);
                return;
            }
            if (!EmitSignal(signalId, b, dir, null, ctx))
            {
                _log("Entrada " + dir + " no enviada: la señal no quedó escrita en el bus.");
                return;
            }

            var pe = new PendingEntry
            {
                TradeUuid = Guid.NewGuid(), SignalId = signalId, Side = dir, SignalClose = b.Close,
                StopTicks = stopTicks, TargetTicks = targetTicks
            };
            _pendingEntry = pe;
            _sentEntries[pe.TradeUuid] = pe;
            _tradesToday++;
            if (dir == Direction.Long) _longUsed = true; else _shortUsed = true;
            cmds.Add(new EngineCommand
            {
                Kind = EngineCommandKind.Enter, Side = dir, TradeUuid = pe.TradeUuid, StopTicks = stopTicks,
                TargetTicks = targetTicks
            });
        }

        /// <summary>
        /// Registra la señal. En sim/vivo la tomada se escribe en disco antes de la orden (docs/02 §5): false ⇒ no enviar.
        /// </summary>
        private bool EmitSignal(Guid signalId, Bar5m b, Direction dir, RejectReason? reject, SignalContext c)
        {
            bool durable = !reject.HasValue && _s.RunMode != RunMode.Backtest;
            if (!EmitRows) return !durable;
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
                return !durable;
            }
            BusResult r = durable ? _bus.WriteNow(row) : _bus.Enqueue(row);
            Report(r);
            return r.Ok || !durable;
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
            if (_tradeLink == TradeLink.Held)
            {
                if (!_retryExit.HasValue) _retryExit = reason; // anotada: sale al comprobar la cuenta
                return;
            }
            _exitRequested = true;
            _exitReason = reason;
            _exitReferencePx = referencePx;
            if (_tradeLink == TradeLink.SafeClose) return;
            cmds.Add(new EngineCommand
            {
                Kind = EngineCommandKind.Exit, Side = _trade.Side, TradeUuid = _trade.TradeUuid, Reason = reason
            });
        }

        private void CheckRisk(List<EngineCommand> cmds)
        {
            // Histórico en sim/vivo: la cuenta de hoy no dice nada de un día pasado.
            if (_sessionDateEt == DateTime.MinValue || !AllowEntries) return;
            // Sin precio válido o con la cuenta sin comprobar, el PnL abierto es falso (docs/02 §7.1).
            if (_trade != null && _tradeLink != TradeLink.Live) return;
            StateReason r = RiskGuard.Check(_limits, DailyPnlUsd, _weekRealizedBeforeTodayUsd, _lastEquityUsd);
            string detail = null;
            if (r == StateReason.None)
            {
                if (_trade == null || !_linkOk || RiskGuard.IsEquityKnown(_lastEquityUsd)) return;
                r = StateReason.Disconnected;
                detail = "Equity no disponible con posición abierta.";
            }
            // Con LOCK activo solo se escala a un motivo más grave (EQUITY_FLOOR > WEEKLY_LOSS > DAILY_LOSS > resto).
            if (_state == BotState.Locked && Severity(r) <= Severity(_reason)) return;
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
            // Un motivo más grave no puede tapar el pedido de ATI con la posición todavía abierta.
            if (_startupFailed) detail = StartupFailedDetail;
            else if (_closeFailed) detail = CloseFailedDetail;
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
            if (_tradeLink == TradeLink.Held || _tradeLink == TradeLink.SafeClose) return false;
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
                if (QuotaUsed)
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

        private static string F2(double x)
        {
            return x.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static double Round2(double x)
        {
            return Math.Round(x, 2, MidpointRounding.AwayFromZero);
        }
    }
}
