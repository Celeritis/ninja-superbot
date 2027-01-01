using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    public enum PortfolioStatus { Active, Paused, Discarded }

    /// <summary>
    /// Límites de caída de la cartera completa en demo (diseño aprobado el 31/12/2026). Puro. Suma el resultado de las cuentas
    /// simuladas desde el primer día y mide la caída desde el máximo, sobre un capital fijo de USD 250.000. La pausa no se
    /// levanta sola: la levanta René borrando el archivo de estado.
    /// </summary>
    public sealed class PortfolioGuard
    {
        public const double Capital = 250000;
        public const double PauseDrop = 0.18;
        public const double DiscardDrop = 0.23;
        /// <summary>
        /// Separación mínima entre lecturas. Un máximo o un límite valen solo si dos lecturas seguidas los muestran: un precio
        /// suelto equivocado no puede subir el máximo ni cerrar la cartera.
        /// </summary>
        public static readonly TimeSpan Confirmation = TimeSpan.FromSeconds(50);

        private const string Header = "cartera-limite-v1";
        private readonly SortedDictionary<string, double> _initial = new SortedDictionary<string, double>(StringComparer.Ordinal);
        private DateTime _lastUtc = DateTime.MinValue;

        public PortfolioStatus Status { get; private set; }
        /// <summary>Resultado acumulado de todas las cuentas, en USD.</summary>
        public double Result { get; private set; }
        public double Peak { get; private set; }
        public double Drop { get { return Math.Max(0, Peak - Result) / Capital; } }
        /// <summary>Hubo al menos una lectura válida.</summary>
        public bool HasReading { get { return _initial.Count > 0; } }
        /// <summary>Último día (ET) con cierre anotado.</summary>
        public DateTime LastDaily { get; set; }

        /// <summary>
        /// Lectura del valor de cada cuenta. Devuelve false, sin cambiar nada, si falta una cuenta o un valor no es mayor que
        /// cero: quien llama no debe seguir operando mucho tiempo sin lecturas válidas.
        /// </summary>
        public bool Update(DateTime utc, IDictionary<string, double> values)
        {
            if (values == null || values.Count == 0) return false;
            foreach (KeyValuePair<string, double> v in values)
                if (double.IsNaN(v.Value) || double.IsInfinity(v.Value) || v.Value <= 0) return false;
            foreach (string known in _initial.Keys)
                if (!values.ContainsKey(known)) return false;

            if (utc >= _lastUtc && _lastUtc != DateTime.MinValue && utc - _lastUtc < Confirmation) return true;

            double result = 0;
            foreach (KeyValuePair<string, double> v in values)
            {
                if (!_initial.ContainsKey(v.Key)) _initial[v.Key] = v.Value;
                result += v.Value - _initial[v.Key];
            }
            double previous = Result;
            bool hasPrevious = _lastUtc != DateTime.MinValue && utc > _lastUtc; // tras un reinicio hace falta otra lectura
            Result = result;
            _lastUtc = utc;
            if (!hasPrevious) return true;

            Peak = Math.Max(Peak, Math.Min(previous, result));
            double drop = (Peak - Math.Max(previous, result)) / Capital;
            if (drop >= DiscardDrop) Status = PortfolioStatus.Discarded;
            else if (drop >= PauseDrop && Status == PortfolioStatus.Active) Status = PortfolioStatus.Paused;
            return true;
        }

        public string Serialize()
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            var s = new StringBuilder(Header).Append('\n');
            s.Append("estado=").Append(Status).Append('\n');
            s.Append("resultado=").Append(Result.ToString("R", ci)).Append('\n');
            s.Append("maximo=").Append(Peak.ToString("R", ci)).Append('\n');
            s.Append("ultimo_dia=").Append(LastDaily.ToString("yyyy-MM-dd", ci)).Append('\n');
            foreach (KeyValuePair<string, double> v in _initial)
                s.Append("inicial:").Append(v.Key).Append('=').Append(v.Value.ToString("R", ci)).Append('\n');
            return s.Append("fin\n").ToString();
        }

        /// <summary>null si el texto está incompleto o dañado: quien llama no debe operar.</summary>
        public static PortfolioGuard Parse(string text)
        {
            if (text == null) return null;
            string[] lines = text.Replace("\r", string.Empty).Split('\n');
            if (lines.Length < 7 || lines[0] != Header) return null;
            CultureInfo ci = CultureInfo.InvariantCulture;
            var guard = new PortfolioGuard();
            var seen = new HashSet<string>();
            bool end = false;
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                if (end) return null;
                if (lines[i] == "fin") { end = true; continue; }
                int at = lines[i].LastIndexOf('=');
                if (at <= 0) return null;
                string key = lines[i].Substring(0, at), value = lines[i].Substring(at + 1);
                if (!seen.Add(key)) return null;
                double number;
                DateTime date;
                if (key == "estado")
                {
                    if (value == "Active") guard.Status = PortfolioStatus.Active;
                    else if (value == "Paused") guard.Status = PortfolioStatus.Paused;
                    else if (value == "Discarded") guard.Status = PortfolioStatus.Discarded;
                    else return null;
                }
                else if (key == "ultimo_dia")
                {
                    if (!DateTime.TryParseExact(value, "yyyy-MM-dd", ci, DateTimeStyles.None, out date)) return null;
                    guard.LastDaily = date;
                }
                else
                {
                    if (!double.TryParse(value, NumberStyles.Float, ci, out number) || double.IsNaN(number) || double.IsInfinity(number)) return null;
                    if (key == "resultado") guard.Result = number;
                    else if (key == "maximo") guard.Peak = number;
                    else if (key.StartsWith("inicial:", StringComparison.Ordinal)) guard._initial[key.Substring(8)] = number;
                    else return null;
                }
            }
            bool complete = end && seen.Contains("estado") && seen.Contains("resultado") && seen.Contains("maximo") && seen.Contains("ultimo_dia");
            return complete && guard._initial.Count > 0 && guard.Peak >= 0 ? guard : null;
        }
    }

    /// <summary>Cuándo dejar un contrato que vence. Puro.</summary>
    public static class ContractRoll
    {
        /// <summary>
        /// Día (ET) en que el contrato siguiente pasa a ser el principal. Sin dato de NT8, 8 días antes del tercer viernes.
        /// </summary>
        /// <param name="expiry">Mes del contrato que se opera.</param>
        /// <param name="rolls">Mes de cada contrato y día en que empieza a usarse.</param>
        public static DateTime RollDay(DateTime expiry, IEnumerable<KeyValuePair<DateTime, DateTime>> rolls)
        {
            int month = expiry.Year * 12 + expiry.Month, best = int.MaxValue;
            DateTime day = DateTime.MinValue;
            foreach (KeyValuePair<DateTime, DateTime> r in rolls)
            {
                int m = r.Key.Year * 12 + r.Key.Month;
                if (m <= month || m >= best) continue;
                best = m;
                day = r.Value.Date;
            }
            // Un salto de más de tres meses indica que falta el contrato siguiente en la lista.
            if (day != DateTime.MinValue && best - month <= 3) return day;
            var first = new DateTime(expiry.Year, expiry.Month, 1);
            DateTime thirdFriday = first.AddDays(((int)DayOfWeek.Friday - (int)first.DayOfWeek + 7) % 7 + 14);
            return thirdFriday.AddDays(-8);
        }

        /// <summary>Día (ET) en que este contrato pasa a ser el principal: el de salida del trimestre anterior.</summary>
        public static DateTime StartDay(DateTime expiry, IEnumerable<KeyValuePair<DateTime, DateTime>> rolls)
        {
            return RollDay(new DateTime(expiry.Year, expiry.Month, 1).AddMonths(-3), rolls);
        }

        /// <summary>
        /// Se sale a las 16:00 ET del último día hábil anterior: si el cambio cae lunes, el viernes, con el mercado abierto.
        /// </summary>
        public static bool IsDue(DateTime nowEt, DateTime rollDay)
        {
            DateTime last = rollDay.Date.AddDays(-1);
            while (last.DayOfWeek == DayOfWeek.Saturday || last.DayOfWeek == DayOfWeek.Sunday) last = last.AddDays(-1);
            return nowEt >= last.AddHours(16);
        }
    }

    /// <summary>Ruedas de Nueva York sin velas suficientes en la historia de 1 minuto.</summary>
    public sealed class HistoryCheck
    {
        private readonly Dictionary<DateTime, int> _minutes = new Dictionary<DateTime, int>();

        /// <param name="endEt">Cierre de la vela, en ET.</param>
        public void Add(DateTime endEt)
        {
            TimeSpan time = endEt.TimeOfDay;
            if (time <= new TimeSpan(9, 30, 0) || time > new TimeSpan(16, 0, 0)) return;
            int count;
            _minutes.TryGetValue(endEt.Date, out count);
            _minutes[endEt.Date] = count + 1;
        }

        /// <summary>
        /// Primera rueda ya cerrada, desde el día siguiente a <paramref name="fromEt"/>, con menos de tres cuartos de sus
        /// minutos. Null si no falta ninguna.
        /// </summary>
        public DateTime? FirstMissing(DateTime fromEt, DateTime nowEt)
        {
            for (DateTime day = fromEt.Date.AddDays(1); day <= nowEt.Date; day = day.AddDays(1))
            {
                if (!MarketCalendar.IsSession(CashMarket.NewYork, day)) continue;
                TimeSpan close = MarketCalendar.Close(CashMarket.NewYork, day);
                if (nowEt < day + close) break;
                int count;
                _minutes.TryGetValue(day, out count);
                if (count < 0.75 * (close - MarketCalendar.Open(CashMarket.NewYork)).TotalMinutes) return day;
            }
            return null;
        }
    }
}
