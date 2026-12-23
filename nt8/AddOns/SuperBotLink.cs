#region Using declarations
using System;
using System.Collections.Generic;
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

        private readonly object _sync = new object();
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

        private void OnConnectionStatus(object sender, ConnectionStatusEventArgs e)
        {
            try
            {
                lock (_sync)
                {
                    if (_target == null || e.Connection == null) return;
                    Account account = FindAccount();
                    bool mine = account != null && ReferenceEquals(account.Connection, e.Connection);
                    if (!mine && (_options == null || e.Connection.Options == null || e.Connection.Options.Name != _options.Name))
                        return;
                    _link.OnConnectionEvent(DateTime.UtcNow, ToLink(e.Status), ToLink(e.PriceStatus), ToSignal(e.Error));
                }
            }
            catch (Exception ex)
            {
                LogOnce("conexión: " + ex.GetType().Name); // hilo de NT8: no puede salir una excepción
            }
        }

        private void OnTimer()
        {
            if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
            try
            {
                lock (_sync) Step(DateTime.UtcNow);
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
            }
            if (_target == null) return; // la estrategia nunca corrió en sim/vivo en esta PC

            Account account = FindAccount();
            Connection c = account == null ? null : account.Connection;
            LinkState orders = c == null ? LinkState.Down : ToLink(c.Status);
            LinkState prices = c == null ? LinkState.Down : ToLink(c.PriceStatus);
            if (orders == LinkState.Connected && c.Options != null) _options = c.Options;

            DateTime? heartbeat = _link.GaveUpUtc.HasValue ? LinkFiles.ReadHeartbeatTs(_target.BusDirectory) : null;
            if (_link.Tick(nowUtc, orders, prices, heartbeat)) Reconnect();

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
            if (_link.OrdersConnected && account != null) ReadAccount(account, out position, out active);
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
