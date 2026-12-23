// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §1 (Estado del día), ADR 0010/0011, bus_schema/day_state.schema.json 1.3.0.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    public enum DayStateStatus
    {
        /// <summary>Todavía no hay un estado utilizable (falta, en uso, viejo, incompleto o lotes sin archivar): seguir esperando.</summary>
        Waiting,
        Valid,
        /// <summary>No cumple el schema, otro major de version o directorio del bus inexistente ⇒ CONFIG_INVALID sin esperar.</summary>
        Invalid
    }

    /// <summary>Bloque <c>sim</c> o <c>live</c> de day_state.json.</summary>
    public sealed class DayStateRun
    {
        internal DayStateRun() { }

        public int LongTaken { get; internal set; }
        public int ShortTaken { get; internal set; }
        /// <summary>Señales tomadas hoy sin trade cerrado registrado.</summary>
        public int UnresolvedToday { get; internal set; }
        public bool Winner { get; internal set; }
        public double RealizedPnlUsd { get; internal set; }
        public double WeekPnlBeforeTodayUsd { get; internal set; }
    }

    /// <summary>day_state.json validado y tipado.</summary>
    public sealed class DayState
    {
        internal DayState() { }

        /// <summary>Instante UTC previo a la lectura del bus y de la base.</summary>
        public DateTime TsUtc { get; internal set; }
        public DateTime DateEt { get; internal set; }
        public bool Complete { get; internal set; }
        public string IncompleteReason { get; internal set; }
        /// <summary>None si lock_reason es null.</summary>
        public StateReason LockReason { get; internal set; }
        public DayStateRun Sim { get; internal set; }
        public DayStateRun Live { get; internal set; }

        /// <summary>Bloque del run_mode dado (NT lee solo el suyo).</summary>
        public DayStateRun For(RunMode mode)
        {
            return mode == RunMode.Live ? Live : Sim;
        }
    }

    public sealed class DayStateResult
    {
        internal DayStateResult(DayStateStatus status, DayState state, string detail)
        {
            Status = status;
            State = state;
            Detail = detail;
        }

        public DayStateStatus Status { get; private set; }
        /// <summary>No null solo con <see cref="DayStateStatus.Valid"/>.</summary>
        public DayState State { get; private set; }
        /// <summary>Qué se espera (Waiting) o el error (Invalid): ≤ 200 caracteres, sin rutas. null con Valid.</summary>
        public string Detail { get; private set; }

        internal static DayStateResult Waiting(string what)
        {
            return new DayStateResult(DayStateStatus.Waiting, null,
                                      BusFormat.Truncate("day_state: " + what, BusFormat.StateDetailMaxLength));
        }

        internal static DayStateResult Invalid(string message)
        {
            return new DayStateResult(DayStateStatus.Invalid, null,
                                      BusFormat.Truncate("day_state: " + message, BusFormat.StateDetailMaxLength));
        }
    }

    /// <summary>Fuente del estado del día para <see cref="OrbEngine"/>.</summary>
    public interface IDayStateSource
    {
        /// <summary>Empieza una lectura nueva: solo vale un archivo posterior a este momento.</summary>
        void Restart();

        /// <summary>Un intento, sin bloquear. Nunca lanza.</summary>
        DayStateResult Poll(DateTime sessionDateEt);
    }

    /// <summary>
    /// Protocolo de lectura de docs/02 §1: escribe los lotes pendientes, espera a que el core archive todos los
    /// <c>signals_*</c> y <c>trades_*</c> y recién entonces acepta un archivo con <c>ts</c> posterior a ese momento,
    /// del día de sesión y completo.
    /// </summary>
    public sealed class DayStateReader : IDayStateSource
    {
        public const string FileName = "day_state.json";
        public const int SupportedMajor = 1;
        public const int MaxBytes = 16 * 1024;

        /// <summary>Un <c>ts</c> más adelantado que esto respecto del reloj local no sirve de evidencia (reloj corregido).</summary>
        public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromSeconds(5);

        private static readonly string[] RootKeys =
        {
            "ts", "date_et", "complete", "incomplete_reason", "lock_reason", "sim", "live", "version"
        };

        private static readonly string[] RunKeys =
        {
            "long_taken", "short_taken", "unresolved_today", "winner", "realized_pnl_usd", "week_pnl_before_today_usd"
        };

        private static readonly Regex TsPattern =
            new Regex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,3})?Z\z", RegexOptions.CultureInvariant);
        private static readonly Regex DatePattern = new Regex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant);
        private static readonly Regex Semver =
            new Regex(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant);

        private readonly string _dir;
        private readonly IBusWriter _bus;
        private readonly Func<DateTime> _utcNow;
        private DateTime? _drainedUtc;

        /// <param name="utcNow">Reloj UTC (inyectable para tests); null ⇒ DateTime.UtcNow.</param>
        public DayStateReader(string busDirectory, IBusWriter bus, Func<DateTime> utcNow)
        {
            if (string.IsNullOrWhiteSpace(busDirectory)) throw new ArgumentException("busDirectory vacío.", "busDirectory");
            if (bus == null) throw new ArgumentNullException("bus");
            _dir = busDirectory;
            _bus = bus;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public void Restart()
        {
            _drainedUtc = null;
        }

        public DayStateResult Poll(DateTime sessionDateEt)
        {
            try
            {
                return PollCore(sessionDateEt);
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                return DayStateResult.Waiting("no se pudo leer (" + ex.GetType().Name + ").");
            }
        }

        private DayStateResult PollCore(DateTime sessionDateEt)
        {
            if (!Directory.Exists(_dir))
                return DayStateResult.Invalid("el directorio del bus no existe.");

            _bus.Flush(); // un fallo deja las filas en memoria y lo detecta HasPendingTradingRows
            if (_bus.HasPendingTradingRows)
            {
                _drainedUtc = null;
                return DayStateResult.Waiting("filas propias sin escribir.");
            }
            if (HasBatches("signals") || HasBatches("trades"))
            {
                _drainedUtc = null;
                return DayStateResult.Waiting("lotes sin archivar por el core.");
            }
            // La hora se toma después de ver el bus vacío. Si el reloj retrocedió, la marca vieja frenaría la lectura.
            DateTime nowUtc = _utcNow();
            if (!_drainedUtc.HasValue || nowUtc < _drainedUtc.Value) _drainedUtc = nowUtc;

            string text;
            bool notFound;
            string error;
            // Sin reintentos de I/O: el próximo Poll es el reintento y no se detiene el hilo de la estrategia.
            if (!BusJson.TryReadSmallFile(Path.Combine(_dir, FileName), "archivo", MaxBytes, 0, 0, out text, out notFound, out error))
            {
                if (notFound) return DayStateResult.Waiting("ausente.");
                bool content = error != null && (error.Contains("UTF-8") || error.Contains("supera"));
                return content ? DayStateResult.Invalid(error) : DayStateResult.Waiting(error);
            }

            DayState s;
            if (!TryParse(text, out s, out error)) return DayStateResult.Invalid(error);
            if (s.TsUtc <= _drainedUtc.Value) return DayStateResult.Waiting("sin actualizar por el core.");
            if (s.TsUtc > nowUtc + MaxFutureSkew) return DayStateResult.Waiting("ts adelantado respecto del reloj.");
            if (s.DateEt != sessionDateEt.Date) return DayStateResult.Waiting("de otro día ET.");
            if (!s.Complete) return DayStateResult.Waiting("incompleto: " + s.IncompleteReason);
            return new DayStateResult(DayStateStatus.Valid, s, null);
        }

        private bool HasBatches(string message)
        {
            foreach (string f in Directory.GetFiles(_dir, message + "*.csv"))
            {
                // GetFiles también compara nombres 8.3 en Windows: se confirma el sufijo real. Incluye "signals.csv".
                string name = Path.GetFileName(f);
                if (name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) &&
                    (name.Length == message.Length + 4 || name[message.Length] == '_'))
                    return true;
            }
            return false;
        }

        /// <summary>Valida el contenido contra el schema (sin disco). Nunca lanza por el contenido.</summary>
        public static bool TryParse(string json, out DayState state, out string error)
        {
            state = null;
            object root;
            if (!BusJson.TryParse(json, out root, out error)) return false;
            var o = root as Dictionary<string, object>;
            if (o == null) return Fail("se esperaba un objeto JSON.", out error);
            if (!HasExactKeys(o, RootKeys, "", out error)) return false;

            string version = o["version"] as string;
            if (version == null || !Semver.IsMatch(version)) return Fail("version no es semver.", out error);
            if (version.Substring(0, version.IndexOf('.')) != SupportedMajor.ToString(CultureInfo.InvariantCulture))
                return Fail("major de version " + version + " distinto de " +
                            SupportedMajor.ToString(CultureInfo.InvariantCulture) + ".", out error);

            string tsText = o["ts"] as string;
            DateTime ts;
            if (tsText == null || !TsPattern.IsMatch(tsText) ||
                !DateTime.TryParse(tsText, CultureInfo.InvariantCulture,
                                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out ts))
                return Fail("ts no es UTC ISO-8601 con sufijo Z.", out error);

            string dateText = o["date_et"] as string;
            DateTime date;
            if (dateText == null || !DatePattern.IsMatch(dateText) ||
                !DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                return Fail("date_et no es una fecha YYYY-MM-DD válida.", out error);

            if (!(o["complete"] is bool)) return Fail("complete debe ser booleano.", out error);
            bool complete = (bool)o["complete"];
            object rawReason = o["incomplete_reason"];
            string reason = rawReason as string;
            if (complete ? rawReason != null : (reason == null || reason.Length < 1 || reason.Length > 200))
                return Fail("incomplete_reason no corresponde a complete.", out error);

            StateReason lockReason;
            if (!TryLockReason(o["lock_reason"], out lockReason)) return Fail("lock_reason inválido.", out error);

            DayStateRun sim, live;
            if (!TryRun(o["sim"], "sim", out sim, out error) || !TryRun(o["live"], "live", out live, out error)) return false;

            state = new DayState
            {
                TsUtc = DateTime.SpecifyKind(ts, DateTimeKind.Utc),
                DateEt = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified),
                Complete = complete, IncompleteReason = reason, LockReason = lockReason, Sim = sim, Live = live
            };
            error = null;
            return true;
        }

        private static bool TryLockReason(object raw, out StateReason reason)
        {
            reason = StateReason.None;
            if (raw == null) return true;
            switch (raw as string)
            {
                case "DAILY_LOSS": reason = StateReason.DailyLoss; return true;
                case "WEEKLY_LOSS": reason = StateReason.WeeklyLoss; return true;
                case "EQUITY_FLOOR": reason = StateReason.EquityFloor; return true;
                case "ORDER_REJECTED": reason = StateReason.OrderRejected; return true;
                case "DISCONNECTED": reason = StateReason.Disconnected; return true;
                default: return false;
            }
        }

        private static bool TryRun(object raw, string name, out DayStateRun run, out string error)
        {
            run = null;
            var o = raw as Dictionary<string, object>;
            if (o == null) return Fail(name + " debe ser un objeto.", out error);
            if (!HasExactKeys(o, RunKeys, name + ".", out error)) return false;
            int longs, shorts, unresolved;
            if (!TryCount(o["long_taken"], out longs) || !TryCount(o["short_taken"], out shorts) ||
                !TryCount(o["unresolved_today"], out unresolved))
                return Fail(name + ": contador que no es un entero ≥ 0.", out error);
            if (unresolved > longs + shorts)
                return Fail(name + ": unresolved_today supera las señales tomadas.", out error);
            if (!(o["winner"] is bool)) return Fail(name + ".winner debe ser booleano.", out error);
            var pnl = o["realized_pnl_usd"] as BusJson.Number;
            var week = o["week_pnl_before_today_usd"] as BusJson.Number;
            if (pnl == null || week == null || !BusFormat.IsFinite(pnl.Value) || !BusFormat.IsFinite(week.Value))
                return Fail(name + ": PnL que no es un número.", out error);
            run = new DayStateRun
            {
                LongTaken = longs, ShortTaken = shorts, UnresolvedToday = unresolved, Winner = (bool)o["winner"],
                RealizedPnlUsd = pnl.Value, WeekPnlBeforeTodayUsd = week.Value
            };
            error = null;
            return true;
        }

        private static bool TryCount(object raw, out int value)
        {
            value = 0;
            var n = raw as BusJson.Number;
            if (n == null || !(n.Value >= 0) || n.Value > 1000000 || n.Value != Math.Floor(n.Value)) return false;
            value = (int)n.Value;
            return true;
        }

        private static bool HasExactKeys(Dictionary<string, object> o, string[] keys, string prefix, out string error)
        {
            foreach (string k in o.Keys)
            {
                if (Array.IndexOf(keys, k) < 0) return Fail("campo no permitido '" + prefix + k + "'.", out error);
            }
            foreach (string k in keys)
            {
                if (!o.ContainsKey(k)) return Fail("falta el campo '" + prefix + k + "'.", out error);
            }
            error = null;
            return true;
        }

        private static bool Fail(string message, out string error)
        {
            error = message;
            return false;
        }
    }
}
