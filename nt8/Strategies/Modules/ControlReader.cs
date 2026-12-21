// Módulo puro (sin NinjaTrader.*). Contrato: docs/03 §3, bus_schema/control.schema.json 1.2.0.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>control.cmd: LOCK bloquea nuevas entradas; RESUME las rehabilita.</summary>
    public enum ControlCommand { Lock, Resume }

    public enum ControlStatus
    {
        /// <summary>No hay control.json.</summary>
        NoFile,
        /// <summary>Comando con nonce no visto en este proceso: aplicarlo.</summary>
        New,
        /// <summary>Mismo nonce y mismo cmd ya entregados (anti-replay): ignorar. Mismo nonce con otro cmd ⇒ Invalid.</summary>
        AlreadySeen,
        /// <summary>Archivo presente pero inválido ⇒ LOCK fail-safe (<see cref="ControlResult.ToApply"/>). Cada Poll lo vuelve a informar.</summary>
        Invalid
    }

    public sealed class ControlResult
    {
        internal ControlResult(ControlStatus status, ControlCommand? command, DateTime? issuedUtc, Guid? nonce, string error)
        {
            Status = status;
            Command = command;
            IssuedUtc = issuedUtc;
            Nonce = nonce;
            Error = error;
        }

        public ControlStatus Status { get; private set; }
        /// <summary>No null con New y AlreadySeen.</summary>
        public ControlCommand? Command { get; private set; }
        /// <summary>issued_ts (Kind Utc). No null con New y AlreadySeen.</summary>
        public DateTime? IssuedUtc { get; private set; }
        public Guid? Nonce { get; private set; }
        /// <summary>Motivo con Invalid (sin rutas); null en los demás casos.</summary>
        public string Error { get; private set; }

        /// <summary>
        /// Comando a aplicar: el del archivo con New; LOCK con Invalid (fail-safe, docs/03 §4, ADR 0008; motivo
        /// MANUAL_LOCK, que un RESUME válido posterior levanta); null con NoFile y AlreadySeen.
        /// </summary>
        public ControlCommand? ToApply
        {
            get
            {
                if (Status == ControlStatus.New) return Command;
                if (Status == ControlStatus.Invalid) return ControlCommand.Lock;
                return null;
            }
        }
    }

    /// <summary>
    /// Lector de <c>control.json</c> con anti-replay por nonce en memoria. Tras reiniciar la estrategia, el último
    /// comando del archivo se entrega de nuevo como New: LOCK se reaplica (fail-safe); RESUME solo levanta un
    /// bloqueo MANUAL_LOCK (<see cref="CanResume"/>), nunca uno de RiskGuard. Thread-safe.
    /// </summary>
    public sealed class ControlReader
    {
        public const string FileName = "control.json";
        public const int MaxBytes = 4 * 1024;

        private static readonly string[] Required = { "cmd", "issued_ts", "nonce" };
        private static readonly Regex TsPattern =
            new Regex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,3})?Z\z", RegexOptions.CultureInvariant);
        private static readonly Regex UuidV4Pattern =
            new Regex(@"^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant);

        private readonly Dictionary<Guid, ControlCommand> _seen = new Dictionary<Guid, ControlCommand>();
        private readonly object _lock = new object();

        /// <summary>Lee el archivo y clasifica el comando. Nunca lanza.</summary>
        public ControlResult Poll(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Invalid("ruta vacía.");
            string text;
            bool notFound;
            string error;
            try
            {
                if (!BusJson.TryReadSmallFile(path, "control", MaxBytes, DayConfigReader.IoRetries, DayConfigReader.IoRetryDelayMs,
                                              out text, out notFound, out error))
                {
                    if (notFound)
                        return new ControlResult(ControlStatus.NoFile, null, null, null, null);
                    return new ControlResult(ControlStatus.Invalid, null, null, null, error);
                }
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                return Invalid("ilegible (" + ex.GetType().Name + ").");
            }
            return Accept(text);
        }

        /// <summary>Valida el contenido JSON (sin disco) y aplica el anti-replay. Nunca devuelve NoFile.</summary>
        public ControlResult Accept(string json)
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

            string cmdText = obj["cmd"] as string;
            ControlCommand cmd;
            if (cmdText == "LOCK") cmd = ControlCommand.Lock;
            else if (cmdText == "RESUME") cmd = ControlCommand.Resume;
            else return Invalid("cmd debe ser LOCK o RESUME.");

            string tsText = obj["issued_ts"] as string;
            DateTime issued;
            if (tsText == null || !TsPattern.IsMatch(tsText) ||
                !DateTime.TryParse(tsText, CultureInfo.InvariantCulture,
                                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out issued))
                return Invalid("issued_ts no es UTC ISO-8601 con sufijo Z.");
            issued = DateTime.SpecifyKind(issued, DateTimeKind.Utc);

            string nonceText = obj["nonce"] as string;
            if (nonceText == null || !UuidV4Pattern.IsMatch(nonceText))
                return Invalid("nonce no es UUID v4 en minúsculas.");
            Guid nonce = new Guid(nonceText);

            lock (_lock)
            {
                ControlCommand previous;
                if (_seen.TryGetValue(nonce, out previous))
                {
                    if (previous != cmd)
                        return Invalid("nonce reutilizado con otro cmd.");
                    return new ControlResult(ControlStatus.AlreadySeen, cmd, issued, nonce, null);
                }
                _seen.Add(nonce, cmd);
                return new ControlResult(ControlStatus.New, cmd, issued, nonce, null);
            }
        }

        /// <summary>
        /// RESUME solo levanta un bloqueo manual (MANUAL_LOCK). Los LOCKED de RiskGuard o de conexión
        /// (DAILY_LOSS, WEEKLY_LOSS, EQUITY_FLOOR, ORDER_REJECTED, DISCONNECTED) no se levantan por control.json.
        /// </summary>
        public static bool CanResume(StateReason current)
        {
            return current == StateReason.ManualLock;
        }

        private static ControlResult Invalid(string message)
        {
            return new ControlResult(ControlStatus.Invalid, null, null, null, "control: " + message);
        }
    }
}
