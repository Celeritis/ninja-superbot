#region Using declarations
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Windows;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Strategies.SuperBot;
#endregion

namespace NinjaTrader.NinjaScript.AddOns
{
    /// <summary>
    /// Reconecta cuando NT8 deja de reintentar y publica <c>link.json</c> (docs/03 §4.1, docs/adr/0014). La decisión está en
    /// <see cref="LinkSupervisor"/>, testeada con xUnit. No envía órdenes, no toca estrategias y no lee ni registra
    /// credenciales: usa la conexión que ya estaba configurada y abierta en NT8.
    /// </summary>
    public class SuperBotLink : AddOnBase
    {
        private const int WriteSeconds = 10;

        private readonly ConcurrentQueue<LinkEvent> _events = new ConcurrentQueue<LinkEvent>();
        private volatile int _cycleNow; // lo lee el hilo de la interfaz antes de conectar
        private Timer _timer;
        private int _ticking;
        private string _localDir;
        private LinkSupervisor _link;
        private LinkTarget _target;
        private DateTime _nextTargetUtc = DateTime.MinValue;
        private DateTime _nextWriteUtc = DateTime.MinValue;
        private string _lastBody;
        private DateTime? _savedGaveUp;
        private ConnectOptions _options; // última conexión de la cuenta que estuvo Connected
        private LinkFileStatus? _loggedStatus;
        private string _loggedError;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "SuperBotLink";
                Description = "Reconecta tras un corte largo y publica link.json (Ninja SuperBot, docs/03 §4.1).";
            }
            else if (State == State.Configure)
            {
                if (_timer != null) return;
                _localDir = Path.Combine(Core.Globals.UserDataDir, "SuperBot");
                _savedGaveUp = LinkFiles.LoadGaveUp(_localDir);
                if (LinkFiles.StateIsBroken(_localDir)) LogOnce(LinkFiles.StateFileName + " ilegible: se ignora.");
                _link = new LinkSupervisor(DateTime.UtcNow, _savedGaveUp);
                Connection.ConnectionStatusUpdate += OnConnectionStatus;
                _timer = new Timer(_ => OnTimer(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
            else if (State == State.Terminated)
            {
                if (_timer == null) return;
                Connection.ConnectionStatusUpdate -= OnConnectionStatus;
                _timer.Dispose();
                _timer = null;
            }
        }

        /// <summary>
        /// Hilo de NT8, quizá con locks suyos tomados: solo encola. Lo procesa el reloj, en orden, sin bloquear a NT8.
        /// </summary>
        private void OnConnectionStatus(object sender, ConnectionStatusEventArgs e)
        {
            if (e == null || e.Connection == null) return;
            ConnectOptions o = e.Connection.Options;
            _events.Enqueue(new LinkEvent
            {
                Utc = DateTime.UtcNow, Connection = e.Connection, Name = o == null ? null : o.Name, Status = e.Status,
                PriceStatus = e.PriceStatus, Error = e.Error
            });
        }

        private sealed class LinkEvent
        {
            public DateTime Utc;
            public Connection Connection;
            public string Name;
            public ConnectionStatus Status;
            public ConnectionStatus PriceStatus;
            public ErrorCode Error;
        }

        private void OnTimer()
        {
            if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
            try
            {
                Step(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                LogOnce("reloj: " + ex.GetType().Name); // hilo del temporizador: sin capturar, cierra NT8
            }
            finally
            {
                Interlocked.Exchange(ref _ticking, 0);
            }
        }

        private void Step(DateTime nowUtc)
        {
            if (nowUtc >= _nextTargetUtc || nowUtc < _nextTargetUtc.AddSeconds(-WriteSeconds))
            {
                _nextTargetUtc = nowUtc.AddSeconds(WriteSeconds);
                LinkTarget t = LinkFiles.LoadTarget(_localDir);
                if (t != null)
                {
                    if (_target != null && t.Account != _target.Account) _options = null;
                    _target = t;
                }
                else if (_target != null && LinkFiles.TargetIsDisabled(_localDir))
                {
                    _target = null; // link.json queda viejo y el RPA lo descarta
                    _options = null;
                }
            }
            if (_target == null) // la estrategia nunca corrió en sim/vivo en esta PC, o deshabilitó el destino
            {
                LinkEvent drop;
                while (_events.TryDequeue(out drop)) { }
                return;
            }

            Account account = FindAccount();
            Connection own = account == null ? null : account.Connection;
            if (own != null && own.Status == ConnectionStatus.Connected && own.Options != null) _options = own.Options;

            LinkEvent e;
            while (_events.TryDequeue(out e))
            {
                if (!ReferenceEquals(e.Connection, own) && (_options == null || e.Name != _options.Name)) continue;
                if (e.Error != ErrorCode.NoError)
                    Log("SuperBotLink: NT8 informa " + e.Error + " con la conexión en " + e.Status + ".", LogLevel.Warning);
                _link.OnConnectionEvent(e.Utc, Reading(e.Status, e.PriceStatus), ToSignal(e.Error));
            }

            Connection c = CurrentConnection(own);
            LinkReading now = c == null
                ? Reading(ConnectionStatus.Disconnected, ConnectionStatus.Disconnected)
                : Reading(c.Status, c.PriceStatus);
            DateTime? heartbeat = _link.GaveUpUtc.HasValue ? LinkFiles.ReadHeartbeatTs(_target.BusDirectory) : null;
            bool connect = _link.Tick(nowUtc, now, heartbeat);
            _cycleNow = _link.CycleId;
            if (connect) Reconnect();

            if (_link.GaveUpUtc != _savedGaveUp)
            {
                BusResult saved = LinkFiles.SaveGaveUp(_localDir, _link.GaveUpUtc);
                if (saved.Ok) _savedGaveUp = _link.GaveUpUtc;
                else LogOnce(saved.Error);
            }
            Write(nowUtc, account);
        }

        private void Write(DateTime nowUtc, Account account)
        {
            int? position = null, active = null;
            if (_link.AccountReadable && account != null) ReadAccount(account, out position, out active);
            if (_loggedStatus != _link.Status)
            {
                _loggedStatus = _link.Status;
                Log("SuperBotLink: enlace " + _link.Status + ".", LogLevel.Information);
            }

            string body = _link.Body(_target.Instrument, position, active);
            bool due = nowUtc >= _nextWriteUtc || nowUtc < _nextWriteUtc.AddSeconds(-WriteSeconds);
            if (body == _lastBody && !due) return;
            string error;
            string json = _link.ToJson(nowUtc, _target.Instrument, position, active, out error);
            BusResult r = json == null
                ? BusResult.Failure(error)
                : BusWriter.WriteAtomic(_target.BusDirectory, LinkFiles.BusFileName, json);
            if (!r.Ok)
            {
                LogOnce(r.Error); // se reintenta en el próximo ciclo
                return;
            }
            _lastBody = body;
            _nextWriteUtc = nowUtc.AddSeconds(WriteSeconds);
        }

        private void Reconnect()
        {
            ConnectOptions options = _options;
            int attempt = _link.Attempts;
            int cycle = _link.CycleId;
            DateTime askedUtc = DateTime.UtcNow;
            if (options == null)
            {
                LogOnce("no se conoce la conexión de la cuenta: hay que conectarla a mano.");
                return;
            }
            Log("SuperBotLink: reconectando, intento " + attempt + ".", LogLevel.Warning);
            Application app = Application.Current;
            if (app == null) return;
            // En el hilo de la interfaz, como el menú Conexiones: NT8 puede necesitar mostrar su ventana de inicio de sesión.
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    // La interfaz estuvo ocupada, la serie terminó o hay un evento sin procesar: decide el próximo ciclo.
                    if (_cycleNow != cycle || !_events.IsEmpty || Math.Abs((DateTime.UtcNow - askedUtc).TotalSeconds) > 10) return;
                    lock (Connection.Connections)
                    {
                        foreach (Connection c in Connection.Connections)
                            if (c.Options != null && c.Options.Name == options.Name && c.Status != ConnectionStatus.Disconnected)
                                return; // ya está conectando o conectada
                    }
                    Connection.Connect(options);
                }
                catch (Exception ex)
                {
                    LogOnce("Connect: " + ex.GetType().Name);
                }
            }));
        }

        /// <summary>
        /// La conexión vigente con el nombre de la de la cuenta: tras reconectar, Account.Connection puede ser la vieja hasta
        /// que NT8 termina de iniciar sesión.
        /// </summary>
        private Connection CurrentConnection(Connection own)
        {
            if (_options == null) return own;
            Connection last = null;
            lock (Connection.Connections)
            {
                foreach (Connection c in Connection.Connections)
                    if (c.Options != null && c.Options.Name == _options.Name &&
                        (last == null || last.Status == ConnectionStatus.Disconnected)) last = c;
            }
            return last ?? own;
        }

        private Account FindAccount()
        {
            lock (Account.All)
            {
                foreach (Account a in Account.All)
                    if (a.Name == _target.Account) return a;
            }
            return null;
        }

        private void ReadAccount(Account account, out int? position, out int? active)
        {
            position = null;
            active = null;
            int orders = 0, net = 0;
            lock (account.Orders)
            {
                // Unknown es terminal para NT8, pero no confirma que la orden haya muerto.
                foreach (Order o in account.Orders)
                    if (o.Instrument.FullName == _target.NtInstrument &&
                        (o.OrderState == OrderState.Unknown || !Order.IsTerminalState(o.OrderState))) orders++;
            }
            lock (account.Positions)
            {
                foreach (Position p in account.Positions)
                    if (p.Instrument.FullName == _target.NtInstrument && p.MarketPosition != MarketPosition.Flat)
                        net += p.MarketPosition == MarketPosition.Long ? p.Quantity : -p.Quantity;
            }
            position = net;
            active = orders;
        }

        private static LinkReading Reading(ConnectionStatus orders, ConnectionStatus prices)
        {
            return new LinkReading
            {
                Orders = ToLink(orders), Prices = ToLink(prices), Closed = orders == ConnectionStatus.Disconnected
            };
        }

        private static LinkState ToLink(ConnectionStatus s)
        {
            if (s == ConnectionStatus.Connected) return LinkState.Connected;
            return s == ConnectionStatus.Connecting ? LinkState.Connecting : LinkState.Down;
        }

        private static LinkSignal ToSignal(ErrorCode e)
        {
            if (e == ErrorCode.Panic) return LinkSignal.Panic;
            if (e == ErrorCode.LoginExpired) return LinkSignal.LoginExpired;
            return e == ErrorCode.UserAbort ? LinkSignal.UserAbort : LinkSignal.None;
        }

        private void LogOnce(string message)
        {
            if (message == _loggedError) return;
            _loggedError = message;
            Log("SuperBotLink: " + message, LogLevel.Warning);
        }
    }
}
