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
    /// ORB 15 min + VWAP en MES (docs/02). Strategy delgada: convierte eventos de NT8 a ET/UTC, los pasa a
    /// <see cref="OrbEngine"/> (toda la lógica, testeada con xUnit) y traduce sus comandos a órdenes gestionadas.
    /// Series: BIP 0 = 5 min (primaria, señal), BIP 1 = 1 min (VWAP, niveles, bars_1m, flat, RiskGuard),
    /// BIP 2 = 1 tick (break-even, time stop, MAE/MFE). Reloj de 1 s solo en Realtime: día de sesión ET, archivos del
    /// día, posición al arrancar, control.json y heartbeat (cada 10 s y en cada cambio de estado).
    /// </summary>
    public class OrbVwapMes : Strategy
    {
        /// <summary>Versión semver de la estrategia (strategy_version en el bus).</summary>
        public const string StrategyVersionValue = "0.3.2";

        /// <summary>Cuenta de referencia para el piso de equity en backtest (docs/02 §7, "cuenta $500").</summary>
        private const double BacktestAccountUsd = 500.0;

        private const int HeartbeatSeconds = 10;
        private const int ClockSeconds = 1;
        private const int ControlSeconds = 2;
        private const int HeartbeatRetrySeconds = 2;
        private const string ExitPrefix = "SB_EXIT_";
        private const string SafeCloseName = "SB_SAFE_CLOSE";
        private const string StopName = "Stop loss";
        private const string TargetName = "Profit target";
        private const int TickBip = 2;

        private OrbEngine _engine;
        private OrbParams _params;
        private BusWriter _bus;
        private ControlReader _control;
        private TimeZoneInfo _ntZone;
        private RunMode _runMode;
        private Timer _clockTimer;
        private long _clockQueuedTicks; // 0 = nada encolado
        private Order _closeOrder;
        private bool _requireDayState;
        private StartupPosition _startup;
        private bool _startupPositionSeen;
        private DateTime _nextHeartbeatUtc = DateTime.MinValue;
        private DateTime _nextControlUtc = DateTime.MinValue;
        private string _heartbeatKey;
        private string _controlError;
        private LinkRecovery _recovery; // solo sim/vivo; null en backtest y Playback
        private LinkState _ordersLink = LinkState.Down;
        private LinkState _pricesLink = LinkState.Down;
        private SessionLookup _sessions;
        private BarsRequest _barsRequest;
        private BarsRequest _historyRequest; // velas del arranque, para la base
        private readonly HashSet<string> _seenExecutions = new HashSet<string>();
        // Cierres enviados por el cierre seguro para la posición de un trade del motor.
        private readonly Dictionary<Order, Guid> _tradeCloses = new Dictionary<Order, Guid>();
        private volatile bool _connected; // false hasta tener evidencia: el equity y la cuenta pueden no ser válidos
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
                // Una posición de la cuenta al arrancar se cierra a mercado (docs/02 §7): WaitUntilFlat la dejaría sin stop.
                StartBehavior = StartBehavior.WaitUntilFlatSynchronizeAccount;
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
                _engine = new OrbEngine(BuildSettings(), _bus, LoadDayConfig, new DayStateReader(BusDirectory, _bus, null),
                                        msg => Log("OrbVwapMes: " + msg, LogLevel.Warning));
                // En sim/vivo el histórico solo reconstruye el estado del día: sin filas al bus hasta Realtime.
                _engine.EmitRows = _runMode == RunMode.Backtest;
                _engine.AllowEntries = _runMode == RunMode.Backtest;
                if (_requireDayState)
                {
                    var iterator = new SessionIterator(BarsArray[1]);
                    _sessions = new SessionLookup(t => iterator.IsInSession(t, true, true), iterator.Reset);
                }
                NoteStartupPosition();
            }
            else if (State == State.Transition)
            {
                NoteStartupPosition(); // antes de que NT8 la cierre
            }
            else if (State == State.Realtime)
            {
                NoteStartupPosition();
                _connected = LinkUp(true);
                _startup = new StartupPosition(_startupPositionSeen);
                _engine.OnRealtime(SessionFilter.UtcToEt(DateTime.UtcNow), true);
                if (_requireDayState) PublishLinkTarget();
                if (_requireDayState)
                    _recovery = new LinkRecovery(_engine, new RecoveryHost(this), _params, _runMode, () => DateTime.UtcNow);
                _clockTimer = new Timer(_ => QueueClock(), null, TimeSpan.Zero, TimeSpan.FromSeconds(ClockSeconds));
            }
            else if (State == State.Terminated)
            {
                if (_clockTimer != null)
                {
                    _clockTimer.Dispose();
                    _clockTimer = null;
                }
                if (_barsRequest != null)
                {
                    _barsRequest.Dispose();
                    _barsRequest = null;
                }
                if (_historyRequest != null)
                {
                    _historyRequest.Dispose();
                    _historyRequest = null;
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
            // Al despertar de una pausa, velas y ticks pueden llegar antes que el reloj.
            if (_recovery != null) _recovery.BeforeMarketEvent(DateTime.UtcNow);

            if (BarsInProgress == 0)
            {
                Apply(_engine.OnBar5m(et, utc, Open[0], High[0], Low[0], Close[0]));
            }
            else if (BarsInProgress == 1)
            {
                // Con datos en vivo la conexión existe aunque NT8 no haya avisado "Connected" después del "Connecting" inicial.
                if (_recovery != null) _recovery.OnBarReceived(DateTime.UtcNow);
                else if (State == State.Realtime && _connectionGate.MarkConnected())
                {
                    _connected = LinkUp(false); // la vela prueba los precios, no el enlace de órdenes
                }
                Apply(_engine.OnBar1m(et, utc, Open[0], High[0], Low[0], Close[0], (long)Volume[0], Equity()));
            }
            else if (BarsInProgress == 2)
            {
                if (_recovery != null) _recovery.OnTickReceived(DateTime.UtcNow, Close[0]);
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
            // Puede llegar tarde, cuando la recuperación ya la leyó de la cuenta.
            if (_recovery != null && !string.IsNullOrEmpty(executionId) && !_seenExecutions.Add(executionId)) return;

            DateTime et = ToEt(time);
            DateTime utc = ToUtc(time);
            Guid tradeUuid;
            // El cierre con el que NT8 sincroniza la cuenta al arrancar no es un trade del motor.
            if (StartupActive && !Guid.TryParseExact(order.Name, "D", out tradeUuid)) return;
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
            bool isExit = IsOwnExit(name);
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
            if (State != State.Realtime && _runMode != RunMode.Backtest) return;
            // Durante un corte compara LinkRecovery, que consulta la cuenta.
            if (_recovery != null && (_recovery.Closing || _engine.TradeLink != TradeLink.Live)) return;
            if (StartupActive) return; // la cierra la regla de arranque: un segundo cierre abriría una inversa
            int nt = marketPosition == MarketPosition.Long ? quantity
                   : marketPosition == MarketPosition.Short ? -quantity : 0;
            if (nt != _engine.Position)
                Apply(_engine.OnPositionMismatch(nt, "Posición NT8 " + nt + " ≠ motor " + _engine.Position + "."));
        }

        protected override void OnConnectionStatusUpdate(ConnectionStatusEventArgs connectionStatusUpdate)
        {
            if (_engine == null) return;
            if (_requireDayState)
            {
                // Sin esperar al próximo ciclo del reloj (docs/02 §7.1).
                if (_recovery != null) TriggerCustomEvent(o => _recovery.Observe(DateTime.UtcNow), null);
                return;
            }
            ConnectionStatus st = connectionStatusUpdate.Status;
            ConnectionStatus price = connectionStatusUpdate.PriceStatus;
            bool ok = st == ConnectionStatus.Connected && price == ConnectionStatus.Connected;
            _connected = ok;
            if (State != State.Realtime) return;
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

        // ------------------------------------------------------------------ reloj, heartbeat y control

        /// <summary>Le dice al complemento SuperBotLink qué cuenta vigilar si después un corte deshabilita la estrategia.</summary>
        private void PublishLinkTarget()
        {
            BusResult r = LinkFiles.SaveTarget(Path.Combine(Core.Globals.UserDataDir, "SuperBot"), new LinkTarget
            {
                Account = Account.Name, Instrument = BusInstrumentName(), NtInstrument = Instrument.FullName,
                BusDirectory = BusDirectory
            });
            if (!r.Ok) Log("OrbVwapMes: " + r.Error, LogLevel.Warning);
        }

        private bool StartupActive { get { return _startup != null && _startup.Active; } }

        /// <summary>Encola un paso del reloj en el hilo de la estrategia, sin acumular pasos si ese hilo está ocupado.</summary>
        private void QueueClock()
        {
            long now = DateTime.UtcNow.Ticks;
            long queued = Interlocked.Read(ref _clockQueuedTicks);
            // Pasados 10 s se vuelve a encolar: si NT8 descartó el evento, el reloj no puede quedar muerto.
            if (queued != 0 && Math.Abs(now - queued) < TimeSpan.TicksPerSecond * HeartbeatSeconds) return;
            Interlocked.Exchange(ref _clockQueuedTicks, now);
            try
            {
                TriggerCustomEvent(o =>
                {
                    Interlocked.Exchange(ref _clockQueuedTicks, 0);
                    OnClock();
                }, null);
            }
            catch (Exception ex)
            {
                // Hilo del temporizador: una excepción sin capturar cierra NinjaTrader.
                Interlocked.Exchange(ref _clockQueuedTicks, 0);
                Log("OrbVwapMes: reloj: " + ex.GetType().Name, LogLevel.Warning);
            }
        }

        private void OnClock()
        {
            if (_engine == null || State != State.Realtime) return;
            DateTime nowUtc = DateTime.UtcNow;

            if (_recovery != null) _recovery.Observe(nowUtc);
            // Primero el día de sesión: el heartbeat de las 00:00 ET no puede llevar un bloqueo vencido (docs/02 §1).
            Apply(_engine.OnClock(SessionFilter.UtcToEt(nowUtc), nowUtc, Equity()));
            StepStartup(nowUtc);
            if (_recovery != null) Apply(_recovery.Step(nowUtc, Equity(), StartupActive));
            if (nowUtc >= _nextControlUtc || nowUtc < _nextControlUtc.AddSeconds(-ControlSeconds))
            {
                _nextControlUtc = nowUtc.AddSeconds(ControlSeconds);
                PollControl();
            }
            WriteHeartbeat(nowUtc, false);
        }

        private void PollControl()
        {
            ControlResult c = _control.Poll(Path.Combine(BusDirectory, ControlReader.FileName));
            string error = c.Status == ControlStatus.Invalid ? c.Error : null;
            bool newError = error != null && error != _controlError;
            _controlError = error;
            if (c.ToApply.HasValue)
            {
                if (newError) Log("OrbVwapMes: control.json inválido ⇒ LOCK: " + c.Error, LogLevel.Warning);
                Apply(_engine.OnControl(c.ToApply.Value));
            }
        }

        /// <summary>
        /// Heartbeat cada 10 s y en cada cambio de estado o motivo: el core tiene que registrar un LOCKED aunque NT8 se
        /// caiga enseguida (docs/03 §3).
        /// </summary>
        private void WriteHeartbeat(DateTime nowUtc, bool onlyIfChanged)
        {
            if (_engine == null || State != State.Realtime) return;
            // Un evento justo después de las 00:00 ET no sella el estado de ayer con la fecha de hoy: lo hace OnClock.
            if (_requireDayState && SessionFilter.UtcToEt(nowUtc).Date != _engine.SessionDateEt) return;
            string key = _engine.State + "|" + _engine.Reason + "|" + _engine.Detail;
            bool due = nowUtc >= _nextHeartbeatUtc || nowUtc < _nextHeartbeatUtc.AddSeconds(-HeartbeatSeconds);
            if (key == _heartbeatKey && (onlyIfChanged || !due)) return;

            int position;
            double avgPx;
            ReadAccountPosition(out position, out avgPx);
            Heartbeat hb;
            string err;
            BusResult r = _engine.TryBuildHeartbeat(nowUtc, _connected, position, avgPx, out hb, out err)
                ? _bus.WriteHeartbeat(hb)
                : BusResult.Failure("inválido: " + err);
            _heartbeatKey = key;
            _nextHeartbeatUtc = nowUtc.AddSeconds(r.Ok ? HeartbeatSeconds : HeartbeatRetrySeconds);
            if (!r.Ok) Log("OrbVwapMes: heartbeat: " + r.Error, LogLevel.Warning);
        }

        // ------------------------------------------------------------------ posición al arrancar (docs/02 §7)

        private void NoteStartupPosition()
        {
            if (_runMode == RunMode.Backtest) return;
            int position;
            double avgPx;
            ReadAccountPosition(out position, out avgPx);
            if (position != 0) _startupPositionSeen = true;
        }

        private void StepStartup(DateTime nowUtc)
        {
            if (!StartupActive) return;
            List<Order> others, closes;
            ReadActiveOrders(false, out others, out closes);
            int position;
            double avgPx;
            // La posición se lee después de las órdenes: un cierre que termina entre ambas lecturas ya figura en ella.
            ReadAccountPosition(out position, out avgPx);
            StartupEvent e = _startup.Step(nowUtc, new AccountSnapshot
            {
                OrdersConnected = LinkUp(false), Position = position,
                ActiveOrders = others.Count, ActiveCloseOrders = closes.Count
            });
            switch (e.Kind)
            {
                case StartupEventKind.PositionFound: _engine.OnStartupPositionFound(); break;
                case StartupEventKind.OrdersFound: _engine.OnStartupOrdersFound(); break;
                case StartupEventKind.AccountFlat: _engine.OnStartupFlat(); break;
                case StartupEventKind.CancelOrders: Account.Cancel(others); break;
                case StartupEventKind.ClosePosition: SubmitAccountClose(e.Position); break;
                case StartupEventKind.CloseFailed: _engine.OnStartupCloseFailed(); break;
            }
        }

        /// <summary>Cierre a mercado por la cuenta: la posición no es de la estrategia y ExitLong/ExitShort no la ven.</summary>
        private void SubmitAccountClose(int position)
        {
            _closeOrder = Account.CreateOrder(Instrument, position > 0 ? OrderAction.Sell : OrderAction.BuyToCover,
                                              OrderType.Market, OrderEntry.Automated, TimeInForce.Day, Math.Abs(position),
                                              0, 0, string.Empty, SafeCloseName, Core.Globals.MaxDate, null);
            Account.Submit(new[] { _closeOrder });
        }

        /// <summary>
        /// Enlace de la cuenta consultado en la conexión, no deducido de eventos: puede haber caído antes de Realtime.
        /// </summary>
        private bool LinkUp(bool withPrices)
        {
            Connection c = Account == null ? null : Account.Connection;
            return c != null && c.Status == ConnectionStatus.Connected &&
                   (!withPrices || c.PriceStatus == ConnectionStatus.Connected);
        }

        /// <summary>Unknown es terminal para NT8, pero no confirma que la orden haya muerto (docs/02 §7.1).</summary>
        private static bool IsActive(Order o)
        {
            return o.OrderState == OrderState.Unknown || !Order.IsTerminalState(o.OrderState);
        }

        /// <summary>Posición real de la cuenta en el instrumento (con signo), no la de la estrategia.</summary>
        private void ReadAccountPosition(out int position, out double avgPx)
        {
            position = 0;
            avgPx = 0;
            if (Account == null) return;
            lock (Account.Positions)
            {
                foreach (Position p in Account.Positions)
                {
                    if (p.Instrument.FullName != Instrument.FullName || p.MarketPosition == MarketPosition.Flat) continue;
                    position = p.MarketPosition == MarketPosition.Long ? p.Quantity : -p.Quantity;
                    avgPx = p.AveragePrice;
                    return;
                }
            }
        }

        /// <summary>Órdenes del instrumento en la cuenta sin estado terminal, separadas de las de cierre propias.</summary>
        /// <param name="ownExits">Contar como cierre también las salidas de la Strategy. Al arrancar son de otra corrida.</param>
        private void ReadActiveOrders(bool ownExits, out List<Order> others, out List<Order> closes)
        {
            others = new List<Order>();
            closes = new List<Order>();
            lock (Account.Orders)
            {
                foreach (Order o in Account.Orders)
                {
                    if (o.Instrument.FullName != Instrument.FullName || !IsActive(o)) continue;
                    if (o.Name == SafeCloseName || (ownExits && IsOwnExit(o.Name))) closes.Add(o);
                    else others.Add(o);
                }
            }
            // Recién enviada, puede no figurar todavía en la cuenta.
            if (_closeOrder != null && IsActive(_closeOrder) && !closes.Contains(_closeOrder)) closes.Add(_closeOrder);
        }

        private static bool IsOwnExit(string orderName)
        {
            return orderName != null && orderName.StartsWith(ExitPrefix, StringComparison.Ordinal);
        }

        // ------------------------------------------------------------------ recuperación ante cortes (docs/02 §7.1)

        /// <summary>Acceso a NT8 para <see cref="LinkRecovery"/>. Se llama siempre en el hilo de la estrategia.</summary>
        private sealed class RecoveryHost : IRecoveryHost
        {
            private readonly OrbVwapMes _s;

            public RecoveryHost(OrbVwapMes strategy) { _s = strategy; }

            public LinkState OrdersLink { get { return _s._ordersLink; } }
            public LinkState PricesLink { get { return _s._pricesLink; } }

            public void RefreshLink()
            {
                Connection c = _s.Account == null ? null : _s.Account.Connection;
                _s._ordersLink = c == null ? LinkState.Down : ToLink(c.Status);
                _s._pricesLink = c == null ? LinkState.Down : ToLink(c.PriceStatus);
                _s._connected = _s._ordersLink == LinkState.Connected && _s._pricesLink == LinkState.Connected;
            }

            public AccountReading ReadAccount(Guid? tradeUuid)
            {
                if (_s.Account == null) return null;
                List<Order> others, closes;
                _s.ReadActiveOrders(true, out others, out closes);
                var r = new AccountReading { CloseOrders = closes.Count, StrategyPosition = _s.SignedPosition() };
                string signal = tradeUuid.HasValue ? tradeUuid.Value.ToString("D") : null;
                foreach (Order o in others)
                {
                    if (o.OrderState != OrderState.Working && o.OrderState != OrderState.Accepted &&
                        o.OrderState != OrderState.TriggerPending)
                        r.Settled = false;
                    bool own = signal != null && o.FromEntrySignal == signal;
                    if (own && o.Name == StopName) r.Orders.Add(new ActiveOrder(ProtectionKind.Stop, o.StopPrice));
                    else if (own && o.Name == TargetName) r.Orders.Add(new ActiveOrder(ProtectionKind.Target, o.LimitPrice));
                    else r.Orders.Add(new ActiveOrder(ProtectionKind.Other, 0));
                }
                // Después de las órdenes: un fill entre ambas lecturas ya figura en la posición.
                double avgPx;
                _s.ReadAccountPosition(out r.Position, out avgPx);
                return r;
            }

            public ExitFill FindExitFill(Guid tradeUuid)
            {
                string signal = tradeUuid.ToString("D");
                lock (_s.Account.Executions)
                {
                    foreach (Execution e in _s.Account.Executions)
                    {
                        Order o = e.Order;
                        if (o == null || o.OrderState != OrderState.Filled) continue;
                        if (o.OrderAction != OrderAction.Sell && o.OrderAction != OrderAction.BuyToCover) continue;
                        Guid closed;
                        bool safeClose = _s._tradeCloses.TryGetValue(o, out closed) && closed == tradeUuid;
                        if (!safeClose && o.FromEntrySignal != signal) continue;
                        return new ExitFill
                        {
                            ExecutionId = e.ExecutionId, Price = e.Price, TimeUtc = _s.ToUtc(e.Time),
                            CommissionUsd = e.Commission, Source = safeClose ? ExitSource.Engine : ClassifyExitOrder(o.Name)
                        };
                    }
                }
                return null;
            }

            public void OnExitFillUsed(string executionId)
            {
                if (!string.IsNullOrEmpty(executionId)) _s._seenExecutions.Add(executionId);
            }

            public bool IsTradingMinute(DateTime closeEt)
            {
                if (SessionFilter.Eastern.IsInvalidTime(closeEt)) return false; // hora que no existe: salto de primavera
                DateTime nt = TimeZoneInfo.ConvertTimeFromUtc(SessionFilter.EtToUtc(closeEt), _s._ntZone);
                return _s._sessions.IsInSession(nt);
            }

            public void CancelOrders()
            {
                List<Order> others, closes;
                _s.ReadActiveOrders(true, out others, out closes);
                if (others.Count > 0) _s.Account.Cancel(others);
            }

            public void ClosePosition(int position, bool managed)
            {
                if (managed)
                {
                    int qty = Math.Abs(position);
                    _s._closeOrder = position > 0
                        ? _s.ExitLong(TickBip, qty, ExitPrefix + "SafeClose", "")
                        : _s.ExitShort(TickBip, qty, ExitPrefix + "SafeClose", "");
                }
                else
                {
                    _s.SubmitAccountClose(position);
                }
                if (_s._closeOrder != null && _s._engine.TradeUuid.HasValue && _s._engine.Position == position)
                    _s._tradeCloses[_s._closeOrder] = _s._engine.TradeUuid.Value;
            }

            public void RequestBars(DateTime fromEt, DateTime requestUtc)
            {
                _s.RequestBars(ref _s._barsRequest, fromEt, requestUtc,
                               (r, bars, error) => r.OnBars(requestUtc, bars, error));
            }

            public void RequestHistory(DateTime fromEt, DateTime requestUtc)
            {
                try
                {
                    _s.RequestBars(ref _s._historyRequest, fromEt, requestUtc,
                                   (r, bars, error) => r.OnHistory(requestUtc, bars));
                }
                catch (Exception ex)
                {
                    // Solo completa la base: no puede interrumpir el reloj, quizá con una posición abierta.
                    Log("velas del arranque: " + ex.GetType().Name);
                }
            }

            public void Log(string message) { OrbVwapMes.Log("OrbVwapMes: " + message, LogLevel.Warning); }
        }

        private int SignedPosition()
        {
            return Position.MarketPosition == MarketPosition.Long ? Position.Quantity
                 : Position.MarketPosition == MarketPosition.Short ? -Position.Quantity : 0;
        }

        /// <summary>
        /// Velas 1m del proveedor. Por cantidad y no por fechas: NT8 redondea las fechas a días de sesión completos.
        /// </summary>
        private void RequestBars(ref BarsRequest slot, DateTime fromEt, DateTime requestUtc,
                                 Action<LinkRecovery, List<EtBar>, string> onBars)
        {
            int minutes = (int)Math.Ceiling((requestUtc - SessionFilter.EtToUtc(fromEt)).TotalMinutes) + 5;
            if (slot != null) slot.Dispose();
            slot = new BarsRequest(Instrument, Math.Max(10, minutes))
            {
                BarsPeriod = new BarsPeriod { BarsPeriodType = BarsPeriodType.Minute, Value = 1 },
                TradingHours = BarsArray[1].TradingHours,
                MergePolicy = MergePolicy.DoNotMerge // van a bars_1m con el nombre de este contrato
            };
            slot.Request((req, code, message) =>
            {
                // Hilo del proveedor: se copia todo acá y se procesa en el de la estrategia.
                List<EtBar> bars = null;
                string error = code + " " + message;
                try
                {
                    if (code == ErrorCode.NoError && req.Bars != null)
                    {
                        bars = new List<EtBar>(req.Bars.Count);
                        for (int i = 0; i < req.Bars.Count; i++)
                            bars.Add(new EtBar(ToEt(req.Bars.GetTime(i)), req.Bars.GetOpen(i), req.Bars.GetHigh(i),
                                               req.Bars.GetLow(i), req.Bars.GetClose(i), req.Bars.GetVolume(i)));
                    }
                    TriggerCustomEvent(o =>
                    {
                        if (_recovery != null && State == State.Realtime) onBars(_recovery, bars, error);
                    }, null);
                }
                catch (Exception ex)
                {
                    // Una excepción sin capturar en este hilo cierra NinjaTrader. Se vuelve a pedir.
                    Log("OrbVwapMes: velas: " + ex.GetType().Name, LogLevel.Warning);
                }
            });
        }

        // ------------------------------------------------------------------ comandos del motor

        private void Apply(List<EngineCommand> cmds)
        {
            if (cmds == null) return;
            for (int i = 0; i < cmds.Count; i++)
            {
                EngineCommand c = cmds[i];
                string signal = c.TradeUuid.ToString("D");
                // Con el enlace de órdenes caído no se envía nada: el reloj detecta el corte en el próximo ciclo.
                if (_recovery != null && !LinkUp(false))
                {
                    if (c.Kind == EngineCommandKind.Enter) _engine.OnEntryCancelled(c.TradeUuid);
                    else if (c.Kind == EngineCommandKind.Exit) _engine.OnExitNotSent();
                    else if (c.Kind == EngineCommandKind.MoveStop) _engine.OnMoveStopNotSent();
                    Log("OrbVwapMes: orden no enviada, enlace caído: " + c.Kind + ".", LogLevel.Warning);
                    continue;
                }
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
            // Después de las órdenes, para no demorar un cierre.
            WriteHeartbeat(DateTime.UtcNow, true);
        }

        private static ExitSource ClassifyExitOrder(string orderName)
        {
            if (orderName == StopName) return ExitSource.StopLoss;
            if (orderName == TargetName) return ExitSource.ProfitTarget;
            // NT8 traduce este nombre con la interfaz en español (sin tilde, así figura en sus recursos).
            if (orderName == "Exit on session close" || orderName == "Salir al cerrar sesion") return ExitSource.SessionClose;
            if (IsOwnExit(orderName)) return ExitSource.Engine;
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

            _params = p;
            _requireDayState = _runMode != RunMode.Backtest && !IsPlayback(Account == null ? null : Account.Name);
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
                RequireDayState = _requireDayState,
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

        /// <summary>
        /// Equity para RiskGuard: cuenta real en sim/vivo; en backtest, $500 + resultado de la corrida. NaN = desconocido:
        /// sin conexión, el valor de la cuenta puede ser viejo o 0 (docs/02 §7).
        /// </summary>
        private double Equity()
        {
            // Con recuperación, siempre el último tick: tras un corte, el último cierre de 1 min puede ser anterior a él.
            bool tick = BarsInProgress == TickBip || (_recovery != null && CurrentBars[TickBip] >= 0);
            double price = tick ? Closes[TickBip][0] : CurrentBars[1] < 0 ? double.NaN : Closes[1][0];
            if (_runMode == RunMode.Backtest)
            {
                double open = Position.MarketPosition == MarketPosition.Flat
                    ? 0
                    : Position.GetUnrealizedProfitLoss(PerformanceUnit.Currency, price);
                return BacktestAccountUsd + SystemPerformance.AllTrades.TradesPerformance.Currency.CumProfit + open;
            }
            if (!_connected) return double.NaN;
            double cash = Account.Get(AccountItem.CashValue, Currency.UsDollar);
            if (!(cash > 0)) return double.NaN; // cuenta sin datos: sumarle el no realizado daría un equity falso
            // No realizado de la posición de la CUENTA, no de la estrategia: si el efectivo ya descontó un stop que la
            // estrategia todavía no procesó, la pérdida se contaría dos veces.
            int position;
            double avgPx;
            ReadAccountPosition(out position, out avgPx);
            if (position == 0) return cash;
            // Recién llenada, la cuenta puede no informar todavía el precio medio: vale el de la estrategia si coincide.
            if (!(avgPx > 0) && SignedPosition() == position) avgPx = Position.AveragePrice;
            return avgPx > 0 ? cash + (price - avgPx) * position * Instrument.MasterInstrument.PointValue : double.NaN;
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
                 IsPlayback(accountName)))
                return RunMode.Sim;
            return RunMode.Live;
        }

        /// <summary>Playback usa un BusDirectory propio y no lee day_state.json (docs/02 §1, docs/03 §3).</summary>
        private static bool IsPlayback(string accountName)
        {
            return accountName != null && accountName.StartsWith("Playback", StringComparison.Ordinal);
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
