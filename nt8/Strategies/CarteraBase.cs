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
        private int _rejections;
        private int _mismatch;
        private DateTime _hour;
        private int _hourBars;

        private const int MaxRejections = 5;

        /// <summary>Parte de la cartera: 1, 2 o 3.</summary>
        protected abstract int Part { get; }

        /// <summary>Días de historia que necesita para llegar a la misma posición que con toda la historia.</summary>
        protected abstract int HistoryDays { get; }

        /// <summary>Cancela la entrada pendiente y cierra la posición a mercado.</summary>
        protected abstract void CloseAll();

        /// <summary>NT8 rechazó una orden en demo: volver a partir de la posición real de la estrategia.</summary>
        protected abstract void OnRejected();

        /// <summary>Paso de historia a tiempo real: renovar referencias a órdenes vigentes.</summary>
        protected virtual void OnRealtimeStart() { }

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
            // Demo: al arrancar o volver de un corte, NT8 lleva la cuenta a la posición de la estrategia.
            StartBehavior = StartBehavior.ImmediatelySubmitSynchronizeAccount;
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
                // Cuenta ajena: que NT8 no toque su posición.
                if (Account == null || Account.Name != "Backtest" && !CarteraCuenta.IsAllowed(Account, Part))
                    StartBehavior = StartBehavior.WaitUntilFlat;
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
                _rejections = _mismatch = _hourBars = 0;
                _hour = DateTime.MinValue;
                _demo = CarteraCuenta.IsAllowed(Account, Part);
                _playback = _demo && Account.Name == CarteraCuenta.Playback;
                _enabled = minuteBars && fullSession && instrument && Account != null && (_demo || Account.Name == "Backtest");
                if (!_enabled)
                    Log(Name + ": sin operar. Requiere backtest o la cuenta simulada de esta parte, velas de 1 minuto, horario completo y el futuro que corresponde.", LogLevel.Warning);
                else if (_demo) StartDemo();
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
                if (_demo && _enabled) Event("detenida");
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

        /// <summary>Condiciones para operar en demo. Si falta alguna no opera y NT8 deja la cuenta sin posición.</summary>
        private void StartDemo()
        {
            string reason = null;
            if (string.IsNullOrEmpty(CarpetaRegistro)) reason = "falta la carpeta de registro";
            else
            {
                _folder = CarteraCuenta.Folder(CarpetaRegistro, _playback);
                DateTime now = _playback ? Bars.LastBarTime : Core.Globals.Now;
                _rollDay = ContractRoll.RollDay(Instrument.Expiry, Instrument.MasterInstrument.RolloverCollection
                    .Select(x => new KeyValuePair<DateTime, DateTime>(x.ContractMonth, x.Date)));
                try { Directory.CreateDirectory(_folder); }
                catch (Exception ex) { reason = "no se pudo crear la carpeta de registro: " + ex.Message; }
                if (reason == null && (Bars.Count == 0 || Bars.GetTime(0) > now.AddDays(-HistoryDays)))
                    reason = "falta historia: necesita " + HistoryDays + " días";
                if (reason == null && ContractRoll.IsDue(SessionFilter.UtcToEt(ToUtc(now)), _rollDay))
                    reason = "el contrato ya pasó su fecha de cambio; usar el siguiente";
                if (reason == null) reason = CarteraCuenta.Check(_folder, _playback, ToUtc(now));
            }
            if (reason == null) return;
            _enabled = false;
            Log(Name + " " + Instrument.FullName + ": no opera en demo. " + reason, LogLevel.Alert);
            Event("no opera: " + reason);
            Status(DateTime.UtcNow, reason);
        }

        private void OnLiveMinute(DateTime utc)
        {
            if (_halt == null)
            {
                string reason = CarteraCuenta.Check(_folder, _playback, utc);
                if (reason == null && ContractRoll.IsDue(SessionFilter.UtcToEt(utc), _rollDay))
                    reason = "cambio de contrato: activar la estrategia en el siguiente";
                if (reason != null) Halt(reason);
            }
            if (_halt == null) OnMinute(utc);
            else CloseAll(); // cada minuto, hasta quedar sin posición ni órdenes
            CheckAccount();
            CountMinute(utc);
            Status(utc, _halt);
        }

        private void Halt(string reason)
        {
            if (_halt != null) return;
            _halt = reason;
            Log(Name + " " + Instrument.FullName + ": deja de operar. " + reason, LogLevel.Alert);
            Event("deja de operar: " + reason);
        }

        /// <summary>La cuenta tiene que tener lo mismo que la estrategia. Solo avisa: no corrige por su cuenta.</summary>
        private void CheckAccount()
        {
            _mismatch = Signed(Position) == Signed(PositionAccount) ? 0 : _mismatch + 1;
            if (_mismatch != 3) return;
            string text = "la cuenta tiene " + Signed(PositionAccount) + " y la estrategia " + Signed(Position);
            Log(Name + " " + Instrument.FullName + ": " + text, LogLevel.Alert);
            Event(text);
        }

        private static int Signed(Position position)
        {
            if (position.MarketPosition == MarketPosition.Flat) return 0;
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
            if (_rejections >= MaxRejections) Halt(MaxRejections + " órdenes rechazadas seguidas");
            OnRejected();
            // Sin stop no se queda comprado. Las entradas de la parte 1 también son stop, pero de compra.
            if (order.OrderType == OrderType.StopMarket && order.OrderAction == OrderAction.Sell) CloseAll();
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
                    "\r\nestrategia=" + Signed(Position) + "\r\ncuenta=" + Signed(PositionAccount) +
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
