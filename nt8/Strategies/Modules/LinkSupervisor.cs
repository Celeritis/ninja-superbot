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

    /// <summary>Estado de la conexión de la cuenta en un momento.</summary>
    public struct LinkReading
    {
        public LinkState Orders;
        public LinkState Prices;
        /// <summary>
        /// NT8 cerró la conexión (Disconnected) o no existe. ConnectionLost no cuenta: ahí todavía reintenta NT8.
        /// </summary>
        public bool Closed;
    }

    /// <summary>
    /// Decide cuándo reconectar después de que NT8 se rinde (<c>Panic</c>) y lleva los datos de <c>link.json</c>. No conecta
    /// ni lee la cuenta: lo hace el complemento SuperBotLink. No es thread-safe: se usa desde un solo hilo.
    /// </summary>
    public sealed class LinkSupervisor
    {
        /// <summary>Demora de los primeros intentos desde el Panic; después, uno cada <see cref="RetryEvery"/>.</summary>
        private static readonly int[] FirstRetriesSec = { 10, 20, 40 };
        public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(60);
        /// <summary>Un heartbeat posterior al Panic en más de esto es de una estrategia reactivada.</summary>
        public static readonly TimeSpan AliveAfter = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan HeartbeatMaxAge = TimeSpan.FromSeconds(60);
        /// <summary>
        /// Un Connecting en este plazo desde el Connect propio, o desde su último Connecting, es de ese intento, aunque NT8
        /// haya informado un cierre en el medio: tomarlo por manual pararía la serie para siempre.
        /// </summary>
        public static readonly TimeSpan OwnAttemptWindow = TimeSpan.FromSeconds(30);

        /// <summary>Un aviso de sesión vencida con las órdenes todavía conectadas caduca a este plazo si no hubo caída.</summary>
        public static readonly TimeSpan ExpiredWithoutDrop = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan ClockSlack = TimeSpan.FromSeconds(5);

        private LinkReading _link = new LinkReading { Orders = LinkState.Down, Prices = LinkState.Down, Closed = true };
        private bool _cycle;             // reintentando desde un Panic
        private bool _own;               // hay un Connect propio sin resolver
        private bool _ownSeen;           // y NT8 ya informó Connecting
        private bool _expired;           // hasta volver a conectar después de haber caído
        private bool _expiredDown;
        private DateTime _expiredUtc;
        private bool _aborted;           // desconexión manual: un Panic del mismo cierre no abre una serie
        private DateTime _ownUtc;
        private DateTime _panicUtc;
        private DateTime _nextUtc;
        private DateTime? _ordersSinceUtc;

        /// <param name="gaveUpUtc">El guardado en disco: sobrevive a un reinicio de NT8.</param>
        public LinkSupervisor(DateTime startUtc, DateTime? gaveUpUtc)
        {
            DownSinceUtc = startUtc;
            GaveUpUtc = gaveUpUtc;
            CapGaveUp(startUtc);
        }

        public DateTime? DownSinceUtc { get; private set; }
        /// <summary>Primer Panic desde que la estrategia estuvo viva.</summary>
        public DateTime? GaveUpUtc { get; private set; }
        public int Attempts { get; private set; }
        /// <summary>Cambia al empezar y al terminar cada serie: un Connect pedido en otra serie ya no vale.</summary>
        public int CycleId { get; private set; }
        public bool OrdersConnected { get { return _link.Orders == LinkState.Connected; } }
        public bool PricesConnected { get { return _link.Prices == LinkState.Connected; } }
        /// <summary>
        /// Órdenes conectadas hace 15 s o más: recién reconectada, la cuenta puede figurar plana sin estarlo.
        /// </summary>
        public bool AccountReadable { get; private set; }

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
        public void OnConnectionEvent(DateTime nowUtc, LinkReading link, LinkSignal signal)
        {
            if (signal == LinkSignal.Panic)
            {
                if (!GaveUpUtc.HasValue) GaveUpUtc = nowUtc;
                if (_cycle)
                {
                    _own = false; // falló el intento propio: sigue la misma serie
                }
                else if (!_expired && !_aborted)
                {
                    _cycle = true;
                    CycleId++;
                    _panicUtc = nowUtc;
                    _ownUtc = DateTime.MinValue;
                    Attempts = 0;
                    _nextUtc = nowUtc.AddSeconds(FirstRetriesSec[0]);
                }
            }
            else if (signal == LinkSignal.LoginExpired)
            {
                EndCycle();
                _expired = true;
                _expiredDown = false;
                _expiredUtc = nowUtc;
            }
            else if (signal == LinkSignal.UserAbort)
            {
                EndCycle();
                _aborted = true;
            }
            SetLink(nowUtc, link);
        }

        /// <summary>Ciclo de ~1 s con el estado leído en la conexión.</summary>
        /// <param name="heartbeatUtc"><c>ts</c> del último heartbeat de la estrategia, o null.</param>
        /// <returns>true si el llamador tiene que llamar a Connect ahora.</returns>
        public bool Tick(DateTime nowUtc, LinkReading link, DateTime? heartbeatUtc)
        {
            SetLink(nowUtc, link);
            CapGaveUp(nowUtc);
            if (GaveUpUtc.HasValue && heartbeatUtc.HasValue && heartbeatUtc.Value > GaveUpUtc.Value + AliveAfter &&
                heartbeatUtc.Value <= nowUtc && nowUtc - heartbeatUtc.Value < HeartbeatMaxAge)
                GaveUpUtc = null;

            if (!_cycle || !link.Closed) return false;
            if (_nextUtc > nowUtc + RetryEvery) _nextUtc = nowUtc + RetryEvery; // reloj corregido hacia atrás
            if (nowUtc < _nextUtc) return false;
            _own = true;
            _ownSeen = false;
            _ownUtc = nowUtc;
            Attempts++;
            _nextUtc = Attempts < FirstRetriesSec.Length ? _panicUtc.AddSeconds(FirstRetriesSec[Attempts]) : nowUtc + RetryEvery;
            if (_nextUtc <= nowUtc) _nextUtc = nowUtc + RetryEvery; // PC suspendida: sin intentos seguidos
            return true;
        }

        private void SetLink(DateTime nowUtc, LinkReading link)
        {
            _link = link;
            if (link.Orders == LinkState.Connected)
            {
                EndCycle(); // por el intento propio o a mano; si vuelve a caer, reintenta NT8 hasta otro Panic
                // La sesión se renovó: tras una caída, o sin que NT8 llegara a cerrarla.
                if (_expiredDown || (nowUtc - _expiredUtc).Duration() >= ExpiredWithoutDrop) _expired = false;
                _aborted = false;
                if (!_ordersSinceUtc.HasValue || _ordersSinceUtc.Value > nowUtc) _ordersSinceUtc = nowUtc;
            }
            else
            {
                _ordersSinceUtc = null;
                _expiredDown = _expired;
                if (link.Orders == LinkState.Connecting) OnConnecting(nowUtc);
                else if (_own && link.Closed && (_ownSeen || nowUtc - _ownUtc >= OwnAttemptWindow)) _own = false; // no conectó
            }
            AccountReadable = _ordersSinceUtc.HasValue && nowUtc - _ordersSinceUtc.Value >= LinkLimits.Stable;

            if (OrdersConnected && PricesConnected)
            {
                DownSinceUtc = null;
                Attempts = 0;
            }
            else if (!DownSinceUtc.HasValue || DownSinceUtc.Value > nowUtc) // o reloj corregido hacia atrás
            {
                DownSinceUtc = nowUtc;
            }
        }

        /// <summary>
        /// Una marca futura (reloj corregido o archivo alterado) no la borraría ningún heartbeat hasta esa hora.
        /// </summary>
        private void CapGaveUp(DateTime nowUtc)
        {
            if (GaveUpUtc.HasValue && GaveUpUtc.Value > nowUtc + ClockSlack) GaveUpUtc = nowUtc;
        }

        private void OnConnecting(DateTime nowUtc)
        {
            if (!_cycle)
            {
                _aborted = false;
                return;
            }
            if (_own || (nowUtc >= _ownUtc && nowUtc - _ownUtc < OwnAttemptWindow))
            {
                _own = true;
                _ownSeen = true;
                _ownUtc = nowUtc; // un intento puede pasar minutos conectando
            }
            else
            {
                EndCycle(); // la inició René
            }
        }

        private void EndCycle()
        {
            if (_cycle) CycleId++;
            _cycle = false;
            _own = false;
            _ownSeen = false;
        }

        /// <summary>Contenido de <c>link.json</c>, o null con <paramref name="error"/> si no cumpliría el esquema.</summary>
        /// <param name="accountPosition">null sin lectura válida; se ignora mientras <see cref="AccountReadable"/> sea false.</param>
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
              .Append(",\"account_position\":").Append(Int(AccountReadable ? accountPosition : null))
              .Append(",\"active_orders\":").Append(Int(AccountReadable ? activeOrders : null))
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
        /// <summary>Los que admite el contrato: hasta milisegundos y con Z.</summary>
        private static readonly string[] TsFormats =
        {
            "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.f'Z'", "yyyy-MM-dd'T'HH:mm:ss.ff'Z'", "yyyy-MM-dd'T'HH:mm:ss.fff'Z'"
        };

        public static BusResult SaveTarget(string directory, LinkTarget t)
        {
            if (!IsLocalPath(t.BusDirectory))
            {
                // El destino anterior no puede seguir vigente: publicaría la cuenta vieja, quizá plana.
                BusResult off = SaveLocal(directory, TargetFileName, "{\"disabled\":true}");
                return off.Ok
                    ? BusResult.Failure(TargetFileName + ": BusDirectory debe ser una ruta local con unidad; SuperBotLink no publica.")
                    : off;
            }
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
                      !string.IsNullOrEmpty(t.NtInstrument) && IsLocalPath(t.BusDirectory);
            return ok ? t : null;
        }

        /// <summary>La estrategia arrancó con una configuración que el complemento no puede vigilar.</summary>
        public static bool TargetIsDisabled(string directory)
        {
            Dictionary<string, object> o = Read(Path.Combine(directory, TargetFileName));
            return o != null && o.ContainsKey("disabled");
        }

        /// <summary>Ruta absoluta con unidad (<c>C:\...</c>): una de red colgaría el reloj y enviaría credenciales de Windows.</summary>
        private static bool IsLocalPath(string path)
        {
            return path != null && path.Length > 3 && ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z')) &&
                   path[1] == ':' && (path[2] == '\\' || path[2] == '/');
        }

        /// <summary>El archivo existe y no trae un estado legible: se perdió la marca de un Panic anterior.</summary>
        public static bool StateIsBroken(string directory)
        {
            string path = Path.Combine(directory, StateFileName);
            if (!File.Exists(path)) return false;
            Dictionary<string, object> o = Read(path);
            return o == null || !o.ContainsKey("gave_up_ts") || (o["gave_up_ts"] != null && !Time(o, "gave_up_ts").HasValue);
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
                if (!BusJson.TryReadSmallFile(path, "link", MaxBytes, DayConfigReader.IoRetries, DayConfigReader.IoRetryDelayMs,
                                               out text, out notFound, out error)) return null;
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
            if (s == null ||
                !DateTime.TryParseExact(s, TsFormats, CultureInfo.InvariantCulture,
                                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)) return null;
            return DateTime.SpecifyKind(t, DateTimeKind.Utc);
        }
    }
}
