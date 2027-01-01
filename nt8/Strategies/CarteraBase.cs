#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Base de las tres partes de la cartera (docs/adr/0017): serie única de 1 minuto, hora en UTC y registro de
    /// ejecuciones. Opera en backtest y, desde la autorización de René del 01/01/2027, en demo: solo en la cuenta simulada de
    /// su parte (SimCartera1, 2 o 3) o en Playback101. Con cualquier otra cuenta no envía órdenes.
    /// En demo, cada arranque rehace la historia y NT8 lleva la cuenta a la posición que sale de las reglas: un corte o un
    /// reinicio no necesitan estado guardado.
    /// </summary>
    public abstract class CarteraBase : Strategy
    {
        private readonly StringBuilder _executions = new StringBuilder();
        private TimeZoneInfo _ntZone;
        private DateTime _firstBarUtc;
        private DateTime _lastBarUtc;
        private bool _enabled;
        private bool _demo;
        private bool _playback;
        private string _folder;
        private string _halt;        // motivo por el que dejó de operar; cierra lo que quede abierto
        private DateTime _rollDay;
        private string _claim;
        private bool _closeAccount;
        private int _outOfStep;
        private int _rejections;
        private int _mismatch;
        private DateTime _mismatchSince;
        private int _unprotected;
        private DateTime _hour;
        private int _hourBars;

        private const int MaxRejections = 5;

        /// <summary>Parte de la cartera: 1, 2 o 3.</summary>
        protected abstract int Part { get; }

        /// <summary>Días de historia que necesita para llegar a la misma posición que con toda la historia.</summary>
        protected abstract int HistoryDays { get; }

        /// <summary>Contratos del diseño para este instrumento; 0 si no se opera en demo.</summary>
        protected abstract int DemoContracts(string masterName);

        /// <summary>La parte tiene stop en el mercado mientras hay posición.</summary>
        protected virtual bool NeedsStop { get { return false; } }

        /// <summary>La posición es la que pidió el motor, o falta llenar una orden vigente.</summary>
        protected abstract bool InStep { get; }

        /// <summary>Cancela la entrada pendiente y cierra la posición a mercado.</summary>
        protected abstract void CloseAll();

        /// <summary>NT8 rechazó una orden en demo: volver a partir de la posición real de la estrategia.</summary>
        protected abstract void OnRejected();

        /// <summary>Paso de historia a tiempo real: renovar referencias a órdenes vigentes.</summary>
        protected virtual void OnRealtimeStart() { }

        /// <summary>Entrada propia que sigue pendiente en el mercado, o null. Se cancela al desactivar la estrategia.</summary>
        protected virtual Order PendingEntry { get { return null; } }

        protected virtual void OnOrderChange(Order order, OrderState orderState) { }

        /// <summary>Crea el motor puro. Se llama una vez por corrida.</summary>
        protected abstract void CreateEngine();

        /// <summary>Vela de 1 minuto cerrada.</summary>
        protected abstract void OnMinute(DateTime endUtc);

        /// <summary>El instrumento corresponde a esta parte de la cartera.</summary>
        protected abstract bool IsExpectedInstrument(string masterName);

        protected void SetCommonDefaults(string name, string description, int contracts)
        {
            Name = name;
            Description = description;
            Calculate = Calculate.OnBarClose;
            EntriesPerDirection = 1;
            EntryHandling = EntryHandling.AllEntries;
            IsExitOnSessionCloseStrategy = false;
            BarsRequiredToTrade = 0;
            TimeInForce = TimeInForce.Gtc;
            // Por defecto no mueve ninguna cuenta; en demo, Arm() pide sincronizar si todo está en orden.
            StartBehavior = StartBehavior.WaitUntilFlat;
            ConnectionLossHandling = ConnectionLossHandling.Recalculate;
            RealtimeErrorHandling = RealtimeErrorHandling.IgnoreAllErrors; // los rechazos se tratan en OnOrderUpdate
            DaysToLoad = HistoryDays + 20;
            IsInstantiatedOnEachOptimizationIteration = true;
            // Un tick en contra en órdenes a mercado y stop (ADR 0017: es menos que lo cobrado en las pruebas). La plantilla
            // de comisión se elige en el Strategy Analyzer. El objetivo se llena al tocarlo, como en las pruebas.
            Slippage = 1;
            IncludeCommission = true;
            IsFillLimitOnTouch = true;
            Contratos = contracts;
            CarpetaRegistro = string.Empty;
        }

        protected override void OnStateChange()
        {
            if (State == State.Configure)
            {
                Arm();
            }
            else if (State == State.DataLoaded)
            {
                _ntZone = Core.Globals.GeneralOptions.TimeZoneInfo;
                _executions.Clear();
                _firstBarUtc = _lastBarUtc = DateTime.MinValue;
                bool minuteBars = BarsPeriod.BarsPeriodType == BarsPeriodType.Minute && BarsPeriod.Value == 1;
                bool fullSession = Bars.TradingHours != null && Bars.TradingHours.Name.IndexOf("RTH", StringComparison.OrdinalIgnoreCase) < 0;
                bool instrument = IsExpectedInstrument(Instrument.MasterInstrument.Name) &&
                                  Instrument.MasterInstrument.InstrumentType == InstrumentType.Future;
                _halt = null;
                _rejections = _mismatch = _hourBars = _outOfStep = _unprotected = 0;
                _closeAccount = false;
                _hour = DateTime.MinValue;
                _demo = CarteraCuenta.IsAllowed(Account, Part);
                _playback = _demo && Account.Name == CarteraCuenta.Playback;
                _enabled = minuteBars && fullSession && instrument && Account != null && (_demo || Account.Name == "Backtest");
                if (!_enabled)
                    Log(Name + ": sin operar. Requiere backtest o la cuenta simulada de esta parte, velas de 1 minuto, horario completo y el futuro que corresponde.", LogLevel.Warning);
                else if (_demo)
                {
                    bool late = _claim == null;
                    Arm(); // si en Configure faltaba algo o seguía viva la instancia anterior
                    StartDemo();
                    if (late && _claim != null) Event("cuenta reclamada al cargar los datos; comprobar que sincronice");
                }
                CreateEngine();
            }
            else if (State == State.Realtime)
            {
                if (!_demo) _enabled = false;
                else if (_enabled)
                {
                    OnRealtimeStart();
                    Event("inicio en vivo; estrategia " + Signed(Position) + "; cuenta " + Signed(PositionAccount));
                }
            }
            else if (State == State.Terminated)
            {
                SaveExecutions();
                if (_demo && _enabled)
                {
                    CancelPendingEntry();
                    Event("detenida; estrategia " + Signed(Position) + "; cuenta " + Signed(PositionAccount));
                    if (Signed(PositionAccount) != 0)
                        Log(Name + " " + Instrument.FullName + ": detenida con posición abierta en la cuenta. Volver a activarla.", LogLevel.Alert);
                }
                CarteraCuenta.Release(_claim, this);
                _claim = null;
            }
        }

        protected override void OnBarUpdate()
        {
            if (!_enabled || BarsInProgress != 0 || CurrentBar < 0) return;
            if (State != State.Historical && !(_demo && State == State.Realtime)) return;
            DateTime utc = ToUtc(Time[0]);
            if (_firstBarUtc == DateTime.MinValue) _firstBarUtc = utc;
            _lastBarUtc = utc;
            if (State == State.Historical) OnMinute(utc);
            else OnLiveMinute(utc);
        }

        /// <summary>Condiciones para operar en demo. Si falta alguna no opera; lo que tenga la cuenta se cierra a mano.</summary>
        private void StartDemo()
        {
            string reason = ConfigurationError();
            bool duplicate = reason == null && _claim == null;
            if (!string.IsNullOrEmpty(CarpetaRegistro))
            {
                // Primero la carpeta: así queda escrito también por qué no arranca.
                try
                {
                    string folder = CarteraCuenta.Folder(CarpetaRegistro, _playback);
                    Directory.CreateDirectory(folder);
                    _folder = folder;
                }
                catch (Exception ex) { if (reason == null) reason = "no se pudo crear la carpeta de registro: " + ex.Message; }
            }
            if (reason == null && duplicate) reason = "ya hay otra estrategia de esta parte activa en la misma cuenta e instrumento";
            if (reason == null)
            {
                DateTime now = _playback ? Bars.LastBarTime : Core.Globals.Now;
                List<KeyValuePair<DateTime, DateTime>> rolls = Instrument.MasterInstrument.RolloverCollection
                    .Select(x => new KeyValuePair<DateTime, DateTime>(x.ContractMonth, x.Date)).ToList();
                _rollDay = ContractRoll.RollDay(Instrument.Expiry, rolls);
                if (!ContractRoll.IsDue(SessionFilter.UtcToEt(ToUtc(now)), ContractRoll.StartDay(Instrument.Expiry, rolls)))
                    reason = "este contrato todavía no es el principal; usar el anterior";
                if (reason == null && (Bars.Count == 0 || Bars.GetTime(0) > now.AddDays(-HistoryDays)))
                    reason = "falta historia: necesita " + HistoryDays + " días";
                if (reason == null) reason = HistoryGap(now);
                if (reason == null && ContractRoll.IsDue(SessionFilter.UtcToEt(ToUtc(now)), _rollDay))
                    reason = "el contrato ya pasó su fecha de cambio; usar el siguiente";
                if (reason == null) reason = CarteraCuenta.Check(_folder, _playback, ToUtc(now), true);
            }
            if (reason == null) return;
            _enabled = false;
            int held = Signed(PositionAccount);
            if (held != 0 && !duplicate) reason += ". La cuenta tiene " + held + " y puede estar sin stop: cerrarla a mano si no vuelve a cero";
            Log(Name + " " + Instrument.FullName + ": no opera en demo. " + reason, LogLevel.Alert);
            Event("no opera: " + reason);
            if (_claim != null) Status(DateTime.UtcNow, reason); // sin el reclamo, el estado es de la que ya está activa
        }

        /// <summary>Falta una rueda en la historia necesaria: la posición calculada no sería la de las reglas.</summary>
        private string HistoryGap(DateTime now)
        {
            DateTime from = now.AddDays(-HistoryDays);
            var check = new HistoryCheck();
            for (int i = 0; i < Bars.Count; i++)
            {
                DateTime time = Bars.GetTime(i);
                if (time >= from) check.Add(SessionFilter.UtcToEt(ToUtc(time)));
            }
            DateTime? missing = check.FirstMissing(SessionFilter.UtcToEt(ToUtc(from)), SessionFilter.UtcToEt(ToUtc(now)));
            return missing == null ? null : "faltan velas del " + missing.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Una compra pendiente no puede quedar sola en el mercado: se llenaría sin stop. El stop y el objetivo de una posición
        /// abierta no se tocan, porque la protegen. Va por la cuenta: la estrategia ya terminó.
        /// </summary>
        private void CancelPendingEntry()
        {
            try
            {
                Order entry = PendingEntry;
                if (entry == null || entry.IsBacktestOrder || Order.IsTerminalState(entry.OrderState)) return;
                Account.Cancel(new[] { entry });
                Event("al detener se pidió cancelar la entrada pendiente; verificar que no quede orden ni posición");
            }
            catch (Exception ex)
            {
                Log(Name + " " + Instrument.FullName + ": no se pudo cancelar la entrada pendiente, cancelarla a mano. " + ex.Message, LogLevel.Alert);
            }
        }

        /// <summary>
        /// Al arrancar o volver de un corte, NT8 lleva la cuenta a la posición de la estrategia. Solo lo puede pedir la estrategia
        /// bien configurada y única de su cuenta.
        /// </summary>
        private void Arm()
        {
            // Siempre se asigna: una plantilla o un espacio de trabajo guardado puede traer otro valor.
            bool ready = CarteraCuenta.IsAllowed(Account, Part) && ConfigurationError() == null && (_claim != null || ClaimAccount());
            StartBehavior = ready ? StartBehavior.ImmediatelySubmitSynchronizeAccount : StartBehavior.WaitUntilFlat;
        }

        /// <summary>Lo que se puede comprobar antes de cargar velas.</summary>
        private string ConfigurationError()
        {
            if (Instrument == null || BarsPeriod == null) return "instrumento sin cargar";
            if (string.IsNullOrEmpty(CarpetaRegistro)) return "falta la carpeta de registro";
            if (BarsPeriod.BarsPeriodType != BarsPeriodType.Minute || BarsPeriod.Value != 1) return "requiere velas de 1 minuto";
            string master = Instrument.MasterInstrument.Name;
            int contracts = IsExpectedInstrument(master) ? DemoContracts(master) : 0;
            if (contracts == 0) return "instrumento o bolsa que no corresponde a esta parte";
            if (Contratos != contracts) return "en " + master + " tienen que ser " + contracts + " contratos";
            MergePolicy merge = Instrument.MasterInstrument.MergePolicy;
            if (merge == MergePolicy.UseGlobalSettings || merge == MergePolicy.UseDefault) merge = Core.Globals.MarketDataOptions.GlobalMergePolicy;
            return merge == MergePolicy.MergeBackAdjusted ? null : "la unión de contratos tiene que ser MergeBackAdjusted";
        }

        private bool ClaimAccount()
        {
            string key = Account.Name + "|" + Instrument.MasterInstrument.Name + (Account.Name == CarteraCuenta.Playback ? "|" + Name : string.Empty);
            if (!CarteraCuenta.Claim(key, this, o => ((CarteraBase)o).State < State.Terminated)) return false;
            _claim = key;
            return true;
        }

        private void OnLiveMinute(DateTime utc)
        {
            // Reloj real en demo: la vela de un contrato poco operado puede cerrarse con minutos de atraso.
            string reason = CarteraCuenta.Check(_folder, _playback, _playback ? utc : DateTime.UtcNow, false);
            if (reason == null && ContractRoll.IsDue(SessionFilter.UtcToEt(utc), _rollDay))
                reason = "cambio de contrato: activar la estrategia en el siguiente";
            if (reason != null) Halt(reason);
            CheckAccount();
            CheckStop();
            if (_halt == null)
            {
                CheckOrders();
                OnMinute(utc);
            }
            else CloseEverything(); // cada minuto, hasta quedar sin posición ni órdenes
            CountMinute(utc);
            Status(utc, _halt);
        }

        private void CloseEverything()
        {
            if (!_closeAccount) CloseAll();
            // La cuenta es simulada y exclusiva de la cartera: se cierra lo que haya en este instrumento.
            else if (Signed(PositionAccount) != 0 || HasLiveOrders()) Account.Flatten(new[] { Instrument });
        }

        private bool HasLiveOrders(bool onlyStops = false)
        {
            lock (Account.Orders)
                return Account.Orders.Any(o => o.Instrument == Instrument && !Order.IsTerminalState(o.OrderState) &&
                                               (!onlyStops || o.OrderType == OrderType.StopMarket && o.OrderAction == OrderAction.Sell));
        }

        /// <summary>Posición sin stop activo durante 2 minutos (cancelado a mano o perdido al arrancar): se cierra.</summary>
        private void CheckStop()
        {
            bool missing = NeedsStop && Position.MarketPosition != MarketPosition.Flat && !HasLiveOrders(true);
            _unprotected = missing ? _unprotected + 1 : 0;
            if (_unprotected >= 2) Halt("posición sin stop de protección");
        }

        /// <summary>Una orden que se perdió sin rechazo se vuelve a pedir a los 2 minutos.</summary>
        private void CheckOrders()
        {
            _outOfStep = InStep || HasLiveOrders() ? 0 : _outOfStep + 1;
            if (_outOfStep < 2) return;
            _outOfStep = 0;
            Event("orden perdida: se vuelve a pedir");
            OnRejected();
        }

        private void Halt(string reason)
        {
            if (_halt != null) return;
            _halt = reason;
            Log(Name + " " + Instrument.FullName + ": deja de operar. " + reason, LogLevel.Alert);
            Event("deja de operar: " + reason);
        }

        /// <summary>
        /// La cuenta tiene que tener lo mismo que la estrategia. Tres minutos distintos: alguien operó a mano, otro programa cerró
        /// la cuenta o falló la sincronización. Se cierra la cuenta y se deja de operar.
        /// </summary>
        private void CheckAccount()
        {
            _mismatch = Signed(Position) == Signed(PositionAccount) ? 0 : _mismatch + 1;
            if (_mismatch == 1) _mismatchSince = DateTime.UtcNow; // pueden llegar varias velas juntas
            if (_mismatch < 3 || DateTime.UtcNow - _mismatchSince < TimeSpan.FromMinutes(2) || _playback || _closeAccount) return; // en reproducción las partes comparten cuenta
            _closeAccount = true;
            string text = "la cuenta tiene " + Signed(PositionAccount) + " y la estrategia " + Signed(Position);
            if (_halt == null) Halt(text);
            else Event(text);
        }

        private static int Signed(Position position)
        {
            if (position == null || position.MarketPosition == MarketPosition.Flat) return 0;
            return position.MarketPosition == MarketPosition.Long ? position.Quantity : -position.Quantity;
        }

        protected override void OnOrderUpdate(Order order, double limitPrice, double stopPrice, int quantity, int filled,
                                              double averageFillPrice, OrderState orderState, DateTime time,
                                              ErrorCode error, string comment)
        {
            OnOrderChange(order, orderState);
            if (!_demo || !_enabled || State != State.Realtime) return;
            if (orderState == OrderState.Filled) _rejections = 0;
            if (orderState != OrderState.Rejected) return;
            _rejections++;
            Event("orden rechazada: " + order.Name + " " + error + " " + comment);
            // Sin stop no se queda comprado. Las entradas de la parte 1 también son stop, pero de compra.
            bool protective = order.OrderType == OrderType.StopMarket && order.OrderAction == OrderAction.Sell;
            if (protective) Halt("NT8 rechazó el stop de protección");
            else if (_rejections >= MaxRejections) Halt(MaxRejections + " órdenes rechazadas seguidas");
            OnRejected();
            if (protective) CloseAll(); // si todavía no figura la posición, se repite cada minuto
        }

        private void CountMinute(DateTime utc)
        {
            DateTime hour = new DateTime(utc.AddMinutes(-1).Ticks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, DateTimeKind.Utc);
            if (hour != _hour)
            {
                if (_hourBars > 0) Append("minutos", Iso(_hour) + "," + _hourBars.ToString(CultureInfo.InvariantCulture));
                _hour = hour;
                _hourBars = 0;
            }
            _hourBars++;
        }

        private void Event(string text)
        {
            Append("eventos", Iso(DateTime.UtcNow) + "," + text.Replace(',', ';').Replace('\r', ' ').Replace('\n', ' '));
        }

        private void Status(DateTime utc, string reason)
        {
            if (string.IsNullOrEmpty(_folder)) return;
            try
            {
                CarteraCuenta.WriteAtomic(FileFor("estado", ".txt"),
                    "contrato=" + Instrument.FullName + "\r\nvela=" + Iso(utc) + "\r\nescrito=" + Iso(DateTime.UtcNow) +
                    "\r\nopera=" + (reason == null ? "si" : "no") + "\r\nmotivo=" + reason +
                    "\r\nestrategia=" + Signed(Position) + "\r\ncuenta=" + Signed(PositionAccount) + "\r\nprecio_cuenta=" + PositionAccount.AveragePrice.ToString("R", CultureInfo.InvariantCulture) +
                    "\r\ncontratos=" + Contratos.ToString(CultureInfo.InvariantCulture) +
                    "\r\ncambio_de_contrato=" + _rollDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\r\n");
            }
            catch (Exception ex)
            {
                Log(Name + ": no se pudo guardar el estado: " + ex.Message, LogLevel.Warning);
            }
        }

        private void Append(string kind, string line)
        {
            if (string.IsNullOrEmpty(_folder)) return;
            try { File.AppendAllText(FileFor(kind, ".csv"), line + "\r\n"); }
            catch (Exception ex) { Log(Name + ": no se pudo guardar " + kind + ": " + ex.Message, LogLevel.Warning); }
        }

        private string FileFor(string kind, string extension)
        {
            return Path.Combine(_folder, kind + "_" + Name + "_" + Instrument.MasterInstrument.Name + extension);
        }

        protected override void OnExecutionUpdate(Execution execution, string executionId, double price, int quantity,
                                                  MarketPosition marketPosition, string orderId, DateTime time)
        {
            if (!_enabled || string.IsNullOrEmpty(CarpetaRegistro)) return;
            CultureInfo ci = CultureInfo.InvariantCulture;
            string line = ToUtc(time).ToString("yyyy-MM-ddTHH:mm:ssZ", ci) + "," +
                          (marketPosition == MarketPosition.Long ? "compra" : "venta") + "," +
                          quantity.ToString(ci) + "," + price.ToString("R", ci) + "," +
                          (execution.Order == null ? string.Empty : execution.Order.Name);
            if (!_demo) _executions.AppendLine(line);
            else if (State == State.Realtime) Append("ejecuciones", Instrument.FullName + "," + line); // la historia no es una operación
        }

        private DateTime ToUtc(DateTime time)
        {
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(time, DateTimeKind.Unspecified), _ntZone);
        }

        /// <summary>
        /// Condiciones de la corrida. "union" es política del instrumento / general: si la primera dice UseGlobalSettings, vale la
        /// segunda.
        /// </summary>
        private string Header()
        {
            return "# instrumento=" + Instrument.FullName + ";union=" + Instrument.MasterInstrument.MergePolicy + "/" + Core.Globals.MarketDataOptions.GlobalMergePolicy +
                   ";horario=" + Bars.TradingHours.Name + ";primera=" + Iso(_firstBarUtc) + ";ultima=" + Iso(_lastBarUtc) +
                   ";contratos=" + Contratos.ToString(CultureInfo.InvariantCulture) + ";comision=" + IncludeCommission + "/" + BacktestCommissionTemplate +
                   ";deslizamiento=" + Slippage.ToString(CultureInfo.InvariantCulture) + ";limiteAlTocar=" + IsFillLimitOnTouch +
                   ";detalle=" + RunDetail() + "\r\n";
        }

        /// <summary>Parámetros propios de la parte, para el registro.</summary>
        protected virtual string RunDetail()
        {
            return string.Empty;
        }

        private static string Iso(DateTime utc)
        {
            return utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }

        /// <summary>Registro para comparar las señales con las de las pruebas. No contiene datos de cuenta.</summary>
        private void SaveExecutions()
        {
            if (_executions.Length == 0 || string.IsNullOrEmpty(CarpetaRegistro)) return;
            try
            {
                Directory.CreateDirectory(CarpetaRegistro);
                string file = Name + "_" + Instrument.MasterInstrument.Name + "_" +
                              DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + ".csv";
                File.WriteAllText(Path.Combine(CarpetaRegistro, file), Header() + "utc,lado,cantidad,precio,orden\r\n" + _executions);
            }
            catch (Exception ex)
            {
                Log(Name + ": no se pudo guardar el registro: " + ex.Message, LogLevel.Warning);
            }
            _executions.Clear();
        }

        [NinjaScriptProperty]
        [Range(1, 100)]
        [Display(Name = "Contratos", GroupName = "Cartera", Order = 1)]
        public int Contratos { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Carpeta de registro (vacía = no guarda)", GroupName = "Cartera", Order = 2)]
        public string CarpetaRegistro { get; set; }
    }
}
