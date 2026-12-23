// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §7.1, docs/adr/0011.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>La cuenta real en el instrumento, leída en un solo paso.</summary>
    public sealed class AccountReading
    {
        /// <summary>Contratos de la cuenta, con signo.</summary>
        public int Position;
        /// <summary>Posición interna de la Strategy en NT8, con signo.</summary>
        public int StrategyPosition;
        /// <summary>Órdenes sin estado terminal, sin contar las de cierre propias.</summary>
        public List<ActiveOrder> Orders = new List<ActiveOrder>();
        /// <summary>Órdenes de cierre propias sin estado terminal.</summary>
        public int CloseOrders;
        /// <summary>Ninguna orden está en un estado de transición (enviada, cambiando, cancelándose, desconocida).</summary>
        public bool Settled = true;
    }

    /// <summary>Ejecución que cerró el trade, encontrada en la cuenta.</summary>
    public sealed class ExitFill
    {
        public string ExecutionId;
        public double Price;
        public DateTime TimeUtc;
        public double CommissionUsd;
        public ExitSource Source;
    }

    /// <summary>Lo que <see cref="LinkRecovery"/> necesita de NT8. Todo en el hilo de la estrategia.</summary>
    public interface IRecoveryHost
    {
        /// <summary>Lee el enlace en la conexión. Las dos propiedades siguientes no cambian hasta la próxima llamada.</summary>
        void RefreshLink();
        LinkState OrdersLink { get; }
        LinkState PricesLink { get; }
        /// <param name="tradeUuid">Trade cuyo bracket se reconoce como stop y target; el resto son otras órdenes.</param>
        /// <returns>null si la consulta falló.</returns>
        AccountReading ReadAccount(Guid? tradeUuid);
        /// <returns>La ejecución completa que cerró el trade, o null.</returns>
        ExitFill FindExitFill(Guid tradeUuid);
        /// <summary>El motor ya registró esa ejecución: si después llega su evento, se ignora.</summary>
        void OnExitFillUsed(string executionId);
        /// <summary>La vela 1m que cierra a esa hora ET pertenece a una sesión abierta de la plantilla.</summary>
        bool IsTradingMinute(DateTime closeEt);
        /// <summary>Pide cancelar las órdenes activas del instrumento, salvo las de cierre propias.</summary>
        void CancelOrders();
        /// <param name="managed">
        /// La posición es la de la Strategy: cerrarla con su propia salida mantiene en cero la posición interna de NT8.
        /// </param>
        void ClosePosition(int position, bool managed);
        /// <summary>Pide velas 1m desde <paramref name="fromEt"/>. La respuesta vuelve por <see cref="LinkRecovery.OnBars"/>.</summary>
        void RequestBars(DateTime fromEt, DateTime requestUtc);
        /// <summary>
        /// Igual que <see cref="RequestBars"/>, en un pedido independiente. La respuesta vuelve por
        /// <see cref="LinkRecovery.OnHistory"/>.
        /// </summary>
        void RequestHistory(DateTime fromEt, DateTime requestUtc);
        void Log(string message);
    }

    /// <summary>
    /// Recuperación ante cortes: une <see cref="LinkGuard"/>, <see cref="AccountReconciler"/>, <see cref="BarRecovery"/> y
    /// <see cref="SafeClose"/> con el motor. Solo sim/vivo. No es thread-safe (hilo de la estrategia).
    /// <para>Ciclo de ~1 s: <see cref="Observe"/>, después el reloj del motor y por último <see cref="Step"/>.</para>
    /// </summary>
    public sealed class LinkRecovery
    {
        /// <summary>Lecturas seguidas que contradicen al motor antes de cerrar: un fill puede estar a medio informar.</summary>
        public const int MismatchReads = 2;
        /// <summary>Lecturas a la espera de la ejecución de salida con la cuenta ya plana.</summary>
        public const int FillReads = 5;
        /// <summary>Cierres seguros con órdenes enviadas por día: si la posición reaparece más veces, algo externo la abre.</summary>
        public const int MaxClosesPerDay = 3;
        /// <summary>Cierres seguros iniciados por día, también los que solo cancelan: algo externo repone la orden.</summary>
        public const int MaxCloseStartsPerDay = 10;
        /// <summary>Segundos tras cerrar un minuto antes de pedirlo: el proveedor puede tardar en publicarlo.</summary>
        public const int BarSettleSec = 2;
        /// <summary>Intentos de cierre con la salida de la Strategy; los siguientes van por la cuenta.</summary>
        public const int ManagedCloseAttempts = 2;

        /// <summary>Plazo de cada pedido de velas del arranque. No condiciona la operación.</summary>
        public static readonly TimeSpan HistoryRetry = TimeSpan.FromSeconds(60);
        public const int MaxHistoryAttempts = 10;

        private readonly OrbEngine _engine;
        private readonly IRecoveryHost _host;
        private readonly LinkGuard _guard;
        private readonly OrbParams _p;
        private readonly bool _live;
        private readonly Func<DateTime> _utcNow;

        private DateTime _lastObserveUtc = DateTime.MinValue;
        private DateTime? _lastBarUtc;
        private DateTime? _lastTickUtc;
        private double _lastTickPx;

        private int _cutId = -1;
        private bool _resumed;          // cuenta comprobada y el motor gestiona con precio
        private bool _wasOk;
        private int _mismatches;
        private DateTime? _unsettledSince;
        private DateTime? _leftoverSince;
        private Guid? _tradeInCut;      // trade abierto en algún momento de este corte

        private SafeClose _close;
        private bool _closeFailed;
        private int _flatReads;
        private int _fillReads;
        private int _closeAttempts;
        private int _closesToday;
        private int _closeStartsToday;
        private DateTime? _phantomSince; // cuenta y motor planos, posición interna de NT8 distinta de cero
        private bool _phantomLocked;
        private int _lostExitReads;     // lecturas seguidas sin rastro de una salida pedida
        private Guid? _resentExit;      // trade cuya salida perdida ya se reenvió una vez
        private bool _unsettledPosition; // la última lectura sin asentar tenía posición
        private bool _closeCounted;
        private DateTime? _priceMismatchTick;
        private bool _watch;            // hubo un cierre seguro: una entrada tardía se cierra igual
        private DateTime _dayEt = DateTime.MinValue;
        private bool _limitLocked;

        private DateTime _nextBarsUtc = DateTime.MinValue;
        private string _missing;

        private bool _historyPending = true;
        private int _historyAttempts;
        private DateTime _nextHistoryUtc = DateTime.MinValue;
        private DateTime _historyRequestUtc;

        /// <param name="utcNow">Reloj UTC para la comprobación previa a cada entrada.</param>
        public LinkRecovery(OrbEngine engine, IRecoveryHost host, OrbParams p, RunMode mode, Func<DateTime> utcNow)
        {
            if (engine == null) throw new ArgumentNullException("engine");
            if (host == null) throw new ArgumentNullException("host");
            if (p == null) throw new ArgumentNullException("p");
            if (utcNow == null) throw new ArgumentNullException("utcNow");
            _engine = engine;
            _host = host;
            _p = p;
            _live = mode == RunMode.Live;
            _utcNow = utcNow;
            _guard = new LinkGuard(p.LastEntryEt);
            _engine.EntryGate = AllowEntry;
            _engine.OnLinkCut(); // estado inicial: CORTE
        }

        public LinkPhase Phase { get { return _guard.Phase; } }
        public bool Closing { get { return _close != null || _closeFailed; } }
        public LinkGuard Guard { get { return _guard; } }

        // ------------------------------------------------------------------ mercado

        /// <summary>
        /// Llamar antes de pasarle al motor una vela o un tick: tras una pausa de la PC o una caída, esos eventos pueden
        /// llegar antes que el reloj y el motor los tomaría por buenos.
        /// </summary>
        public void BeforeMarketEvent(DateTime nowUtc)
        {
            _host.RefreshLink();
            bool gap = _lastObserveUtc != DateTime.MinValue && nowUtc - _lastObserveUtc > LinkLimits.Frozen;
            bool down = _host.OrdersLink != LinkState.Connected || _host.PricesLink != LinkState.Connected;
            bool managing = _guard.Phase == LinkPhase.Ok || (_engine.Position != 0 && _engine.TradeLink == TradeLink.Live);
            if (gap || (down && managing)) Observe(nowUtc);
        }

        public void OnBarReceived(DateTime nowUtc) { _lastBarUtc = nowUtc; }

        public void OnTickReceived(DateTime nowUtc, double price)
        {
            _lastTickUtc = nowUtc;
            _lastTickPx = price;
        }

        // ------------------------------------------------------------------ ciclo

        /// <summary>Evalúa los signos de corte y le pasa al motor el estado del enlace. No envía órdenes.</summary>
        public void Observe(DateTime nowUtc)
        {
            _lastObserveUtc = nowUtc;
            _host.RefreshLink();
            _guard.Update(Sample(nowUtc));
            SyncEngine();
        }

        /// <summary>Comprobaciones, cierre seguro y pedido de velas. Llamar después de <see cref="Observe"/>.</summary>
        /// <param name="startupActive">Rige la regla de la posición al arrancar (docs/02 §7): no se compara la cuenta.</param>
        public List<EngineCommand> Step(DateTime nowUtc, double equityUsd, bool startupActive)
        {
            var cmds = new List<EngineCommand>();
            DateTime nowEt = SessionFilter.UtcToEt(nowUtc);
            if (nowEt.Date != _dayEt)
            {
                _dayEt = nowEt.Date;
                _closesToday = 0;
                _closeStartsToday = 0;
                _limitLocked = false;
            }
            if (!startupActive) StepAccount(nowUtc, nowEt, equityUsd, cmds);
            if (_guard.CutLimitReached && !_limitLocked && !Closing && _engine.Position == 0 && !_engine.HasPendingEntry)
            {
                _limitLocked = true;
                _engine.OnLinkLock(StateReason.Disconnected, "Tercer corte en la ventana de entrada.");
            }
            StepBars(nowUtc);
            StepHistory(nowUtc);
            return cmds;
        }

        private LinkSample Sample(DateTime nowUtc)
        {
            DateTime nowEt = SessionFilter.UtcToEt(nowUtc);
            DateTime? open = null;
            if (nowEt.TimeOfDay >= SessionFilter.RthOpenEt && nowEt.TimeOfDay < PreMarketLevels.RthCloseEt &&
                _host.IsTradingMinute(FloorMinute(nowEt).AddMinutes(1)))
                open = SessionFilter.EtToUtc(nowEt.Date + SessionFilter.RthOpenEt);
            return new LinkSample
            {
                NowUtc = nowUtc, Orders = _host.OrdersLink, Prices = _host.PricesLink,
                LastBarUtc = _lastBarUtc, LastTickUtc = _lastTickUtc, RthOpenUtc = open
            };
        }

        private bool AllowEntry(DateTime signalCloseUtc)
        {
            _host.RefreshLink();
            bool ok = _guard.AllowEntry(Sample(_utcNow()), signalCloseUtc);
            SyncEngine();
            // Con la posición interna de NT8 desfasada, la entrada abriría otra cantidad.
            return ok && !Closing && !_phantomSince.HasValue;
        }

        private void SyncEngine()
        {
            if (_guard.CutId != _cutId)
            {
                _cutId = _guard.CutId;
                _wasOk = false;
                _resumed = false;
                _mismatches = 0;
                _unsettledSince = null;
                _leftoverSince = null;
                _priceMismatchTick = null;
                _lostExitReads = 0;
                _tradeInCut = null;
                _missing = null;
                _nextBarsUtc = DateTime.MinValue;
                _engine.OnLinkCut();
                _host.Log("Enlace: CORTE por " + _guard.Cause + " a las " + _guard.CutStartUtc.ToString("HH:mm:ss") + " UTC.");
            }
            if (_engine.TradeUuid.HasValue) _tradeInCut = _engine.TradeUuid;

            if (_guard.Phase == LinkPhase.Ok)
            {
                if (_wasOk) return;
                _wasOk = true;
                _engine.OnLinkRestored(SessionFilter.UtcToEt(_guard.OkSinceUtc));
                _host.Log("Enlace: OK a los " + (int)(_guard.OkSinceUtc - _guard.CutStartUtc).TotalSeconds + " s del corte por " +
                          _guard.Cause + ".");
                return;
            }
            if (!_guard.BarsVerified) _engine.SuspendBars();
            if (!_guard.AccountVerified)
            {
                _resumed = false;
                _engine.HoldTrade();
            }
            else if (_resumed && !_guard.LinkBackUtc.HasValue)
            {
                _resumed = false; // otra vez sin precio: se vuelve a comparar la cuenta en cada ciclo
                _engine.OnTradeWithoutPrice();
            }
        }

        // ------------------------------------------------------------------ cuenta y órdenes (pasos 1 y 2)

        private void StepAccount(DateTime nowUtc, DateTime nowEt, double equityUsd, List<EngineCommand> cmds)
        {
            if (Closing)
            {
                StepClose(nowUtc);
                return;
            }
            bool exposed = _engine.Position != 0 || _engine.HasPendingEntry;
            if (_guard.Phase == LinkPhase.Ok)
            {
                if (!exposed) WatchFlat(nowUtc);
                else WatchExit(nowUtc);
                return;
            }
            // 15:50 con la verificación en curso: directo al cierre seguro.
            if (exposed && !_guard.AccountVerified && nowEt.TimeOfDay >= _p.FlatEt)
            {
                StartClose(nowUtc, ExitReason.FlatEod);
                return;
            }
            if (exposed && _guard.AccountDeadlineExpired)
            {
                LockAndClose(nowUtc, StateReason.Disconnected, "Cuenta sin comprobar en 60 s con posición o entrada pendiente.");
                return;
            }
            if (_host.OrdersLink != LinkState.Connected)
            {
                // Esperas que dependen de la cuenta: sin enlace no corren, y la cancelación se vuelve a pedir.
                if (!_unsettledPosition) _unsettledSince = null;
                _leftoverSince = null;
                _lostExitReads = 0;
            }
            if (!exposed) _resumed = false; // el trade retomado se cerró: se comprueba la cuenta plana hasta volver a OK
            if (exposed) _unsettledSince = null; // con trade o entrada rige el plazo de LinkGuard
            if (_host.OrdersLink != LinkState.Connected || !_guard.CanCheckAccount) return;
            if (_resumed)
            {
                WatchExit(nowUtc);
                return;
            }
            Reconcile(nowUtc, nowEt, equityUsd, cmds);
        }

        private void Reconcile(DateTime nowUtc, DateTime nowEt, double equityUsd, List<EngineCommand> cmds)
        {
            AccountReading a = _host.ReadAccount(_engine.TradeUuid ?? _tradeInCut);
            if (a == null || !a.Settled || a.CloseOrders > 0)
            {
                Unsettled(nowUtc);
                _lostExitReads = 0;
                if (a != null) _unsettledPosition = a.Position != 0;
                bool flat = _engine.Position == 0 && !_engine.HasPendingEntry;
                if (flat && a != null && (a.Position != 0 || a.Orders.Count > 0 || a.CloseOrders > 0) &&
                    nowUtc - _unsettledSince.Value >= LinkLimits.AccountDeadline)
                    LockAndClose(nowUtc, StateReason.OrderRejected, "Posición u órdenes sin asentar en 60 s con el motor plano.");
                return;
            }
            _unsettledPosition = false;
            // Una salida propia puede figurar llena antes de que la posición lo refleje: reenviarla abriría una inversa.
            // Otra posición que la del motor es una contradicción y sigue la tabla.
            if (_engine.ExitRequested && a.Position != 0 && a.Position == _engine.Position)
            {
                bool filled = _host.FindExitFill(_engine.TradeUuid.Value) != null;
                _lostExitReads = filled ? 0 : _lostExitReads + 1;
                if (_lostExitReads < MismatchReads)
                {
                    Unsettled(nowUtc);
                    return;
                }
                if (_resentExit == _engine.TradeUuid)
                {
                    LockAndClose(nowUtc, StateReason.Disconnected, "La salida se perdió dos veces: cierre seguro.");
                    return;
                }
                _guard.AccountRevoked();
                _engine.HoldTrade();
            }
            else
            {
                _lostExitReads = 0;
            }
            // El trade se cerró durante el corte y quedó viva la otra pata del bracket (OCO local).
            bool leftover = _engine.Position == 0 && !_engine.HasPendingEntry && a.Position == 0 && _tradeInCut.HasValue &&
                            a.Orders.Count == 1 && a.Orders[0].Kind != ProtectionKind.Other;
            if (leftover && (!_leftoverSince.HasValue || nowUtc - _leftoverSince.Value < LinkLimits.AccountDeadline))
            {
                if (!_leftoverSince.HasValue)
                {
                    _leftoverSince = nowUtc;
                    _host.CancelOrders();
                }
                _guard.AccountRevoked();
                return;
            }

            ExitFill fill = _engine.TradeUuid.HasValue && a.Position == 0 ? _host.FindExitFill(_engine.TradeUuid.Value) : null;
            // Precio posterior a la vuelta de los datos; uno anterior puede ser el último del corte.
            double? price = _guard.LinkBackUtc.HasValue && _lastTickUtc.HasValue && _lastTickUtc.Value >= _guard.LinkBackUtc.Value
                ? _lastTickPx
                : (double?)null;
            ReconcileResult r = Evaluate(a, fill, price);

            if (r.Action == ReconcileAction.CloseAndLock)
            {
                _guard.AccountRevoked();
                if (price.HasValue && Evaluate(a, fill, null).Action != ReconcileAction.CloseAndLock)
                {
                    // Solo contradice el precio: la segunda lectura tiene que ser de otro tick.
                    if (_mismatches > 0 && _priceMismatchTick == _lastTickUtc) return;
                    _priceMismatchTick = _lastTickUtc;
                }
                if (++_mismatches >= MismatchReads) LockAndClose(nowUtc, r.LockReason, r.Detail);
                return;
            }
            _mismatches = 0;
            if (r.Action == ReconcileAction.RegisterExit)
            {
                _guard.AccountRevoked();
                RegisterExit(fill, cmds);
                return; // la cuenta se vuelve a leer en el próximo ciclo, ya con el motor plano
            }
            // Con la posición interna de NT8 distinta, una entrada o una salida gestionada abriría otra cantidad.
            if (_engine.Position == 0) CheckPhantom(nowUtc, a);
            if (a.StrategyPosition != _engine.Position)
            {
                Unsettled(nowUtc);
                return;
            }
            _unsettledSince = null;
            _leftoverSince = null;
            if (_lostExitReads > 0) _resentExit = _engine.TradeUuid; // recién acá se libera la salida perdida
            _lostExitReads = 0;
            _guard.AccountPassed();
            if (r.Action == ReconcileAction.Hold)
            {
                _engine.OnTradeWithoutPrice();
                return;
            }
            _resumed = r.Action == ReconcileAction.Resume;
            cmds.AddRange(_engine.OnTradeResumed(price ?? 0, nowEt, equityUsd));
            if (_resumed) _host.Log("Enlace: trade retomado a " + price + ".");
        }

        private ReconcileResult Evaluate(AccountReading a, ExitFill fill, double? price)
        {
            return AccountReconciler.Evaluate(
                new EngineView
                {
                    Position = _engine.Position, StopPx = _engine.StopPx, TargetPx = _engine.TargetPx,
                    PendingEntry = _engine.HasPendingEntry
                },
                new AccountView { Position = a.Position, Orders = a.Orders, ExitFillFound = fill != null, Price = price },
                !(_live && _guard.OrdersWereDown), _p.TickSize);
        }

        /// <summary>
        /// Con la cuenta y el motor planos, la posición interna de NT8 tiene que volver a cero cuando llega la ejecución.
        /// Si a los 60 s no volvió, ninguna orden gestionada es segura: LOCKED hasta reiniciar la estrategia.
        /// </summary>
        private void CheckPhantom(DateTime nowUtc, AccountReading a)
        {
            if (a.StrategyPosition == 0)
            {
                _phantomSince = null;
                if (_phantomLocked) _engine.OnPhantomCleared();
                _phantomLocked = false;
                return;
            }
            if (a.Position != 0) return;
            if (!_phantomSince.HasValue) _phantomSince = nowUtc;
            if (_phantomLocked || nowUtc - _phantomSince.Value < LinkLimits.AccountDeadline) return;
            _phantomLocked = true;
            _watch = true; // el cierre de sesión de NT8 puede abrir una inversa: se cierra
            _engine.OnPhantomPosition(a.StrategyPosition);
        }

        private void Unsettled(DateTime nowUtc)
        {
            _guard.AccountRevoked();
            _mismatches = 0;
            if (!_unsettledSince.HasValue) _unsettledSince = nowUtc;
        }

        private void RegisterExit(ExitFill fill, List<EngineCommand> cmds)
        {
            _host.OnExitFillUsed(fill.ExecutionId);
            _host.Log("Enlace: el trade se cerró durante el corte (" + fill.Source + ").");
            cmds.AddRange(_engine.OnExitFilled(fill.Price, SessionFilter.UtcToEt(fill.TimeUtc), fill.TimeUtc, fill.CommissionUsd,
                                               fill.Source));
        }

        // ------------------------------------------------------------------ cierre seguro

        private void LockAndClose(DateTime nowUtc, StateReason reason, string detail)
        {
            _engine.OnLinkLock(reason, detail);
            StartClose(nowUtc, ExitReason.RiskFlatten);
        }

        private void StartClose(DateTime nowUtc, ExitReason reason)
        {
            _mismatches = 0;
            _unsettledSince = null;
            _resumed = false;
            _flatReads = 0;
            _fillReads = 0;
            _closeAttempts = 0;
            _closeCounted = false;
            _watch = true;
            _engine.OnSafeCloseStarted(reason);
            if (_closesToday >= MaxClosesPerDay || ++_closeStartsToday > MaxCloseStartsPerDay)
            {
                _closeFailed = true;
                _engine.OnSafeCloseFailed();
                return;
            }
            _close = new SafeClose();
            StepClose(nowUtc);
        }

        private void StepClose(DateTime nowUtc)
        {
            AccountReading a = _host.ReadAccount(_engine.TradeUuid ?? _tradeInCut);
            var snap = new AccountSnapshot { OrdersConnected = a != null && _host.OrdersLink == LinkState.Connected };
            if (a != null)
            {
                snap.Position = a.Position;
                snap.ActiveOrders = a.Orders.Count;
                snap.ActiveCloseOrders = a.CloseOrders;
            }
            if (_close != null)
            {
                SafeCloseAction act = _close.Step(nowUtc, snap);
                switch (act.Kind)
                {
                    case SafeCloseActionKind.CancelOrders:
                        _host.CancelOrders();
                        return;
                    case SafeCloseActionKind.ClosePosition:
                        _host.ClosePosition(act.Position, a.StrategyPosition == act.Position && _closeAttempts < ManagedCloseAttempts);
                        _closeAttempts++;
                        if (!_closeCounted) _closesToday++;
                        _closeCounted = true;
                        return;
                    case SafeCloseActionKind.Exhausted:
                        _close = null;
                        _closeFailed = true;
                        _engine.OnSafeCloseFailed();
                        return;
                    case SafeCloseActionKind.None:
                        if (!_close.Finished) return;
                        break; // Done en un paso anterior: falta la ejecución
                }
            }
            else
            {
                // Agotado: no se envían más órdenes, pero alguien puede haber cerrado (ATI o a mano).
                bool flat = snap.OrdersConnected && snap.Position == 0 && snap.ActiveOrders == 0 && snap.ActiveCloseOrders == 0;
                _flatReads = flat ? _flatReads + 1 : 0;
                if (_flatReads < SafeClose.StableReads) return;
            }
            if (!snap.OrdersConnected) return;
            if (snap.Position != 0 || snap.ActiveOrders > 0 || snap.ActiveCloseOrders > 0)
            {
                // Se leyó plana y la posición o una orden reapareció antes de terminar: otro cierre.
                StartClose(nowUtc, ExitReason.RiskFlatten);
                return;
            }
            // Recién reconectada, la cuenta puede figurar plana sin estarlo: se da por terminado a los 15 s estable.
            if (_guard.CanCheckAccount) FinishClose();
        }

        private void FinishClose()
        {
            if (_engine.TradeUuid.HasValue)
            {
                ExitFill fill = _host.FindExitFill(_engine.TradeUuid.Value);
                if (fill == null && ++_fillReads < FillReads) return;
                if (fill != null) RegisterExit(fill, new List<EngineCommand>()); // plano: no genera órdenes
            }
            _close = null;
            _closeFailed = false;
            _engine.OnSafeCloseDone();
            _host.Log("Enlace: cierre seguro terminado, cuenta plana.");
            if (_guard.Phase == LinkPhase.Ok) return;
            // La cuenta se vuelve a comprobar con el motor ya plano.
            _tradeInCut = null;
        }

        /// <summary>
        /// Con el motor gestionando, una salida pedida que no figura activa ni ejecutada dejaría al trade sin time stop,
        /// 15:50, RiskGuard ni LOCK: cierre seguro. Se confirma con más lecturas porque acá los eventos sí llegan.
        /// </summary>
        private void WatchExit(DateTime nowUtc)
        {
            if (!_engine.ExitRequested || !_engine.TradeUuid.HasValue || _host.OrdersLink != LinkState.Connected)
            {
                _lostExitReads = 0;
                return;
            }
            AccountReading a = _host.ReadAccount(_engine.TradeUuid);
            if (a == null || !a.Settled || a.CloseOrders > 0 || a.Position != _engine.Position ||
                _host.FindExitFill(_engine.TradeUuid.Value) != null)
            {
                _lostExitReads = 0;
                return;
            }
            if (++_lostExitReads < FillReads) return;
            _lostExitReads = 0;
            LockAndClose(nowUtc, StateReason.Disconnected, "Salida pedida sin rastro en la cuenta: cierre seguro.");
        }

        /// <summary>Una entrada que se llena después del cierre y del LOCKED se cierra igual (docs/02 §7.1).</summary>
        private void WatchFlat(DateTime nowUtc)
        {
            AccountReading a = _host.ReadAccount(null);
            if (a != null) CheckPhantom(nowUtc, a);
            if (!_watch || a == null || a.Position == 0 || a.CloseOrders > 0)
            {
                _mismatches = 0;
                return;
            }
            if (++_mismatches >= MismatchReads)
                LockAndClose(nowUtc, StateReason.OrderRejected, "Posición " + a.Position + " en la cuenta después del cierre.");
        }

        // ------------------------------------------------------------------ velas (paso 3)

        private void StepBars(DateTime nowUtc)
        {
            if (_guard.Phase == LinkPhase.Ok || _guard.BarsVerified || !_guard.LinkBackUtc.HasValue) return;
            if (_nextBarsUtc > nowUtc + LinkLimits.BarsRetry) _nextBarsUtc = nowUtc; // reloj corregido hacia atrás
            // El minuto en que volvieron los datos llegó incompleto: se pide una vez cerrado.
            DateTime firstUseful = FloorMinute(_guard.LinkBackUtc.Value).AddMinutes(1);
            if (nowUtc < _nextBarsUtc || nowUtc < firstUseful || nowUtc.Second < BarSettleSec) return;
            _nextBarsUtc = nowUtc + LinkLimits.BarsRetry;
            DateTime gapEt = SessionFilter.UtcToEt(_guard.GapStartUtc);
            DateTime openEt = SessionFilter.UtcToEt(nowUtc).Date + SessionFilter.RthOpenEt;
            _host.RequestBars(FloorMinute(gapEt < openEt ? gapEt : openEt), nowUtc);
        }

        /// <summary>
        /// Inicio (18:00 ET) de la sesión de CME anterior a la que está en curso, sin contar días sin mercado.
        /// </summary>
        private DateTime PreviousSessionStart(DateTime nowEt)
        {
            DateTime day = nowEt.AddHours(6).Date; // desde las 18:00 rige la sesión del día siguiente
            int found = 0;
            for (int i = 0; i < 10; i++, day = day.AddDays(-1))
                if (_host.IsTradingMinute(day.AddHours(12)) && ++found == 2) break; // también abre al mediodía con cierre temprano
            return day.AddHours(-6);
        }

        // ------------------------------------------------------------------ velas del arranque

        /// <summary>
        /// Una vez por arranque, ya con el enlace en OK, pide la sesión en curso y la anterior para completar
        /// <c>bars_1m</c>. Va aparte del paso 3 para no demorar el rearme.
        /// </summary>
        private void StepHistory(DateTime nowUtc)
        {
            if (!_historyPending || _guard.Phase != LinkPhase.Ok) return;
            if (_nextHistoryUtc > nowUtc + HistoryRetry) _nextHistoryUtc = nowUtc; // reloj corregido hacia atrás
            if (nowUtc < _nextHistoryUtc || nowUtc.Second < BarSettleSec) return;
            if (++_historyAttempts > MaxHistoryAttempts)
            {
                _historyPending = false;
                _host.Log("Velas del arranque: sin respuesta útil del proveedor; pueden faltar velas en la base.");
                return;
            }
            _nextHistoryUtc = nowUtc + HistoryRetry;
            _historyRequestUtc = nowUtc;
            _host.RequestHistory(PreviousSessionStart(SessionFilter.UtcToEt(nowUtc)), nowUtc);
        }

        /// <summary>Respuesta de <see cref="IRecoveryHost.RequestHistory"/>; <paramref name="bars"/> null si falló.</summary>
        public void OnHistory(DateTime requestUtc, IList<EtBar> bars)
        {
            // Con el enlace cortado la respuesta puede estar trunca: se vuelve a pedir al recuperarse.
            if (!_historyPending || requestUtc != _historyRequestUtc || bars == null || _guard.Phase != LinkPhase.Ok) return;
            DateTime requestEt = SessionFilter.UtcToEt(requestUtc);
            DateTime startEt = PreviousSessionStart(requestEt);
            SortedDictionary<DateTime, EtBar> closed = BarRecovery.Closed(bars, requestEt);
            var send = new List<EtBar>();
            foreach (EtBar b in closed.Values) if (b.CloseEt > startEt) send.Add(b);
            if (send.Count == 0) return;
            _historyPending = false;
            _engine.ResendBars(send);

            int missing = 0;
            for (DateTime day = startEt.AddHours(6); day <= requestEt.Date; day = day.AddDays(1))
                for (DateTime t = day + SessionFilter.RthOpenEt; t < day + PreMarketLevels.RthCloseEt; )
                {
                    t = t.AddMinutes(1);
                    if (t <= requestEt && !closed.ContainsKey(t) && _host.IsTradingMinute(t)) missing++;
                }
            _host.Log("Velas del arranque: " + send.Count + " enviadas" + (missing > 0 ? "; faltan " + missing + " de RTH." : "."));
        }

        /// <summary>Respuesta de <see cref="IRecoveryHost.RequestBars"/>; <paramref name="bars"/> null si falló.</summary>
        public void OnBars(DateTime requestUtc, IList<EtBar> bars, string error)
        {
            if (_guard.Phase == LinkPhase.Ok || _guard.BarsVerified || !_guard.LinkBackUtc.HasValue) return;
            if (requestUtc < _guard.LinkBackUtc.Value) return; // pedido anterior a otra caída
            if (bars == null)
            {
                Missing("el proveedor no respondió (" + error + ").");
                return;
            }
            DateTime requestEt = SessionFilter.UtcToEt(requestUtc);
            DateTime gapEt = SessionFilter.UtcToEt(_guard.GapStartUtc);
            DateTime backEt = SessionFilter.UtcToEt(_guard.LinkBackUtc.Value);
            BarRecoveryResult r = BarRecovery.Check(bars, requestEt, gapEt, backEt < gapEt ? gapEt : backEt, _host.IsTradingMinute);
            if (!r.Complete)
            {
                Missing(r.Missing);
                return;
            }
            if (!_guard.BarsPassed(requestUtc)) return;
            _engine.OnBarsRecovered(r.Bars, gapEt, backEt, requestEt);
            _host.Log("Enlace: velas recuperadas hasta las " + requestEt.ToString("HH:mm") + " ET.");
        }

        private void Missing(string what)
        {
            if (what == _missing) return;
            _missing = what;
            _host.Log("Enlace: velas del corte incompletas: " + what);
        }

        private static DateTime FloorMinute(DateTime t)
        {
            return new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute, t.Kind);
        }
    }
}
