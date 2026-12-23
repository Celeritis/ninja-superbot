using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>IBusWriter en memoria.</summary>
    internal sealed class FakeBus : IBusWriter
    {
        public readonly List<BarRow> Bars = new List<BarRow>();
        public readonly List<SignalRow> Signals = new List<SignalRow>();
        public readonly List<TradeRow> Trades = new List<TradeRow>();
        public int Flushes;

        public BusResult Enqueue(BarRow row) { Bars.Add(row); return BusResult.Success; }
        public BusResult Enqueue(SignalRow row) { Signals.Add(row); return BusResult.Success; }
        public BusResult Enqueue(TradeRow row) { Trades.Add(row); return BusResult.Success; }
        public bool FailSignals;
        public BusResult WriteNow(SignalRow row)
        {
            if (FailSignals) return BusResult.Failure("signals: prueba.");
            Signals.Add(row);
            return BusResult.Success;
        }
        public bool HasPendingTradingRows { get { return false; } }
        public BusResult Flush() { Flushes++; return BusResult.Success; }
        public BusResult WriteHeartbeat(Heartbeat hb) { return BusResult.Success; }
        public int PendingRows { get { return 0; } }
    }

    /// <summary>
    /// Arnés: alimenta velas 1m (y arma las 5m) en ET, con la RTH previa y el overnight para los niveles.
    /// OR típico: 09:31–09:45 sube de 5000,5 a 5008,5 con ±0,5 ⇒ ORH 5009, ORL 5000, ORw 9 (stop 18 ticks, target 32).
    /// CostRtUSD = 1,24 (las comisiones de estos fills) para que ese OR pase el filtro de costo; los filtros con los
    /// valores de docs/02 §9 se prueban en <see cref="DayFilterTests"/>.
    /// </summary>
    internal sealed class Sim
    {
        public readonly FakeBus Bus = new FakeBus();
        public readonly OrbEngine E;
        public readonly List<EngineCommand> Cmds = new List<EngineCommand>();
        public readonly List<string> Log = new List<string>();
        public DayConfigResult Config;
        public bool FiveMinuteFirst; // NT8 suele entregar BIP 0 antes que BIP 1 con el mismo sello
        public double Equity = 500;

        private double _o5, _h5, _l5, _c5;
        private bool _has5;
        private DateTime _bucket5;

        public Sim(Action<EngineSettings> tweak = null)
        {
            var s = new EngineSettings { NewsFromDayConfig = false, RunMode = RunMode.Backtest };
            s.Params.CostRtUsd = 1.24;
            if (tweak != null) tweak(s);
            E = new OrbEngine(s, Bus, d => Config, null, m => Log.Add(m));
        }

        public static DateTime Et(DateTime day, int h, int m) { return day.Date.AddHours(h).AddMinutes(m); }

        public void M(DateTime et, double h, double l, double c, long v = 100)
        {
            // Vela 5m que contiene esta 1m: cierre en el próximo múltiplo de 5 min (como NT8).
            DateTime bucket = et.AddMinutes((5 - et.Minute % 5) % 5);
            if (_has5 && bucket != _bucket5) _has5 = false;
            _bucket5 = bucket;
            if (!_has5) { _o5 = c; _h5 = h; _l5 = l; _has5 = true; }
            if (h > _h5) _h5 = h;
            if (l < _l5) _l5 = l;
            _c5 = c;
            bool close5 = et.Minute % 5 == 0;
            DateTime utc = SessionFilter.EtToUtc(et);
            if (close5 && FiveMinuteFirst) Fire5(et, utc);
            Cmds.AddRange(E.OnBar1m(et, utc, c, h, l, c, v, Equity));
            if (close5 && !FiveMinuteFirst) Fire5(et, utc);
        }

        private void Fire5(DateTime et, DateTime utc)
        {
            Cmds.AddRange(E.OnBar5m(et, utc, _o5, _h5, _l5, _c5));
            _has5 = false;
        }

        /// <summary>Velas de cierre en (from, to] con cierres lineales redondeados a tick y rango ±0,5.</summary>
        public void Ramp(DateTime fromEt, DateTime toEt, double startPx, double endPx)
        {
            int n = (int)(toEt - fromEt).TotalMinutes;
            for (int i = 1; i <= n; i++)
            {
                double px = startPx + (endPx - startPx) * (i - 1) / Math.Max(1, n - 1);
                px = Math.Round(px * 4) / 4;
                M(fromEt.AddMinutes(i), px + 0.5, px - 0.5, px);
            }
        }

        /// <summary>RTH anteriores a la previa, para el ATR(14): con la de <see cref="History"/>, rango 200 cada una.</summary>
        public static IEnumerable<EtBar> AtrHistory(DateTime sessionDay, int rth = 14, double range = 200)
        {
            var days = new List<DateTime>();
            DateTime d = PrevWeekday(sessionDay);
            while (days.Count < rth) days.Insert(0, d = PrevWeekday(d));
            return days.Select(x => new EtBar(Et(x, 16, 0), 5000, 5000 + range / 2, 5000 - range / 2, 5000, 100));
        }

        private static DateTime PrevWeekday(DateTime d)
        {
            do d = d.AddDays(-1); while (d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday);
            return d;
        }

        /// <summary>Solo la primera vez: en el segundo día de una prueba esas velas son repetidas y se ignoran.</summary>
        public void AtrWarmup(DateTime sessionDay)
        {
            foreach (EtBar b in AtrHistory(sessionDay))
                E.OnBar1m(b.CloseEt, SessionFilter.EtToUtc(b.CloseEt), b.Open, b.High, b.Low, b.Close, b.Volume, Equity);
            Bus.Bars.Clear();
        }

        /// <summary>RTH previa (H 5100 / L 4900) y overnight (5050 ± 40) para que el espacio no limite.</summary>
        public void History(DateTime sessionDay)
        {
            if (E.SessionDateEt == DateTime.MinValue) AtrWarmup(sessionDay);
            DateTime prev = PrevWeekday(sessionDay);
            M(Et(prev, 10, 0), 5100, 4900, 5000);
            M(Et(prev, 16, 0), 5001, 4999, 5000);
            M(Et(prev, 18, 1), 5090, 4950, 5000);
            M(Et(sessionDay, 9, 0), 5001, 4999, 5000);
        }

        /// <summary>Historia + OR estándar (ORH 5009, ORL 5000) cerrado con la vela 09:45.</summary>
        public void UpToOr(DateTime day)
        {
            History(day);
            Ramp(Et(day, 9, 30), Et(day, 9, 45), 5000.5, 5008.5);
        }

        public EngineCommand Last(EngineCommandKind k)
        {
            return Cmds.LastOrDefault(c => c.Kind == k);
        }
    }

    public class OrbEngineTests
    {
        private static readonly DateTime Day = new DateTime(2027, 1, 12); // martes, horario estándar (UTC−5)

        private static DateTime Et(int h, int m) { return Sim.Et(Day, h, m); }
        private static DateTime Utc(DateTime et) { return SessionFilter.EtToUtc(et); }

        private static Sim LongSignalAt0950(bool fiveFirst = false)
        {
            var s = new Sim { FiveMinuteFirst = fiveFirst };
            s.UpToOr(Day);
            Assert.Equal(BotState.Armed, s.E.State);
            s.Ramp(Et(9, 45), Et(9, 50), 5009, 5010);
            return s;
        }

        [Fact]
        public void OR_se_cierra_con_la_vela_0945_y_la_primera_senal_es_0950()
        {
            Sim s = LongSignalAt0950();
            Assert.Equal(5009, s.E.OpeningRange.High);
            Assert.Equal(5000, s.E.OpeningRange.Low);
            SignalRow sig = Assert.Single(s.Bus.Signals);
            Assert.True(sig.Taken);
            Assert.Equal(Direction.Long, sig.Direction);
            Assert.Equal(Utc(Et(9, 50)), sig.TsUtc);
            Assert.Equal(new DateTime(2027, 1, 12, 14, 50, 0, DateTimeKind.Utc), sig.TsUtc);
            EngineCommand enter = s.Last(EngineCommandKind.Enter);
            Assert.NotNull(enter);
            Assert.Equal(18, enter.StopTicks);
            Assert.Equal(32, enter.TargetTicks);
        }

        [Fact]
        public void La_vela_0945_que_hace_el_maximo_del_OR_no_genera_senal()
        {
            // 09:35/09:40 con máximo 5005; la vela de 09:45 sube a 5009 y cierra 5008,5 (> 5005).
            // Si la señal se evaluara antes de cerrar el OR habría un long falso.
            var s = new Sim();
            s.History(Day);
            s.Ramp(Et(9, 30), Et(9, 40), 5000.5, 5004.5);
            s.Ramp(Et(9, 40), Et(9, 45), 5006, 5008.5);
            Assert.Equal(BotState.Armed, s.E.State);
            Assert.Empty(s.Bus.Signals);
            Assert.Null(s.Last(EngineCommandKind.Enter));
        }

        [Fact]
        public void Mismo_resultado_si_la_5m_llega_antes_que_la_1m()
        {
            Sim a = LongSignalAt0950(false);
            Sim b = LongSignalAt0950(true);
            Assert.Equal(a.Bus.Signals.Single().Filters.Vwap, b.Bus.Signals.Single().Filters.Vwap, 10);
            Assert.Equal(a.Bus.Signals.Single().Filters.VwapSlope, b.Bus.Signals.Single().Filters.VwapSlope, 10);
            Assert.Equal(a.Bus.Bars.Count, b.Bus.Bars.Count);
        }

        [Fact]
        public void Sin_la_1m_de_cierre_el_VWAP_no_usa_un_minuto_posterior()
        {
            var s = new Sim { FiveMinuteFirst = true };
            s.UpToOr(Day);
            s.Ramp(Et(9, 45), Et(9, 49), 5009, 5010);      // falta la 1m de 09:50
            s.Cmds.AddRange(s.E.OnBar5m(Et(9, 50), Utc(Et(9, 50)), 5009, 5010.5, 5008.5, 5010));
            Assert.Empty(s.Bus.Signals);                     // espera a la 1m
            s.M(Et(9, 51), 6000.5, 5999.5, 6000, 100000);    // llega una 1m posterior con precio extremo
            SignalRow sig = Assert.Single(s.Bus.Signals);
            Assert.True(sig.Filters.Vwap < 5010, "el VWAP no debe incluir la vela de 09:51");
        }

        [Fact]
        public void Trade_ganador_break_even_target_y_DONE_WINNER()
        {
            Sim s = LongSignalAt0950();
            EngineCommand enter = s.Last(EngineCommandKind.Enter);
            s.Cmds.AddRange(s.E.OnEntryFilled(enter.TradeUuid, enter.Side, 5010.25, Et(9, 50), Utc(Et(9, 50)), 0.62));
            Assert.Equal(BotState.InPosition, s.E.State);
            Assert.Equal(1, s.E.Position);
            Assert.Equal(5010.25, s.E.AvgPx);

            s.Cmds.AddRange(s.E.OnTick(5014.75, Et(9, 52), 500));       // +4,5 = 1R
            EngineCommand be = s.Last(EngineCommandKind.MoveStop);
            Assert.NotNull(be);
            Assert.Equal(5010.5, be.StopPx);

            s.Cmds.AddRange(s.E.OnTick(5018.25, Et(9, 58), 500));
            s.Cmds.AddRange(s.E.OnExitFilled(5018.25, Et(9, 58), Utc(Et(9, 58)), 0.62, ExitSource.ProfitTarget));
            TradeRow t = Assert.Single(s.Bus.Trades);
            Assert.Equal(ExitReason.Target, t.ExitReason);
            Assert.Equal(enter.TradeUuid, t.TradeUuid);
            Assert.Equal(s.Bus.Signals.Single().SignalId, t.SignalId);
            Assert.Equal(5005.75, t.StopPx);
            Assert.Equal(5018.25, t.TargetPx);
            Assert.Equal(4.5, t.RPts);
            Assert.Equal(1.24, t.Fees);
            Assert.Equal(1, t.SlippageTicks);   // entrada 5010,25 vs cierre 5010
            Assert.Equal(8, t.Mfe);
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.Winner, s.E.Reason);
            Assert.Equal(8 * 5 - 1.24, s.E.DailyPnlUsd, 6);
        }

        [Fact]
        public void Noticia_bloquea_la_ejecucion_de_las_1000_y_permite_las_1005()
        {
            var s = new Sim();
            s.UpToOr(Day);
            s.Ramp(Et(9, 45), Et(9, 55), 5007, 5008);     // dentro del OR
            s.Ramp(Et(9, 55), Et(10, 0), 5009, 5010);     // 10:00 cierra 5010 > ORH
            SignalRow blocked = Assert.Single(s.Bus.Signals);
            Assert.False(blocked.Taken);
            Assert.Equal(RejectReason.NewsBlock, blocked.Reject);
            Assert.True(blocked.Filters.InNewsBlock);
            Assert.Equal(BotState.Armed, s.E.State);

            s.Ramp(Et(10, 0), Et(10, 5), 5010.5, 5011);
            Assert.Equal(2, s.Bus.Signals.Count);
            Assert.True(s.Bus.Signals[1].Taken);
            Assert.NotNull(s.Last(EngineCommandKind.Enter));
        }

        [Fact]
        public void Perdedor_vuelve_a_ARMED_y_la_misma_direccion_queda_usada()
        {
            Sim s = LongSignalAt0950();
            EngineCommand enter = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(enter.TradeUuid, enter.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            s.E.OnTick(5005.5, Et(9, 53), 500);
            s.E.OnExitFilled(5005.5, Et(9, 53), Utc(Et(9, 53)), 0.62, ExitSource.StopLoss);
            Assert.Equal(ExitReason.Stop, s.Bus.Trades.Single().ExitReason);
            Assert.Equal(BotState.Armed, s.E.State);

            s.Ramp(Et(9, 53), Et(9, 55), 5009.5, 5010);   // nuevo cierre > ORH
            SignalRow again = s.Bus.Signals.Last();
            Assert.Equal(RejectReason.DirectionDone, again.Reject);
        }

        [Fact]
        public void Dos_perdedores_DONE_MAX_TRADES_o_LOCKED_si_llega_al_limite_diario()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e1 = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e1.TradeUuid, e1.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            s.E.OnExitFilled(5005.5, Et(9, 53), Utc(Et(9, 53)), 0.62, ExitSource.StopLoss); // −22,5 − 1,24

            s.Ramp(Et(9, 53), Et(10, 15), 5004, 4999.5); // short: cierre 10:15 < ORL 5000
            EngineCommand e2 = s.Last(EngineCommandKind.Enter);
            Assert.Equal(Direction.Short, e2.Side);
            s.E.OnEntryFilled(e2.TradeUuid, e2.Side, 4999.5, Et(10, 15), Utc(Et(10, 15)), 0.62);
            s.E.OnExitFilled(5000, Et(10, 20), Utc(Et(10, 20)), 0.62, ExitSource.Engine); // −2,5 − 1,24
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.MaxTrades, s.E.Reason);
            Assert.Equal(2, s.Bus.Trades.Count);
        }

        [Fact]
        public void Limite_diario_bloquea_y_cierra()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e1 = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e1.TradeUuid, e1.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            s.E.OnExitFilled(5005.5, Et(9, 53), Utc(Et(9, 53)), 0.62, ExitSource.StopLoss); // −23,74
            s.Ramp(Et(9, 53), Et(10, 15), 5004, 4999.5);
            EngineCommand e2 = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e2.TradeUuid, e2.Side, 4999.5, Et(10, 15), Utc(Et(10, 15)), 0.62);
            var cmds = s.E.OnTick(5005, Et(10, 16), 500); // −27,5 − 0,62 ⇒ día −51,86
            Assert.Equal(BotState.Locked, s.E.State);
            Assert.Equal(StateReason.DailyLoss, s.E.Reason);
            EngineCommand exit = Assert.Single(cmds);
            Assert.Equal(EngineCommandKind.Exit, exit.Kind);
            Assert.Equal(ExitReason.RiskFlatten, exit.Reason);
            s.E.OnExitFilled(5005, Et(10, 16), Utc(Et(10, 16)), 0.62, ExitSource.Engine);
            Assert.Equal(ExitReason.RiskFlatten, s.Bus.Trades.Last().ExitReason);
            Assert.Equal(BotState.Locked, s.E.State);
        }

        [Fact]
        public void Time_stop_pide_salida_y_registra_TIME_STOP()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            Assert.Empty(s.E.OnTick(5011, Et(10, 49), 500));
            var cmds = s.E.OnTick(5011, Et(10, 50), 500);
            Assert.Equal(ExitReason.TimeStop, Assert.Single(cmds).Reason);
            Assert.Empty(s.E.OnTick(5011, Et(10, 50), 500)); // no repite
            s.E.OnExitFilled(5010.75, Et(10, 50), Utc(Et(10, 50)), 0.62, ExitSource.Engine);
            TradeRow t = s.Bus.Trades.Single();
            Assert.Equal(ExitReason.TimeStop, t.ExitReason);
            Assert.Equal(1, t.SlippageTicks); // entrada 5010 = cierre; salida 5010,75 vs 5011 pedido
        }

        [Fact]
        public void Flat_1550_cierra_con_FLAT_EOD()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            s.E.OnTick(5013, Et(9, 51), 500); // +3 (< 1R) mantiene
            s.Cmds.Clear();
            s.M(Et(15, 49), 5013.5, 5012.5, 5013);
            Assert.Null(s.Last(EngineCommandKind.Exit));
            s.M(Et(15, 50), 5013.5, 5012.5, 5013);
            Assert.Equal(ExitReason.FlatEod, s.Last(EngineCommandKind.Exit).Reason);
        }

        [Fact]
        public void Sin_senal_hasta_las_1100_DONE_WINDOW_CLOSED()
        {
            var s = new Sim();
            s.UpToOr(Day);
            s.Ramp(Et(9, 45), Et(10, 55), 5004, 5005);
            Assert.Equal(BotState.Armed, s.E.State);
            s.Ramp(Et(10, 55), Et(11, 0), 5005, 5005);
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.WindowClosed, s.E.Reason);
        }

        [Fact]
        public void OR_angosto_no_paga_el_costo_DONE_FILTER_FAIL()
        {
            var s = new Sim();
            s.History(Day);
            s.Ramp(Et(9, 30), Et(9, 45), 5000.5, 5002.5); // ORw 3 ⇒ stop 1,5: R USD 7,50
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.FilterFail, s.E.Reason);
            Assert.Contains("Costo", s.E.Detail);
        }

        [Fact]
        public void Sin_niveles_previos_DONE_FILTER_FAIL()
        {
            var s = new Sim();
            s.AtrWarmup(Day);
            s.M(Sim.Et(Day.AddDays(-1), 16, 0), 5001, 4999, 5000);
            s.Ramp(Et(9, 30), Et(9, 45), 5000.5, 5008.5); // sin velas overnight
            Assert.Equal(StateReason.FilterFail, s.E.Reason);
            Assert.Contains("overnight", s.E.Detail);
        }

        [Fact]
        public void Espacio_menor_a_1R_rechaza_ROOM()
        {
            var s = new Sim();
            s.AtrWarmup(Day);
            DateTime prev = Day.AddDays(-1);
            s.M(Sim.Et(prev, 10, 0), 5012, 4900, 5000);  // PDH 5012: 2 pts sobre el cierre 5010 < 4,5
            s.M(Sim.Et(prev, 18, 1), 5005, 4950, 5000);
            s.Ramp(Et(9, 30), Et(9, 45), 5000.5, 5008.5);
            s.Ramp(Et(9, 45), Et(9, 50), 5009, 5010);
            Assert.Equal(RejectReason.Room, s.Bus.Signals.Single().Reject);
            Assert.Equal(2.0 / 4.5, s.Bus.Signals.Single().Filters.RoomR, 6);
        }

        [Fact]
        public void DayConfig_ausente_con_fuente_DayConfig_CONFIG_INVALID()
        {
            var s = new Sim(st => st.NewsFromDayConfig = true);
            s.Config = DayConfigResult_Missing();
            s.UpToOr(Day);
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.ConfigInvalid, s.E.Reason);
            Assert.Contains("ausente", s.E.Detail);
        }

        [Fact]
        public void DayConfig_NO_TRADE_DONE_MODE_NO_TRADE()
        {
            var s = new Sim(st => st.NewsFromDayConfig = true);
            s.Config = DayConfigReader.Parse(Json("NO_TRADE", "[]"), Day);
            Assert.Equal(DayConfigStatus.Valid, s.Config.Status);
            s.UpToOr(Day);
            Assert.Equal(StateReason.ModeNoTrade, s.E.Reason);
        }

        [Fact]
        public void DayConfig_valido_usa_sus_ventanas_y_endurece_limites()
        {
            var s = new Sim(st => st.NewsFromDayConfig = true);
            s.Config = DayConfigReader.Parse(Json("TRADE", "[\"09:48-09:52\"]", daily: 30), Day);
            s.UpToOr(Day);
            Assert.Equal(30, s.E.Limits.DailyLossUsd);
            s.Ramp(Et(9, 45), Et(9, 50), 5009, 5010);
            Assert.Equal(RejectReason.NewsBlock, s.Bus.Signals.Single().Reject);
        }

        [Fact]
        public void DayConfig_invalido_CONFIG_INVALID()
        {
            var s = new Sim(st => st.NewsFromDayConfig = true);
            s.Config = DayConfigReader.Parse(Json("TRADE", "[]"), Day.AddDays(-1)); // date_et ≠ sesión
            Assert.Equal(DayConfigStatus.Invalid, s.Config.Status);
            s.UpToOr(Day);
            Assert.Equal(StateReason.ConfigInvalid, s.E.Reason);
        }

        [Fact]
        public void NewsBlockWindows_manual_invalido_CONFIG_INVALID()
        {
            var s = new Sim(st => st.ManualNewsWindows = "10:05-09:58");
            s.UpToOr(Day);
            Assert.Equal(StateReason.ConfigInvalid, s.E.Reason);
        }

        [Fact]
        public void Variante_B_CONFIG_INVALID()
        {
            var s = new Sim(st => st.VariantB = true);
            s.UpToOr(Day);
            Assert.Equal(StateReason.ConfigInvalid, s.E.Reason);
        }

        [Fact]
        public void Error_de_parametros_CONFIG_INVALID()
        {
            var s = new Sim(st => st.ParamError = "LastEntryET inválido.");
            s.UpToOr(Day);
            Assert.Equal(StateReason.ConfigInvalid, s.E.Reason);
            Assert.Equal("LastEntryET inválido.", s.E.Detail);
        }

        [Fact]
        public void LOCK_manual_cierra_y_RESUME_vuelve_a_ARMED()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            var cmds = s.E.OnControl(ControlCommand.Lock);
            Assert.Equal(ExitReason.Manual, Assert.Single(cmds).Reason);
            Assert.Equal(StateReason.ManualLock, s.E.Reason);
            s.E.OnExitFilled(5009, Et(9, 51), Utc(Et(9, 51)), 0.62, ExitSource.Engine);
            Assert.Equal(ExitReason.Manual, s.Bus.Trades.Single().ExitReason);
            Assert.Equal(BotState.Locked, s.E.State);
            s.E.OnControl(ControlCommand.Resume);
            Assert.Equal(BotState.Armed, s.E.State);
            Assert.Equal(StateReason.None, s.E.Reason);
        }

        [Fact]
        public void RESUME_no_levanta_un_bloqueo_de_riesgo()
        {
            Sim s = LongSignalAt0950();
            s.E.OnOrderRejected("rechazo de prueba");
            Assert.Equal(StateReason.OrderRejected, s.E.Reason);
            s.E.OnControl(ControlCommand.Resume);
            Assert.Equal(BotState.Locked, s.E.State);
            Assert.Equal(StateReason.OrderRejected, s.E.Reason);
        }

        [Fact]
        public void Fill_de_entrada_con_LOCK_pendiente_sale_inmediatamente()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnConnectionLost("sin datos");
            var cmds = s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            Assert.Equal(ExitReason.RiskFlatten, Assert.Single(cmds).Reason);
            Assert.Equal(StateReason.Disconnected, s.E.Reason);
        }

        [Fact]
        public void Piso_de_equity_bloquea_y_persiste_al_dia_siguiente()
        {
            var s = new Sim();
            s.UpToOr(Day);
            s.Equity = 349;
            s.M(Et(9, 46), 5005, 5004, 5004.5);
            Assert.Equal(StateReason.EquityFloor, s.E.Reason);
            s.Equity = 500;
            s.M(Sim.Et(Day.AddDays(1), 9, 0), 5001, 4999, 5000);
            Assert.Equal(BotState.Locked, s.E.State);
            Assert.Equal(StateReason.EquityFloor, s.E.Reason);
        }

        [Fact]
        public void Perdida_semanal_acumula_dias_y_se_reinicia_el_lunes()
        {
            var s = new Sim(st => st.ParamLimits = new RiskLimits(50, 48, 350));
            // Martes: pierde 23,74.
            s.UpToOr(Day);
            s.Ramp(Et(9, 45), Et(9, 50), 5009, 5010);
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            s.E.OnExitFilled(5005.5, Et(9, 53), Utc(Et(9, 53)), 0.62, ExitSource.StopLoss);
            // Miércoles: la pérdida posible (23,74) entra en los 24,26 que restan; con slippage, semana −48,73 ≤ −48.
            DateTime wed = Day.AddDays(1);
            s.UpToOr(wed);
            Assert.Equal(-23.74, s.E.WeekRealizedBeforeTodayUsd, 6);
            s.Ramp(Sim.Et(wed, 9, 45), Sim.Et(wed, 9, 50), 5009, 5010);
            EngineCommand e2 = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e2.TradeUuid, e2.Side, 5010, Sim.Et(wed, 9, 50), Utc(Sim.Et(wed, 9, 50)), 0.62);
            s.E.OnExitFilled(5005.25, Sim.Et(wed, 9, 53), Utc(Sim.Et(wed, 9, 53)), 0.62, ExitSource.StopLoss);
            Assert.Equal(StateReason.WeeklyLoss, s.E.Reason);
            // Jueves sigue bloqueado; el lunes siguiente arranca de nuevo.
            s.M(Sim.Et(wed.AddDays(1), 9, 0), 5001, 4999, 5000);
            Assert.Equal(StateReason.WeeklyLoss, s.E.Reason);
            DateTime monday = new DateTime(2027, 1, 18);
            s.M(Sim.Et(monday, 9, 0), 5001, 4999, 5000);
            Assert.Equal(BotState.PreMarket, s.E.State);
            Assert.Equal(0, s.E.WeekRealizedBeforeTodayUsd);
        }

        [Fact]
        public void Horario_de_verano_misma_logica_ET_distinto_UTC()
        {
            var day = new DateTime(2027, 3, 16); // martes después del cambio (14/03/2027): UTC−4
            var s = new Sim();
            s.UpToOr(day);
            s.Ramp(Sim.Et(day, 9, 45), Sim.Et(day, 9, 50), 5009, 5010);
            Assert.Equal(new DateTime(2027, 3, 16, 13, 50, 0, DateTimeKind.Utc), s.Bus.Signals.Single().TsUtc);
        }

        [Fact]
        public void Historico_sin_emitir_filas_y_heartbeat_valido()
        {
            var s = new Sim();
            s.E.EmitRows = false;
            s.UpToOr(Day);
            s.Ramp(Et(9, 45), Et(9, 50), 5009, 5010);
            Assert.Empty(s.Bus.Signals);
            Assert.Empty(s.Bus.Bars);
            Assert.NotNull(s.Last(EngineCommandKind.Enter)); // el motor decide igual (reconstruye el día)

            Heartbeat hb;
            string err;
            Assert.True(s.E.TryBuildHeartbeat(Utc(Et(9, 50)), true, out hb, out err), err);
            Assert.Equal(BotState.Armed, hb.State);
        }

        [Fact]
        public void Heartbeat_en_DONE_lleva_motivo()
        {
            var s = new Sim(st => st.VariantB = true);
            s.UpToOr(Day);
            Heartbeat hb;
            string err;
            Assert.True(s.E.TryBuildHeartbeat(Utc(Et(9, 50)), true, out hb, out err), err);
            Assert.Equal(StateReason.ConfigInvalid, hb.Reason);
            Assert.NotNull(hb.StateDetail);
        }

        // ---------- hallazgos de risk-reviewer (F1a) ----------

        [Fact]
        public void LOCK_antes_de_la_config_y_RESUME_no_saltea_NO_TRADE()
        {
            var s = new Sim(st => st.NewsFromDayConfig = true);
            s.Config = DayConfigReader.Parse(Json("NO_TRADE", "[]"), Day);
            s.History(Day);                               // llega hasta 09:00 ET
            s.E.OnControl(ControlCommand.Lock);
            s.Ramp(Et(9, 30), Et(9, 40), 5000.5, 5004.5); // config se lee con LOCK activo
            s.E.OnControl(ControlCommand.Resume);
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.ModeNoTrade, s.E.Reason);
        }

        [Fact]
        public void LOCK_antes_de_la_config_y_RESUME_no_saltea_CONFIG_INVALID()
        {
            var s = new Sim(st => st.NewsFromDayConfig = true);
            s.Config = DayConfigResult_Missing();
            s.History(Day);
            s.E.OnControl(ControlCommand.Lock);
            s.Ramp(Et(9, 30), Et(9, 40), 5000.5, 5004.5);
            s.E.OnControl(ControlCommand.Resume);
            Assert.Equal(StateReason.ConfigInvalid, s.E.Reason);
        }

        [Fact]
        public void Ganador_cerrado_bajo_LOCK_y_RESUME_queda_DONE_WINNER()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            s.E.OnControl(ControlCommand.Lock);
            s.E.OnExitFilled(5013, Et(9, 52), Utc(Et(9, 52)), 0.62, ExitSource.Engine); // +15 − 1,24
            s.E.OnControl(ControlCommand.Resume);
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.Winner, s.E.Reason);
        }

        [Fact]
        public void Fill_de_entrada_desconocido_se_cierra_y_cuenta()
        {
            Sim s = LongSignalAt0950();
            var cmds = s.E.OnEntryFilled(Guid.NewGuid(), Direction.Short, 5010, Et(9, 51), Utc(Et(9, 51)), 0.62);
            EngineCommand exit = Assert.Single(cmds);
            Assert.Equal(EngineCommandKind.Exit, exit.Kind);
            Assert.Equal(Direction.Short, exit.Side);
            Assert.Equal(BotState.Locked, s.E.State);
            Assert.Equal(-1, s.E.Position);
            s.E.OnExitFilled(5011, Et(9, 52), Utc(Et(9, 52)), 0.62, ExitSource.Engine);
            Assert.Equal(-5 - 1.24, s.E.RealizedTodayUsd, 6);
            Assert.Equal(0, s.E.Position);
        }

        [Fact]
        public void Salida_rechazada_se_reintenta_en_el_proximo_tick()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            Assert.Single(s.E.OnConnectionLost("caída"));
            DateTime t0 = Et(9, 51);
            Assert.Empty(s.E.OnExitOrderFailed("rechazo", t0, true)); // no reintenta en el mismo evento
            Assert.Equal(StateReason.Disconnected, s.E.Reason);       // misma severidad: conserva el primer motivo
            Assert.Empty(s.E.OnTick(5009, t0.AddMilliseconds(500), 500)); // espera 1 s
            EngineCommand retry = Assert.Single(s.E.OnTick(5009, t0.AddSeconds(1), 500));
            Assert.Equal(ExitReason.RiskFlatten, retry.Reason);
            Assert.Empty(s.E.OnTick(5009, t0.AddSeconds(1), 500));
        }

        [Fact]
        public void FLAT_EOD_rechazado_se_reintenta_con_su_motivo()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            s.Cmds.Clear();
            s.M(Et(15, 50), 5011.5, 5010.5, 5011);
            Assert.Equal(ExitReason.FlatEod, s.Last(EngineCommandKind.Exit).Reason);
            s.E.OnExitOrderFailed("rechazo", Et(15, 50), true);
            Assert.Equal(ExitReason.FlatEod, Assert.Single(s.E.OnTick(5011, Et(15, 50).AddSeconds(1), 500)).Reason);
        }

        [Fact]
        public void Reintentos_con_espera_creciente_y_tope()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            Assert.Single(s.E.OnOrderRejected("stop rechazado")); // pide flatten
            DateTime t = Et(9, 51);
            s.E.OnExitOrderFailed("rechazo", t, true);           // 1er rechazo
            int orders = 0;
            for (int i = 0; i < 600; i++)                       // 10 min de ticks cada 1 s, rechazando cada salida
            {
                DateTime now = t.AddSeconds(i);
                var cmds = s.E.OnTick(5009, now, 500);
                if (cmds.Count > 0)
                {
                    orders++;
                    s.E.OnExitOrderFailed("rechazo", now, true);
                }
            }
            Assert.Equal(OrbEngine.ExitRetryDelaysSec.Length - 1, orders); // la 1ª salida salió en OnOrderRejected
            Assert.True(s.E.FlattenFailed);
            Assert.Contains("ATI", s.E.Detail);
        }

        [Fact]
        public void Salida_cancelada_se_reintenta_sin_bloquear()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            s.Cmds.Clear();
            s.M(Et(15, 50), 5011.5, 5010.5, 5011);
            s.E.OnExitOrderFailed("cancelada", Et(15, 50), false);
            Assert.Equal(BotState.InPosition, s.E.State);
            Assert.Equal(ExitReason.FlatEod, Assert.Single(s.E.OnTick(5011, Et(15, 50).AddSeconds(2), 500)).Reason);
        }

        [Fact]
        public void Conciliacion_cierra_la_posicion_real_y_bloquea()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            s.E.OnExitFilled(5018, Et(9, 55), Utc(Et(9, 55)), 0.62, ExitSource.ProfitTarget);
            // La salida a mercado cruzada llena después del target: NT8 queda short 1.
            s.E.OnExitFilled(5018, Et(9, 55), Utc(Et(9, 55)), 0.62, ExitSource.Engine);
            Assert.Equal(BotState.Locked, s.E.State);
            var cmds = s.E.OnPositionMismatch(-1, "Posición NT8 -1 ≠ motor 0.");
            EngineCommand f = Assert.Single(cmds);
            Assert.Equal(EngineCommandKind.FlattenAll, f.Kind);
            Assert.Equal(Direction.Short, f.Side);
            Assert.Empty(s.E.OnPositionMismatch(0, "ok"));
        }

        [Fact]
        public void LOCK_manual_tapado_por_riesgo_persiste_al_dia_siguiente()
        {
            Sim s = LongSignalAt0950();
            s.E.OnControl(ControlCommand.Lock);
            s.E.OnOrderRejected("x");                          // misma o menor gravedad: sigue MANUAL
            s.Equity = 300;
            s.M(Et(9, 51), 5010.5, 5009.5, 5010);
            Assert.Equal(StateReason.EquityFloor, s.E.Reason);
            Assert.True(s.E.ManualLockActive);

            var s2 = new Sim();
            s2.UpToOr(Day);
            s2.E.OnOrderRejected("x");
            s2.E.OnControl(ControlCommand.Lock);               // queda registrado aunque el motivo visible sea otro
            Assert.Equal(StateReason.OrderRejected, s2.E.Reason);
            s2.M(Sim.Et(Day.AddDays(1), 9, 0), 5001, 4999, 5000);
            Assert.Equal(BotState.Locked, s2.E.State);
            Assert.Equal(StateReason.ManualLock, s2.E.Reason);
            s2.E.OnControl(ControlCommand.Resume);
            Assert.Equal(BotState.PreMarket, s2.E.State);
        }

        [Fact]
        public void RESUME_con_riesgo_activo_apaga_el_manual_pero_no_desbloquea()
        {
            var s = new Sim();
            s.UpToOr(Day);
            s.E.OnControl(ControlCommand.Lock);
            s.E.OnOrderRejected("x");
            s.E.OnConnectionLost("y");
            s.E.OnControl(ControlCommand.Resume);
            Assert.Equal(BotState.Locked, s.E.State);
            Assert.False(s.E.ManualLockActive);
            s.M(Sim.Et(Day.AddDays(1), 9, 0), 5001, 4999, 5000);
            Assert.Equal(BotState.PreMarket, s.E.State);    // ORDER_REJECTED no sobrevive al día; el manual ya no está
        }

        [Fact]
        public void LOCK_por_rechazo_escala_a_EQUITY_FLOOR()
        {
            Sim s = LongSignalAt0950();
            s.E.OnOrderRejected("x");
            Assert.Equal(StateReason.OrderRejected, s.E.Reason);
            s.Equity = 300;
            s.M(Et(9, 51), 5010.5, 5009.5, 5010);
            Assert.Equal(StateReason.EquityFloor, s.E.Reason);
        }

        [Fact]
        public void Equity_desconocido_sin_posicion_no_bloquea_pero_impide_la_entrada()
        {
            foreach (double unknown in new[] { double.NaN, 0.0, -1.0 })
            {
                var s = new Sim { Equity = unknown };
                s.UpToOr(Day);
                Assert.Equal(BotState.Armed, s.E.State);
                s.Ramp(Et(9, 45), Et(9, 50), 5009, 5010);
                Assert.Null(s.Last(EngineCommandKind.Enter));
                Assert.Empty(s.Bus.Signals);
                Assert.Equal(0, s.E.TradesToday);
                Assert.Equal(EntryImpediments.EquityUnknown, s.E.Impediments);
                s.Equity = 500;                               // vuelve la lectura: la próxima señal sí entra
                s.Ramp(Et(9, 50), Et(9, 55), 5010.5, 5011);
                Assert.NotNull(s.Last(EngineCommandKind.Enter));
            }
        }

        [Fact]
        public void Equity_desconocido_con_posicion_cierra_y_bloquea_DISCONNECTED()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5010, Et(9, 50), Utc(Et(9, 50)), 0.62);
            List<EngineCommand> cmds = s.E.OnTick(5010.25, Et(9, 51), 0);
            Assert.Equal(EngineCommandKind.Exit, Assert.Single(cmds).Kind);
            Assert.Equal(StateReason.Disconnected, s.E.Reason);
        }

        [Fact]
        public void Sin_AllowEntries_no_hay_entradas_ni_cupo_usado()
        {
            var s = new Sim();
            s.E.AllowEntries = false;
            s.UpToOr(Day);
            s.Ramp(Et(9, 45), Et(9, 50), 5009, 5010);
            Assert.Null(s.Last(EngineCommandKind.Enter));
            Assert.Equal(0, s.E.TradesToday);
            Assert.False(s.E.HasPendingEntry);
            Assert.Empty(s.Bus.Signals);
            s.E.AllowEntries = true;
            s.Ramp(Et(9, 50), Et(9, 55), 5010.5, 5011);
            Assert.NotNull(s.Last(EngineCommandKind.Enter));
        }

        [Fact]
        public void Entrada_rechazada_libera_la_pendiente_y_bloquea()
        {
            Sim s = LongSignalAt0950();
            EngineCommand e = s.Last(EngineCommandKind.Enter);
            Assert.Empty(s.E.OnEntryRejected(e.TradeUuid, "rechazo"));
            Assert.False(s.E.HasPendingEntry);
            Assert.Equal(StateReason.OrderRejected, s.E.Reason);
        }

        private static DayConfigResult DayConfigResult_Missing()
        {
            using (var dir = new TempDir())
            {
                return DayConfigReader.Load(dir.File("day_config.json"), Day);
            }
        }

        private static string Json(string mode, string windows, double daily = 50)
        {
            return "{\"date_et\":\"2027-01-12\",\"mode\":\"" + mode + "\",\"instrument\":\"MES 03-27\"," +
                   "\"news_block_windows\":" + windows + ",\"daily_loss_usd\":" +
                   daily.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                   ",\"weekly_loss_usd\":100,\"equity_floor_usd\":350,\"version\":\"1.2.0\"}";
        }
    }
}
