// Módulo puro (sin NinjaTrader.*). Spec: docs/03 §4.1, docs/adr/0014, bus_schema/link.schema.json 1.4.0.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>link.status.</summary>
    public enum LinkFileStatus { Connected, Lost, GaveUp, Reconnecting, SessionExpired }

    /// <summary>Motivo que NT8 informa con un cambio de conexión.</summary>
    public enum LinkSignal { None, Panic, LoginExpired, UserAbort }

    /// <summary>
    /// Decide cuándo reconectar después de que NT8 se rinde (<c>Panic</c>) y lleva los datos de <c>link.json</c>. No conecta
    /// ni lee la cuenta: lo hace el complemento SuperBotLink. No es thread-safe: el llamador serializa.
    /// </summary>
    public sealed class LinkSupervisor
    {
        /// <summary>Demora de los primeros intentos desde el Panic; después, uno cada <see cref="RetryEvery"/>.</summary>
        private static readonly int[] FirstRetriesSec = { 10, 20, 40 };
        public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(60);
        /// <summary>Un heartbeat posterior al Panic en más de esto es de una estrategia reactivada.</summary>
        public static readonly TimeSpan AliveAfter = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan HeartbeatMaxAge = TimeSpan.FromSeconds(60);

        private LinkState _orders = LinkState.Down;
        private LinkState _prices = LinkState.Down;
        private bool _cycle;             // reintentando desde un Panic
        private bool _own;               // hay un Connect propio sin resolver
        private bool _ownSeen;           // y NT8 ya informó Connecting
        private bool _expired;
        private DateTime _panicUtc;
        private DateTime _nextUtc;

        /// <param name="gaveUpUtc">El guardado en disco: sobrevive a un reinicio de NT8.</param>
        public LinkSupervisor(DateTime startUtc, DateTime? gaveUpUtc)
        {
            DownSinceUtc = startUtc;
            GaveUpUtc = gaveUpUtc;
        }

        public DateTime? DownSinceUtc { get; private set; }
        /// <summary>Primer Panic desde que la estrategia estuvo viva.</summary>
        public DateTime? GaveUpUtc { get; private set; }
        public int Attempts { get; private set; }
        public bool OrdersConnected { get { return _orders == LinkState.Connected; } }
        public bool PricesConnected { get { return _prices == LinkState.Connected; } }

        public LinkFileStatus Status
        {
            get
            {
                if (OrdersConnected && PricesConnected) return LinkFileStatus.Connected;
                if (_expired) return LinkFileStatus.SessionExpired;
                if (!_cycle) return LinkFileStatus.Lost;
                return _own ? LinkFileStatus.Reconnecting : LinkFileStatus.GaveUp;
            }
        }

        /// <summary>Cambio de conexión informado por NT8. El Panic llega antes de Disconnected, que ya viene sin error.</summary>
        public void OnConnectionEvent(DateTime nowUtc, LinkState orders, LinkState prices, LinkSignal signal)
        {
            if (signal == LinkSignal.Panic)
            {
                if (!GaveUpUtc.HasValue) GaveUpUtc = nowUtc;
                if (_cycle && _own)
                {
                    _own = false; // falló el intento propio: sigue la misma serie
                }
                else if (!_cycle)
                {
                    _cycle = true;
                    _panicUtc = nowUtc;
                    Attempts = 0;
                    _nextUtc = nowUtc.AddSeconds(FirstRetriesSec[0]);
                }
                _expired = false;
            }
            else if (signal == LinkSignal.LoginExpired)
            {
                EndCycle();
                _expired = true;
            }
            else if (signal == LinkSignal.UserAbort)
            {
                EndCycle();
            }
            SetLink(nowUtc, orders, prices);
        }

        /// <summary>Ciclo de ~1 s con el estado leído en la conexión.</summary>
        /// <param name="heartbeatUtc"><c>ts</c> del último heartbeat de la estrategia, o null.</param>
        /// <returns>true si el llamador tiene que llamar a Connect ahora.</returns>
        public bool Tick(DateTime nowUtc, LinkState orders, LinkState prices, DateTime? heartbeatUtc)
        {
            SetLink(nowUtc, orders, prices);
            if (GaveUpUtc.HasValue && heartbeatUtc.HasValue && heartbeatUtc.Value > GaveUpUtc.Value + AliveAfter &&
                heartbeatUtc.Value <= nowUtc && nowUtc - heartbeatUtc.Value < HeartbeatMaxAge)
                GaveUpUtc = null;

            if (!_cycle || orders != LinkState.Down) return false;
            if (_nextUtc > nowUtc + RetryEvery) _nextUtc = nowUtc + RetryEvery; // reloj corregido hacia atrás
            if (nowUtc < _nextUtc) return false;
            _own = true;
            _ownSeen = false;
            Attempts++;
            _nextUtc = Attempts < FirstRetriesSec.Length ? _panicUtc.AddSeconds(FirstRetriesSec[Attempts]) : nowUtc + RetryEvery;
            if (_nextUtc <= nowUtc) _nextUtc = nowUtc + RetryEvery; // PC suspendida: sin intentos seguidos
            return true;
        }

        private void SetLink(DateTime nowUtc, LinkState orders, LinkState prices)
        {
            _orders = orders;
            _prices = prices;
            if (orders == LinkState.Connected)
            {
                EndCycle(); // por el intento propio o a mano; si vuelve a caer, reintenta NT8 hasta otro Panic
                _expired = false;
            }
            else if (_cycle && orders == LinkState.Connecting)
            {
                if (_own) _ownSeen = true;
                else EndCycle(); // la inició René
            }
            else if (_own && _ownSeen)
            {
                _own = false; // el intento terminó sin conectar
            }

            if (OrdersConnected && PricesConnected)
            {
                DownSinceUtc = null;
                Attempts = 0;
            }
            else if (!DownSinceUtc.HasValue)
            {
                DownSinceUtc = nowUtc;
            }
            else if (DownSinceUtc.Value > nowUtc)
            {
                DownSinceUtc = nowUtc; // reloj corregido hacia atrás
            }
        }

        private void EndCycle()
        {
            _cycle = false;
            _own = false;
            _ownSeen = false;
        }

        /// <summary>Contenido de <c>link.json</c>, o null con <paramref name="error"/> si no cumpliría el esquema.</summary>
        /// <param name="accountPosition">null sin lectura válida; se ignora sin enlace de órdenes.</param>
        /// <param name="activeOrders">Igual que <paramref name="accountPosition"/>.</param>
        public string ToJson(DateTime nowUtc, string instrument, int? accountPosition, int? activeOrders, out string error)
        {
            if (nowUtc.Kind != DateTimeKind.Utc) { error = "link: ts debe ser DateTime Kind Utc."; return null; }
            if (!BusFormat.IsInstrument(instrument)) { error = "link: instrument inválido."; return null; }
            if (activeOrders < 0) { error = "link: active_orders negativo."; return null; }
            error = null;
            return "{\"ts\":\"" + BusFormat.TsMillis(nowUtc) + "\"," + Body(instrument, accountPosition, activeOrders);
        }

        /// <summary>Todo menos <c>ts</c>: si cambia, hay que escribir sin esperar los 10 s.</summary>
        public string Body(string instrument, int? accountPosition, int? activeOrders)
        {
            var sb = new StringBuilder(256);
            sb.Append("\"status\":\"").Append(Wire(Status)).Append('"')
              .Append(",\"orders_connected\":").Append(OrdersConnected ? "true" : "false")
              .Append(",\"prices_connected\":").Append(PricesConnected ? "true" : "false")
              .Append(",\"down_since\":").Append(Ts(DownSinceUtc))
              .Append(",\"gave_up_ts\":").Append(Ts(GaveUpUtc))
              .Append(",\"attempts\":").Append(Attempts.ToString(CultureInfo.InvariantCulture))
              .Append(",\"instrument\":\"").Append(instrument).Append('"')
              .Append(",\"account_position\":").Append(Int(OrdersConnected ? accountPosition : null))
              .Append(",\"active_orders\":").Append(Int(OrdersConnected ? activeOrders : null))
              .Append(",\"version\":\"").Append(LinkFiles.ContractVersion).Append("\"}");
            return sb.ToString();
        }

        private static string Ts(DateTime? t) { return t.HasValue ? "\"" + BusFormat.TsMillis(t.Value) + "\"" : "null"; }

        private static string Int(int? n) { return n.HasValue ? n.Value.ToString(CultureInfo.InvariantCulture) : "null"; }

        private static string Wire(LinkFileStatus s)
        {
            switch (s)
            {
                case LinkFileStatus.Connected: return "CONNECTED";
                case LinkFileStatus.Lost: return "LOST";
                case LinkFileStatus.GaveUp: return "GAVE_UP";
                case LinkFileStatus.Reconnecting: return "RECONNECTING";
                default: return "SESSION_EXPIRED";
            }
        }
    }

    /// <summary>
    /// Cuenta e instrumento que vigila el complemento. Los publica la estrategia al operar en sim/vivo. Lleva el nombre de la
    /// cuenta: se guarda en la carpeta de NT8 del usuario, nunca en el bus ni en el repo.
    /// </summary>
    public sealed class LinkTarget
    {
        public string Account;
        /// <summary>Nombre del bus (<c>MES 03-27</c>).</summary>
        public string Instrument;
        /// <summary>Instrument.FullName de NT8 (<c>MES MAR27</c>).</summary>
        public string NtInstrument;
        public string BusDirectory;
    }

    /// <summary>Archivos del complemento. Ningún método lanza por errores de disco.</summary>
    public static class LinkFiles
    {
        public const string ContractVersion = "1.4.0";
        public const string BusFileName = "link.json";
        public const string TargetFileName = "link_target.json";
        public const string StateFileName = "link_state.json";
        private const int MaxBytes = 4 * 1024;

        public static BusResult SaveTarget(string directory, LinkTarget t)
        {
            var sb = new StringBuilder("{\"account\":");
            BusFormat.AppendJsonString(sb, t.Account);
            sb.Append(",\"instrument\":");
            BusFormat.AppendJsonString(sb, t.Instrument);
            sb.Append(",\"nt_instrument\":");
            BusFormat.AppendJsonString(sb, t.NtInstrument);
            sb.Append(",\"bus_directory\":");
            BusFormat.AppendJsonString(sb, t.BusDirectory);
            return SaveLocal(directory, TargetFileName, sb.Append('}').ToString());
        }

        /// <returns>null si no hay archivo o no sirve.</returns>
        public static LinkTarget LoadTarget(string directory)
        {
            Dictionary<string, object> o = Read(Path.Combine(directory, TargetFileName));
            if (o == null) return null;
            var t = new LinkTarget
            {
                Account = Text(o, "account"), Instrument = Text(o, "instrument"), NtInstrument = Text(o, "nt_instrument"),
                BusDirectory = Text(o, "bus_directory")
            };
            bool ok = !string.IsNullOrEmpty(t.Account) && BusFormat.IsInstrument(t.Instrument) &&
                      !string.IsNullOrEmpty(t.NtInstrument) && !string.IsNullOrWhiteSpace(t.BusDirectory);
            return ok ? t : null;
        }

        public static BusResult SaveGaveUp(string directory, DateTime? gaveUpUtc)
        {
            return SaveLocal(directory, StateFileName,
                             "{\"gave_up_ts\":" + (gaveUpUtc.HasValue ? "\"" + BusFormat.TsMillis(gaveUpUtc.Value) + "\"" : "null") + "}");
        }

        public static DateTime? LoadGaveUp(string directory)
        {
            return Time(Read(Path.Combine(directory, StateFileName)), "gave_up_ts");
        }

        /// <returns>null si no se pudo leer en este ciclo (NT8 puede estar reemplazando el archivo).</returns>
        public static DateTime? ReadHeartbeatTs(string busDirectory)
        {
            return Time(Read(Path.Combine(busDirectory, BusWriter.HeartbeatFileName)), "ts");
        }

        private static BusResult SaveLocal(string directory, string name, string json)
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                return BusResult.Failure(name + ": no se pudo crear la carpeta (" + ex.GetType().Name + ").");
            }
            return BusWriter.WriteAtomic(directory, name, json);
        }

        private static Dictionary<string, object> Read(string path)
        {
            try
            {
                string text, error;
                bool notFound;
                object root;
                if (!BusJson.TryReadSmallFile(path, "link", MaxBytes, 0, 0, out text, out notFound, out error)) return null;
                return BusJson.TryParse(text, out root, out error) ? root as Dictionary<string, object> : null;
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                return null;
            }
        }

        private static string Text(Dictionary<string, object> o, string key)
        {
            object v;
            return o.TryGetValue(key, out v) ? v as string : null;
        }

        private static DateTime? Time(Dictionary<string, object> o, string key)
        {
            string s = o == null ? null : Text(o, key);
            DateTime t;
            if (s == null || !s.EndsWith("Z", StringComparison.Ordinal) ||
                !DateTime.TryParse(s, CultureInfo.InvariantCulture,
                                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)) return null;
            return DateTime.SpecifyKind(t, DateTimeKind.Utc);
        }
    }
}
