#region Using declarations
using System;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Text;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Base de las tres partes de la cartera (docs/adr/0017): serie única de 1 minuto, hora en UTC y registro de
    /// ejecuciones. Solo opera en backtest: con cualquier otra cuenta no envía órdenes. Pasar a demo exige autorización
    /// de René y un cambio de código revisado.
    /// </summary>
    public abstract class CarteraBase : Strategy
    {
        private readonly StringBuilder _executions = new StringBuilder();
        private TimeZoneInfo _ntZone;
        private DateTime _firstBarUtc;
        private DateTime _lastBarUtc;
        private bool _enabled;

        /// <summary>Crea el motor puro. Se llama una vez por corrida.</summary>
        protected abstract void CreateEngine();

        /// <summary>Vela de 1 minuto cerrada. Solo se llama en backtest.</summary>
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
            StartBehavior = StartBehavior.WaitUntilFlat;
            RealtimeErrorHandling = RealtimeErrorHandling.StopCancelClose;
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
            if (State == State.DataLoaded)
            {
                _ntZone = Core.Globals.GeneralOptions.TimeZoneInfo;
                _executions.Clear();
                _firstBarUtc = _lastBarUtc = DateTime.MinValue;
                bool minuteBars = BarsPeriod.BarsPeriodType == BarsPeriodType.Minute && BarsPeriod.Value == 1;
                bool fullSession = Bars.TradingHours != null && Bars.TradingHours.Name.IndexOf("RTH", StringComparison.OrdinalIgnoreCase) < 0;
                bool instrument = IsExpectedInstrument(Instrument.MasterInstrument.Name) &&
                                  Instrument.MasterInstrument.InstrumentType == InstrumentType.Future;
                _enabled = minuteBars && fullSession && instrument && Account != null && Account.Name == "Backtest";
                if (!_enabled)
                    Log(Name + ": sin operar. Requiere backtest, velas de 1 minuto, horario completo y el futuro que corresponde a esta parte.", LogLevel.Warning);
                CreateEngine();
            }
            else if (State == State.Realtime)
            {
                _enabled = false;
            }
            else if (State == State.Terminated)
            {
                SaveExecutions();
            }
        }

        protected override void OnBarUpdate()
        {
            if (!_enabled || State != State.Historical || BarsInProgress != 0 || CurrentBar < 0) return;
            DateTime utc = ToUtc(Time[0]);
            if (_firstBarUtc == DateTime.MinValue) _firstBarUtc = utc;
            _lastBarUtc = utc;
            OnMinute(utc);
        }

        protected override void OnExecutionUpdate(Execution execution, string executionId, double price, int quantity,
                                                  MarketPosition marketPosition, string orderId, DateTime time)
        {
            if (!_enabled || string.IsNullOrEmpty(CarpetaRegistro)) return;
            CultureInfo ci = CultureInfo.InvariantCulture;
            _executions.Append(ToUtc(time).ToString("yyyy-MM-ddTHH:mm:ssZ", ci)).Append(',')
                       .Append(marketPosition == MarketPosition.Long ? "compra" : "venta").Append(',')
                       .Append(quantity.ToString(ci)).Append(',')
                       .Append(price.ToString("R", ci)).Append(',')
                       .Append(execution.Order == null ? string.Empty : execution.Order.Name).AppendLine();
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
