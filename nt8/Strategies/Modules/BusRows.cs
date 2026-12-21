// Módulo puro (sin NinjaTrader.*). Contrato: docs/03 §3, bus_schema/ 1.2.0 (bars_1m, signals, trades, heartbeat).
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>run_mode del bus: "backtest" | "sim" | "live".</summary>
    public enum RunMode { Backtest, Sim, Live }

    /// <summary>direction / side del bus: "LONG" | "SHORT".</summary>
    public enum Direction { Long, Short }

    /// <summary>signals.reject_reason (A7).</summary>
    public enum RejectReason { NewsBlock, VwapSide, VwapSlope, Room, DirectionDone, MaxTrades, OutsideWindow, Locked }

    /// <summary>trades.exit_reason (A7).</summary>
    public enum ExitReason { Stop, Target, Breakeven, TimeStop, VwapTrail, FlatEod, RiskFlatten, Manual }

    /// <summary>heartbeat.state (docs/02 §8).</summary>
    public enum BotState { PreMarket, BuildingOr, FilterCheck, Armed, InPosition, Done, Locked }

    /// <summary>heartbeat.state_reason (contrato v1.1.0). None = null.</summary>
    public enum StateReason
    {
        None,
        ConfigInvalid, ModeNoTrade, FilterFail, Winner, MaxTrades, WindowClosed,
        DailyLoss, WeeklyLoss, EquityFloor, OrderRejected, Disconnected, ManualLock
    }

    /// <summary>
    /// Validación y formato compartidos por las filas del bus. Las reglas son las del schema y las que
    /// el core valida como consumidor (docs/04 §2): una fila que el core rechazaría no se crea.
    /// </summary>
    internal static class BusFormat
    {
        internal const int StateDetailMaxLength = 200;

        private static readonly Regex InstrumentPattern =
            new Regex(@"^MES (03|06|09|12)-[0-9]{2}\z", RegexOptions.CultureInvariant);
        private static readonly Regex SemverPattern =
            new Regex(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant);
        private static readonly Regex UuidV4Pattern =
            new Regex(@"^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant);

        internal static string Wire(RunMode v)
        {
            switch (v)
            {
                case RunMode.Backtest: return "backtest";
                case RunMode.Sim: return "sim";
                case RunMode.Live: return "live";
                default: return null;
            }
        }

        internal static string Wire(Direction v)
        {
            switch (v)
            {
                case Direction.Long: return "LONG";
                case Direction.Short: return "SHORT";
                default: return null;
            }
        }

        internal static string Wire(RejectReason v)
        {
            switch (v)
            {
                case RejectReason.NewsBlock: return "NEWS_BLOCK";
                case RejectReason.VwapSide: return "VWAP_SIDE";
                case RejectReason.VwapSlope: return "VWAP_SLOPE";
                case RejectReason.Room: return "ROOM";
                case RejectReason.DirectionDone: return "DIRECTION_DONE";
                case RejectReason.MaxTrades: return "MAX_TRADES";
                case RejectReason.OutsideWindow: return "OUTSIDE_WINDOW";
                case RejectReason.Locked: return "LOCKED";
                default: return null;
            }
        }

        internal static string Wire(ExitReason v)
        {
            switch (v)
            {
                case ExitReason.Stop: return "STOP";
                case ExitReason.Target: return "TARGET";
                case ExitReason.Breakeven: return "BREAKEVEN";
                case ExitReason.TimeStop: return "TIME_STOP";
                case ExitReason.VwapTrail: return "VWAP_TRAIL";
                case ExitReason.FlatEod: return "FLAT_EOD";
                case ExitReason.RiskFlatten: return "RISK_FLATTEN";
                case ExitReason.Manual: return "MANUAL";
                default: return null;
            }
        }

        internal static string Wire(BotState v)
        {
            switch (v)
            {
                case BotState.PreMarket: return "PRE_MARKET";
                case BotState.BuildingOr: return "BUILDING_OR";
                case BotState.FilterCheck: return "FILTER_CHECK";
                case BotState.Armed: return "ARMED";
                case BotState.InPosition: return "IN_POSITION";
                case BotState.Done: return "DONE";
                case BotState.Locked: return "LOCKED";
                default: return null;
            }
        }

        internal static string Wire(StateReason v)
        {
            switch (v)
            {
                case StateReason.ConfigInvalid: return "CONFIG_INVALID";
                case StateReason.ModeNoTrade: return "MODE_NO_TRADE";
                case StateReason.FilterFail: return "FILTER_FAIL";
                case StateReason.Winner: return "WINNER";
                case StateReason.MaxTrades: return "MAX_TRADES";
                case StateReason.WindowClosed: return "WINDOW_CLOSED";
                case StateReason.DailyLoss: return "DAILY_LOSS";
                case StateReason.WeeklyLoss: return "WEEKLY_LOSS";
                case StateReason.EquityFloor: return "EQUITY_FLOOR";
                case StateReason.OrderRejected: return "ORDER_REJECTED";
                case StateReason.Disconnected: return "DISCONNECTED";
                case StateReason.ManualLock: return "MANUAL_LOCK";
                default: return null;
            }
        }

        internal static bool IsDoneReason(StateReason r)
        {
            return r == StateReason.ConfigInvalid || r == StateReason.ModeNoTrade || r == StateReason.FilterFail ||
                   r == StateReason.Winner || r == StateReason.MaxTrades || r == StateReason.WindowClosed;
        }

        internal static bool IsLockedReason(StateReason r)
        {
            return r == StateReason.DailyLoss || r == StateReason.WeeklyLoss || r == StateReason.EquityFloor ||
                   r == StateReason.OrderRejected || r == StateReason.Disconnected || r == StateReason.ManualLock;
        }

        internal static bool IsInstrument(string s)
        {
            return s != null && InstrumentPattern.IsMatch(s);
        }

        internal static bool IsSemver(string s)
        {
            return s != null && SemverPattern.IsMatch(s);
        }

        internal static bool IsUuidV4(Guid g)
        {
            return UuidV4Pattern.IsMatch(g.ToString("D"));
        }

        internal static bool IsFinite(double x)
        {
            return !double.IsNaN(x) && !double.IsInfinity(x);
        }

        /// <summary>Precio MES: finito, &gt; 0 y múltiplo de 0.25.</summary>
        internal static bool IsPrice(double x)
        {
            if (!IsFinite(x) || x <= 0) return false;
            double q = x * 4.0;
            return Math.Abs(q - Math.Round(q)) < 1e-9;
        }

        /// <summary>A lo sumo 2 decimales (columnas numeric(…,2) del core sin multipleOf: fees, r_pts, mae, mfe).</summary>
        internal static bool HasAtMostTwoDecimals(double x)
        {
            if (!IsFinite(x)) return false;
            double q = x * 100.0;
            return Math.Abs(q - Math.Round(q)) < 1e-6;
        }

        internal static string Num2(double x)
        {
            return Math.Round(x, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);
        }

        internal static string Num(double x)
        {
            return x.ToString("0.##########", CultureInfo.InvariantCulture);
        }

        internal static string TsMillis(DateTime utc)
        {
            return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }

        internal static string TsSeconds(DateTime utc)
        {
            return utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        internal static bool IsWholeMinute(DateTime t)
        {
            return t.Ticks % TimeSpan.TicksPerMinute == 0;
        }

        /// <summary>Recorta a <paramref name="max"/> unidades UTF-16 sin partir un par sustituto.</summary>
        internal static string Truncate(string s, int max)
        {
            if (s == null || s.Length <= max) return s;
            int len = max;
            if (char.IsHighSurrogate(s[len - 1])) len--;
            return s.Substring(0, len);
        }

        /// <summary>Reemplaza surrogates UTF-16 sueltos por '?' (no se pueden codificar en UTF-8).</summary>
        internal static string ReplaceLoneSurrogates(string s)
        {
            if (s == null) return null;
            StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                bool pair = char.IsHighSurrogate(ch) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]);
                bool lone = !pair && char.IsSurrogate(ch);
                if (lone && sb == null) sb = new StringBuilder(s, 0, i, s.Length);
                if (sb != null)
                {
                    if (lone) sb.Append('?');
                    else if (pair) sb.Append(ch).Append(s[i + 1]);
                    else sb.Append(ch);
                }
                if (pair) i++;
            }
            return sb == null ? s : sb.ToString();
        }

        /// <summary>Cadena JSON con comillas y escapes (RFC 8259).</summary>
        internal static void AppendJsonString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (ch < 0x20)
                            sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(ch);
                        break;
                }
            }
            sb.Append('"');
        }

        /// <summary>Campo CSV entre comillas con comillas internas duplicadas.</summary>
        internal static string CsvQuote(string s)
        {
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        internal static bool Fail(string message, out string error)
        {
            error = message;
            return false;
        }
    }

    /// <summary>Fila de <c>bars_1m</c>: vela de 1 minuto cerrada. <c>ts</c> = inicio de la vela (A2).</summary>
    public sealed class BarRow
    {
        internal const string Header = "instrument,ts,o,h,l,c,v";

        private BarRow() { }

        public string Instrument { get; private set; }
        /// <summary>Inicio de la vela, UTC (= cierre − 1 min).</summary>
        public DateTime StartUtc { get; private set; }
        public double O { get; private set; }
        public double H { get; private set; }
        public double L { get; private set; }
        public double C { get; private set; }
        public long V { get; private set; }

        /// <summary>
        /// <paramref name="closeUtc"/> es el sello de NT8 (cierre de la vela) ya convertido a UTC, en minuto exacto.
        /// La fábrica resta 1 minuto para obtener el inicio.
        /// </summary>
        public static bool TryCreate(string instrument, DateTime closeUtc, double o, double h, double l, double c, long v,
                                     out BarRow row, out string error)
        {
            row = null;
            if (!BusFormat.IsInstrument(instrument))
                return BusFormat.Fail("bars_1m: instrument inválido (se espera 'MES MM-YY' trimestral).", out error);
            if (closeUtc.Kind != DateTimeKind.Utc)
                return BusFormat.Fail("bars_1m: el cierre debe ser DateTime Kind Utc.", out error);
            if (!BusFormat.IsWholeMinute(closeUtc))
                return BusFormat.Fail("bars_1m: el cierre debe caer en minuto exacto.", out error);
            if (!BusFormat.IsPrice(o) || !BusFormat.IsPrice(h) || !BusFormat.IsPrice(l) || !BusFormat.IsPrice(c))
                return BusFormat.Fail("bars_1m: precio no positivo o no múltiplo de 0.25.", out error);
            if (h < Math.Max(o, c) || l > Math.Min(o, c) || h < l)
                return BusFormat.Fail("bars_1m: OHLC incoherente (h >= max(o,c), l <= min(o,c)).", out error);
            if (v < 0)
                return BusFormat.Fail("bars_1m: volumen negativo.", out error);

            row = new BarRow
            {
                Instrument = instrument,
                StartUtc = closeUtc.AddMinutes(-1),
                O = o, H = h, L = l, C = c, V = v
            };
            error = null;
            return true;
        }

        internal string ToCsv()
        {
            return Instrument + "," + BusFormat.TsSeconds(StartUtc) + "," + BusFormat.Num2(O) + "," + BusFormat.Num2(H) + "," +
                   BusFormat.Num2(L) + "," + BusFormat.Num2(C) + "," + V.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Valores con los que se evaluaron los filtros de una señal (<c>filters_json</c>, A8).</summary>
    public sealed class SignalFilters
    {
        private SignalFilters() { }

        public double Close { get; private set; }
        public double Orh { get; private set; }
        public double Orl { get; private set; }
        public double Vwap { get; private set; }
        public double VwapSlope { get; private set; }
        public double RoomR { get; private set; }
        public double StopPts { get; private set; }
        public bool InNewsBlock { get; private set; }

        public static bool TryCreate(double close, double orh, double orl, double vwap, double vwapSlope, double roomR,
                                     double stopPts, bool inNewsBlock, out SignalFilters filters, out string error)
        {
            filters = null;
            if (!BusFormat.IsPrice(close) || !BusFormat.IsPrice(orh) || !BusFormat.IsPrice(orl))
                return BusFormat.Fail("filters_json: close/orh/orl no positivo o no múltiplo de 0.25.", out error);
            if (!BusFormat.IsFinite(vwap) || !BusFormat.IsFinite(vwapSlope) || !BusFormat.IsFinite(roomR))
                return BusFormat.Fail("filters_json: vwap/vwap_slope/room_r no finito.", out error);
            if (!BusFormat.IsFinite(stopPts) || stopPts <= 0)
                return BusFormat.Fail("filters_json: stop_pts debe ser > 0.", out error);

            filters = new SignalFilters
            {
                Close = close, Orh = orh, Orl = orl, Vwap = vwap, VwapSlope = vwapSlope,
                RoomR = roomR, StopPts = stopPts, InNewsBlock = inNewsBlock
            };
            error = null;
            return true;
        }

        internal string ToJson()
        {
            return "{\"close\":" + BusFormat.Num2(Close) +
                   ",\"orh\":" + BusFormat.Num2(Orh) +
                   ",\"orl\":" + BusFormat.Num2(Orl) +
                   ",\"vwap\":" + BusFormat.Num(Vwap) +
                   ",\"vwap_slope\":" + BusFormat.Num(VwapSlope) +
                   ",\"room_r\":" + BusFormat.Num(RoomR) +
                   ",\"stop_pts\":" + BusFormat.Num(StopPts) +
                   ",\"in_news_block\":" + (InNewsBlock ? "true" : "false") + "}";
        }
    }

    /// <summary>Fila de <c>signals</c>: señal evaluada, tomada o rechazada.</summary>
    public sealed class SignalRow
    {
        internal const string Header = "signal_id,ts,direction,taken,reject_reason,filters_json,run_mode,strategy_version";

        private SignalRow() { }

        public Guid SignalId { get; private set; }
        /// <summary>Cierre de la vela 5m de la señal, UTC.</summary>
        public DateTime TsUtc { get; private set; }
        public Direction Direction { get; private set; }
        public bool Taken { get; private set; }
        public RejectReason? Reject { get; private set; }
        public SignalFilters Filters { get; private set; }
        public RunMode RunMode { get; private set; }
        public string StrategyVersion { get; private set; }

        /// <summary><paramref name="tsUtc"/> = cierre de la vela 5m (minuto múltiplo de 5). taken ⇔ reject == null.</summary>
        public static bool TryCreate(Guid signalId, DateTime tsUtc, Direction dir, bool taken, RejectReason? reject,
                                     SignalFilters filters, RunMode runMode, string strategyVersion,
                                     out SignalRow row, out string error)
        {
            row = null;
            if (!BusFormat.IsUuidV4(signalId))
                return BusFormat.Fail("signals: signal_id no es UUID v4.", out error);
            if (tsUtc.Kind != DateTimeKind.Utc)
                return BusFormat.Fail("signals: ts debe ser DateTime Kind Utc.", out error);
            if (!BusFormat.IsWholeMinute(tsUtc) || tsUtc.Minute % 5 != 0)
                return BusFormat.Fail("signals: ts debe ser el cierre de una vela 5m (minuto múltiplo de 5).", out error);
            if (BusFormat.Wire(dir) == null)
                return BusFormat.Fail("signals: direction inválida.", out error);
            if (taken && reject.HasValue)
                return BusFormat.Fail("signals: una señal tomada no lleva reject_reason.", out error);
            if (!taken && !reject.HasValue)
                return BusFormat.Fail("signals: una señal rechazada exige reject_reason.", out error);
            if (reject.HasValue && BusFormat.Wire(reject.Value) == null)
                return BusFormat.Fail("signals: reject_reason inválido.", out error);
            if (filters == null)
                return BusFormat.Fail("signals: filters_json es obligatorio.", out error);
            if (BusFormat.Wire(runMode) == null)
                return BusFormat.Fail("signals: run_mode inválido.", out error);
            if (!BusFormat.IsSemver(strategyVersion))
                return BusFormat.Fail("signals: strategy_version no es semver X.Y.Z.", out error);

            row = new SignalRow
            {
                SignalId = signalId, TsUtc = tsUtc, Direction = dir, Taken = taken, Reject = reject,
                Filters = filters, RunMode = runMode, StrategyVersion = strategyVersion
            };
            error = null;
            return true;
        }

        internal string ToCsv()
        {
            return SignalId.ToString("D") + "," + BusFormat.TsSeconds(TsUtc) + "," + BusFormat.Wire(Direction) + "," +
                   (Taken ? "true" : "false") + "," + (Reject.HasValue ? BusFormat.Wire(Reject.Value) : string.Empty) + "," +
                   BusFormat.CsvQuote(Filters.ToJson()) + "," + BusFormat.Wire(RunMode) + "," + StrategyVersion;
        }
    }

    /// <summary>Fila de <c>trades</c>: trade cerrado.</summary>
    public sealed class TradeRow
    {
        internal const string Header =
            "trade_uuid,signal_id,side,entry_ts,entry_px,exit_ts,exit_px,stop_px,target_px,r_pts,mae,mfe,slippage_ticks,fees,exit_reason,run_mode,strategy_version";

        private TradeRow() { }

        public Guid TradeUuid { get; private set; }
        public Guid SignalId { get; private set; }
        public Direction Side { get; private set; }
        public DateTime EntryUtc { get; private set; }
        public double EntryPx { get; private set; }
        public DateTime ExitUtc { get; private set; }
        public double ExitPx { get; private set; }
        /// <summary>Stop inicial.</summary>
        public double StopPx { get; private set; }
        /// <summary>null con ExitMode = VwapTrail.</summary>
        public double? TargetPx { get; private set; }
        public double RPts { get; private set; }
        public double Mae { get; private set; }
        public double Mfe { get; private set; }
        public int SlippageTicks { get; private set; }
        public double Fees { get; private set; }
        public ExitReason ExitReason { get; private set; }
        public RunMode RunMode { get; private set; }
        public string StrategyVersion { get; private set; }

        public static bool TryCreate(Guid tradeUuid, Guid signalId, Direction side, DateTime entryUtc, double entryPx,
                                     DateTime exitUtc, double exitPx, double stopPx, double? targetPx, double rPts,
                                     double mae, double mfe, int slippageTicks, double fees, ExitReason exitReason,
                                     RunMode runMode, string strategyVersion, out TradeRow row, out string error)
        {
            row = null;
            if (!BusFormat.IsUuidV4(tradeUuid) || !BusFormat.IsUuidV4(signalId))
                return BusFormat.Fail("trades: trade_uuid y signal_id deben ser UUID v4.", out error);
            if (BusFormat.Wire(side) == null)
                return BusFormat.Fail("trades: side inválido.", out error);
            if (entryUtc.Kind != DateTimeKind.Utc || exitUtc.Kind != DateTimeKind.Utc)
                return BusFormat.Fail("trades: entry_ts y exit_ts deben ser DateTime Kind Utc.", out error);
            if (exitUtc < entryUtc)
                return BusFormat.Fail("trades: exit_ts anterior a entry_ts.", out error);
            if (!BusFormat.IsPrice(entryPx) || !BusFormat.IsPrice(exitPx) || !BusFormat.IsPrice(stopPx) ||
                (targetPx.HasValue && !BusFormat.IsPrice(targetPx.Value)))
                return BusFormat.Fail("trades: precio no positivo o no múltiplo de 0.25.", out error);
            if (!BusFormat.HasAtMostTwoDecimals(rPts) || rPts <= 0)
                return BusFormat.Fail("trades: r_pts debe ser > 0 con a lo sumo 2 decimales.", out error);
            if (!BusFormat.HasAtMostTwoDecimals(mae) || mae < 0 || !BusFormat.HasAtMostTwoDecimals(mfe) || mfe < 0)
                return BusFormat.Fail("trades: mae/mfe deben ser >= 0 con a lo sumo 2 decimales.", out error);
            if (!BusFormat.HasAtMostTwoDecimals(fees) || fees < 0)
                return BusFormat.Fail("trades: fees debe ser >= 0 con a lo sumo 2 decimales.", out error);
            if (BusFormat.Wire(exitReason) == null)
                return BusFormat.Fail("trades: exit_reason inválido.", out error);
            if (BusFormat.Wire(runMode) == null)
                return BusFormat.Fail("trades: run_mode inválido.", out error);
            if (!BusFormat.IsSemver(strategyVersion))
                return BusFormat.Fail("trades: strategy_version no es semver X.Y.Z.", out error);

            row = new TradeRow
            {
                TradeUuid = tradeUuid, SignalId = signalId, Side = side, EntryUtc = entryUtc, EntryPx = entryPx,
                ExitUtc = exitUtc, ExitPx = exitPx, StopPx = stopPx, TargetPx = targetPx, RPts = rPts,
                Mae = mae, Mfe = mfe, SlippageTicks = slippageTicks, Fees = fees, ExitReason = exitReason,
                RunMode = runMode, StrategyVersion = strategyVersion
            };
            error = null;
            return true;
        }

        internal string ToCsv()
        {
            var sb = new StringBuilder(256);
            sb.Append(TradeUuid.ToString("D")).Append(',')
              .Append(SignalId.ToString("D")).Append(',')
              .Append(BusFormat.Wire(Side)).Append(',')
              .Append(BusFormat.TsMillis(EntryUtc)).Append(',')
              .Append(BusFormat.Num2(EntryPx)).Append(',')
              .Append(BusFormat.TsMillis(ExitUtc)).Append(',')
              .Append(BusFormat.Num2(ExitPx)).Append(',')
              .Append(BusFormat.Num2(StopPx)).Append(',')
              .Append(TargetPx.HasValue ? BusFormat.Num2(TargetPx.Value) : string.Empty).Append(',')
              .Append(BusFormat.Num2(RPts)).Append(',')
              .Append(BusFormat.Num2(Mae)).Append(',')
              .Append(BusFormat.Num2(Mfe)).Append(',')
              .Append(SlippageTicks.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(BusFormat.Num2(Fees)).Append(',')
              .Append(BusFormat.Wire(ExitReason)).Append(',')
              .Append(BusFormat.Wire(RunMode)).Append(',')
              .Append(StrategyVersion);
            return sb.ToString();
        }
    }

    /// <summary>Contenido de <c>heartbeat.json</c> (contrato v1.1.0+).</summary>
    public sealed class Heartbeat
    {
        private Heartbeat() { }

        public DateTime TsUtc { get; private set; }
        public BotState State { get; private set; }
        public int Position { get; private set; }
        public double? AvgPx { get; private set; }
        public double DailyPnl { get; private set; }
        public bool Connected { get; private set; }
        public string StrategyVersion { get; private set; }
        public StateReason Reason { get; private set; }
        /// <summary>null o 1–200 caracteres. Sin rutas de usuario ni datos de cuenta.</summary>
        public string StateDetail { get; private set; }

        /// <summary>
        /// Valida las reglas if/then del schema: avg_px null ⇔ position 0; DONE y LOCKED exigen un motivo de su grupo;
        /// los demás estados exigen motivo None; detalle null si el motivo es None. Un detalle vacío cuenta como null;
        /// uno de más de 200 caracteres se recorta.
        /// </summary>
        public static bool TryCreate(DateTime tsUtc, BotState state, int position, double? avgPx, double dailyPnl,
                                     bool connected, string strategyVersion, StateReason reason, string stateDetail,
                                     out Heartbeat hb, out string error)
        {
            hb = null;
            if (tsUtc.Kind != DateTimeKind.Utc)
                return BusFormat.Fail("heartbeat: ts debe ser DateTime Kind Utc.", out error);
            if (BusFormat.Wire(state) == null)
                return BusFormat.Fail("heartbeat: state inválido.", out error);
            if (position == 0 && avgPx.HasValue)
                return BusFormat.Fail("heartbeat: avg_px debe ser null con position 0.", out error);
            if (position != 0 && (!avgPx.HasValue || !BusFormat.IsFinite(avgPx.Value) || avgPx.Value <= 0))
                return BusFormat.Fail("heartbeat: avg_px debe ser > 0 con posición abierta.", out error);
            if (!BusFormat.IsFinite(dailyPnl))
                return BusFormat.Fail("heartbeat: daily_pnl no finito.", out error);
            if (!BusFormat.IsSemver(strategyVersion))
                return BusFormat.Fail("heartbeat: strategy_version no es semver X.Y.Z.", out error);
            if (reason != StateReason.None && BusFormat.Wire(reason) == null)
                return BusFormat.Fail("heartbeat: state_reason inválido.", out error);
            if (state == BotState.Done && !BusFormat.IsDoneReason(reason))
                return BusFormat.Fail("heartbeat: DONE exige un state_reason de DONE.", out error);
            if (state == BotState.Locked && !BusFormat.IsLockedReason(reason))
                return BusFormat.Fail("heartbeat: LOCKED exige un state_reason de LOCKED.", out error);
            if (state != BotState.Done && state != BotState.Locked && reason != StateReason.None)
                return BusFormat.Fail("heartbeat: state_reason debe ser null fuera de DONE/LOCKED.", out error);

            string detail = string.IsNullOrEmpty(stateDetail) ? null : stateDetail;
            if (reason == StateReason.None && detail != null)
                return BusFormat.Fail("heartbeat: state_detail debe ser null si state_reason es null.", out error);

            hb = new Heartbeat
            {
                TsUtc = tsUtc, State = state, Position = position, AvgPx = avgPx, DailyPnl = dailyPnl,
                Connected = connected, StrategyVersion = strategyVersion, Reason = reason,
                StateDetail = BusFormat.Truncate(BusFormat.ReplaceLoneSurrogates(detail), BusFormat.StateDetailMaxLength)
            };
            error = null;
            return true;
        }

        internal string ToJson()
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"ts\":\"").Append(BusFormat.TsMillis(TsUtc)).Append('"')
              .Append(",\"state\":\"").Append(BusFormat.Wire(State)).Append('"')
              .Append(",\"position\":").Append(Position.ToString(CultureInfo.InvariantCulture))
              .Append(",\"avg_px\":").Append(AvgPx.HasValue ? BusFormat.Num(AvgPx.Value) : "null")
              .Append(",\"daily_pnl\":").Append(BusFormat.Num2(DailyPnl))
              .Append(",\"connected\":").Append(Connected ? "true" : "false")
              .Append(",\"strategy_version\":\"").Append(StrategyVersion).Append('"')
              .Append(",\"state_reason\":");
            if (Reason == StateReason.None)
                sb.Append("null");
            else
                sb.Append('"').Append(BusFormat.Wire(Reason)).Append('"');
            sb.Append(",\"state_detail\":");
            if (StateDetail == null)
                sb.Append("null");
            else
                BusFormat.AppendJsonString(sb, StateDetail);
            sb.Append('}');
            return sb.ToString();
        }
    }
}
