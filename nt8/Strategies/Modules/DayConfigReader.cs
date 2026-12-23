// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §1 y §9, ADR 0006 (fail-closed), bus_schema/day_config.schema.json 1.2.0.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    public enum DayConfigStatus
    {
        /// <summary>
        /// El archivo no existe y el directorio sí. Con NewsBlockSource = Manual (backtest/Playback) la estrategia usa el
        /// parámetro NewsBlockWindows; con DayConfig (sim/live) se espera hasta LastEntryET (docs/02 §1, ADR 0011).
        /// </summary>
        Missing,
        /// <summary>
        /// Válido en todo lo demás, pero de un día ET anterior: cuenta como ausente (docs/02 §1, ADR 0011). No se expone
        /// ningún valor del archivo.
        /// </summary>
        Stale,
        Valid,
        /// <summary>Presente pero inválido ⇒ DONE + CONFIG_INVALID todo el día, sin reemplazo (ADR 0006).</summary>
        Invalid
    }

    /// <summary>day_config.json validado y tipado. BusIO no interpreta los montos: los usa RiskGuard.</summary>
    public sealed class DayConfig
    {
        internal DayConfig() { }

        /// <summary>Día de sesión ET (fecha, Kind Unspecified).</summary>
        public DateTime DateEt { get; internal set; }
        /// <summary>mode == TRADE.</summary>
        public bool TradeMode { get; internal set; }
        /// <summary>Nombre NT8 del contrato, p. ej. "MES 03-27".</summary>
        public string Instrument { get; internal set; }
        /// <summary>Ventanas de news_block_windows ya validadas (formato, inicio &lt; fin, sin solapes).</summary>
        public NewsBlock NewsBlock { get; internal set; }
        public double DailyLossUsd { get; internal set; }
        public double WeeklyLossUsd { get; internal set; }
        public double EquityFloorUsd { get; internal set; }
        /// <summary>Versión semver del contrato con la que se escribió.</summary>
        public string Version { get; internal set; }

        // day_config solo puede endurecer el riesgo respecto de los parámetros aprobados (docs/02 §7, ADR 0008).

        /// <summary>Pérdida diaria efectiva: min(parámetro DailyLossUSD, daily_loss_usd).</summary>
        public double EffectiveDailyLossUsd(double paramDailyLossUsd)
        {
            return Math.Min(paramDailyLossUsd, DailyLossUsd);
        }

        /// <summary>Pérdida semanal efectiva: min(parámetro WeeklyLossUSD, weekly_loss_usd).</summary>
        public double EffectiveWeeklyLossUsd(double paramWeeklyLossUsd)
        {
            return Math.Min(paramWeeklyLossUsd, WeeklyLossUsd);
        }

        /// <summary>Piso de equity efectivo: max(parámetro EquityFloorUSD, equity_floor_usd).</summary>
        public double EffectiveEquityFloorUsd(double paramEquityFloorUsd)
        {
            return Math.Max(paramEquityFloorUsd, EquityFloorUsd);
        }
    }

    public sealed class DayConfigResult
    {
        internal DayConfigResult(DayConfigStatus status, DayConfig config, string error)
        {
            Status = status;
            Config = config;
            Error = error;
        }

        public DayConfigStatus Status { get; private set; }
        /// <summary>No null solo con <see cref="DayConfigStatus.Valid"/>.</summary>
        public DayConfig Config { get; private set; }
        /// <summary>
        /// Motivo con <see cref="DayConfigStatus.Invalid"/> (≤ 200 caracteres, sin rutas): va tal cual a
        /// heartbeat.state_detail. null en los demás casos.
        /// </summary>
        public string Error { get; private set; }
    }

    /// <summary>Lectura y validación fail-closed de <c>day_config.json</c>.</summary>
    public static class DayConfigReader
    {
        /// <summary>Major del contrato soportado; otro major ⇒ Invalid.</summary>
        public const int SupportedMajor = 1;

        public const string FileName = "day_config.json";

        /// <summary>Tamaño máximo aceptado.</summary>
        public const int MaxBytes = 64 * 1024;

        /// <summary>Reintentos de I/O ante archivo en uso (colisión con el rename del RPA), no de contenido.</summary>
        public const int IoRetries = 3;
        public const int IoRetryDelayMs = 50;

        private static readonly string[] Required =
        {
            "date_et", "mode", "instrument", "news_block_windows", "daily_loss_usd", "weekly_loss_usd", "equity_floor_usd", "version"
        };

        private static readonly Regex DatePattern = new Regex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant);
        private static readonly Regex AnySemver = new Regex(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant);

        /// <summary>
        /// Lee y valida el archivo. <paramref name="sessionDateEt"/> = día de sesión ET actual (se compara solo la fecha).
        /// Archivo inexistente (con el directorio presente) ⇒ Missing. Directorio inexistente o cualquier otro
        /// problema ⇒ Invalid. Nunca lanza.
        /// </summary>
        public static DayConfigResult Load(string path, DateTime sessionDateEt)
        {
            return Load(path, sessionDateEt, IoRetries, IoRetryDelayMs);
        }

        internal static DayConfigResult Load(string path, DateTime sessionDateEt, int ioRetries, int retryDelayMs)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Invalid("ruta vacía.");
            string text;
            bool notFound;
            string error;
            try
            {
                if (!BusJson.TryReadSmallFile(path, "day_config", MaxBytes, ioRetries, retryDelayMs, out text, out notFound, out error))
                {
                    if (notFound)
                        return new DayConfigResult(DayConfigStatus.Missing, null, null);
                    return new DayConfigResult(DayConfigStatus.Invalid, null, BusFormat.Truncate(error, BusFormat.StateDetailMaxLength));
                }
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                return Invalid("ilegible (" + ex.GetType().Name + ").");
            }
            return Parse(text, sessionDateEt);
        }

        /// <summary>Valida el contenido JSON (sin disco). Nunca devuelve Missing. Nunca lanza.</summary>
        public static DayConfigResult Parse(string json, DateTime sessionDateEt)
        {
            try
            {
                return ParseCore(json, sessionDateEt);
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                return Invalid("error inesperado al validar (" + ex.GetType().Name + ").");
            }
        }

        private static DayConfigResult ParseCore(string json, DateTime sessionDateEt)
        {
            object root;
            string error;
            if (!BusJson.TryParse(json, out root, out error))
                return Invalid(error);

            var obj = root as Dictionary<string, object>;
            if (obj == null)
                return Invalid("se esperaba un objeto JSON.");

            foreach (string key in obj.Keys)
            {
                if (Array.IndexOf(Required, key) < 0)
                    return Invalid("campo no permitido '" + key + "'.");
            }
            foreach (string key in Required)
            {
                if (!obj.ContainsKey(key))
                    return Invalid("falta el campo '" + key + "'.");
            }

            // version primero: un major distinto invalida el resto de la interpretación.
            string version = obj["version"] as string;
            if (version == null || !AnySemver.IsMatch(version))
                return Invalid("version no es semver.");
            int major;
            if (!int.TryParse(version.Substring(0, version.IndexOf('.')), NumberStyles.None, CultureInfo.InvariantCulture, out major) ||
                major != SupportedMajor)
                return Invalid("major de version " + version + " distinto de " + SupportedMajor.ToString(CultureInfo.InvariantCulture) + ".");

            string dateText = obj["date_et"] as string;
            DateTime dateEt;
            if (dateText == null || !DatePattern.IsMatch(dateText) ||
                !DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dateEt))
                return Invalid("date_et no es una fecha YYYY-MM-DD válida.");
            dateEt = DateTime.SpecifyKind(dateEt.Date, DateTimeKind.Unspecified);
            if (dateEt > sessionDateEt.Date)
                return Invalid("date_et " + dateText + " posterior al día de sesión ET " +
                               sessionDateEt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".");

            string mode = obj["mode"] as string;
            if (mode != "TRADE" && mode != "NO_TRADE")
                return Invalid("mode debe ser TRADE o NO_TRADE.");

            string instrument = obj["instrument"] as string;
            if (!BusFormat.IsInstrument(instrument))
                return Invalid("instrument inválido (se espera 'MES MM-YY' trimestral).");

            var rawWindows = obj["news_block_windows"] as List<object>;
            if (rawWindows == null)
                return Invalid("news_block_windows debe ser un arreglo.");
            var windows = new List<string>(rawWindows.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < rawWindows.Count; i++)
            {
                string w = rawWindows[i] as string;
                if (w == null)
                    return Invalid("news_block_windows[" + i.ToString(CultureInfo.InvariantCulture) + "] no es texto.");
                if (!seen.Add(w))
                    return Invalid("news_block_windows con elementos repetidos.");
                windows.Add(w);
            }
            NewsBlock newsBlock;
            string nbError;
            if (!NewsBlock.TryFromList(windows, out newsBlock, out nbError))
                return Invalid(nbError);

            double daily, weekly, floor;
            if (!TryPositive(obj["daily_loss_usd"], out daily))
                return Invalid("daily_loss_usd debe ser un número > 0.");
            if (!TryPositive(obj["weekly_loss_usd"], out weekly))
                return Invalid("weekly_loss_usd debe ser un número > 0.");
            if (!TryPositive(obj["equity_floor_usd"], out floor))
                return Invalid("equity_floor_usd debe ser un número > 0.");

            if (dateEt < sessionDateEt.Date)
                return new DayConfigResult(DayConfigStatus.Stale, null, null);

            var config = new DayConfig
            {
                DateEt = dateEt,
                TradeMode = mode == "TRADE",
                Instrument = instrument,
                NewsBlock = newsBlock,
                DailyLossUsd = daily,
                WeeklyLossUsd = weekly,
                EquityFloorUsd = floor,
                Version = version
            };
            return new DayConfigResult(DayConfigStatus.Valid, config, null);
        }

        private static bool TryPositive(object value, out double result)
        {
            result = 0;
            var n = value as BusJson.Number;
            if (n == null || n.Value <= 0)
                return false;
            result = n.Value;
            return true;
        }

        private static DayConfigResult Invalid(string message)
        {
            return new DayConfigResult(DayConfigStatus.Invalid, null,
                                       BusFormat.Truncate("day_config: " + message, BusFormat.StateDetailMaxLength));
        }
    }
}
