using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>Archivos del día, reloj y arranque en sim/vivo (docs/02 §1, §5 y §7).</summary>
    public class OrbEngineDayTests
    {
        private static readonly DateTime Day = new DateTime(2027, 1, 12); // martes

        private sealed class FakeState : IDayStateSource
        {
            public int Restarts;
            public int Polls;
            public DayStateResult Next = DayStateResult.Waiting("ausente.");
            public void Restart() { Restarts++; }
            public DayStateResult Poll(DateTime sessionDateEt) { Polls++; return Next; }
        }

        /// <summary>Motor en modo sim/vivo con reloj propio; las velas entran con la hora ET.</summary>
        private sealed class Live
        {
            public readonly FakeBus Bus = new FakeBus();
            public readonly FakeState State = new FakeState();
            public readonly OrbEngine E;
            public readonly List<EngineCommand> Cmds = new List<EngineCommand>();
            public readonly List<string> Log = new List<string>();
            public DayConfigResult Config = Cfg("2027-01-12");
            public double Equity = 500;
            private double _h5 = double.MinValue, _l5 = double.MaxValue;

            public Live(Action<EngineSettings> tweak = null)
            {
                var s = new EngineSettings { RequireDayState = true, RunMode = RunMode.Sim };
                s.Params.CostRtUsd = 1.24; // ver Sim
                if (tweak != null) tweak(s);
                E = new OrbEngine(s, Bus, d => Config, State, m => Log.Add(m)) { EmitRows = false, AllowEntries = false };
            }

            public void Clock(DateTime et) { Cmds.AddRange(E.OnClock(et, SessionFilter.EtToUtc(et), Equity)); }

            public void M(DateTime et, double px)
            {
                DateTime utc = SessionFilter.EtToUtc(et);
                _h5 = Math.Max(_h5, px + 0.5);
                _l5 = Math.Min(_l5, px - 0.5);
                Cmds.AddRange(E.OnBar1m(et, utc, px, px + 0.5, px - 0.5, px, 100, Equity));
                if (et.Minute % 5 != 0) return;
                Cmds.AddRange(E.OnBar5m(et, utc, px, _h5, _l5, px));
                _h5 = double.MinValue;
                _l5 = double.MaxValue;
            }

            /// <summary>Velas de (from, to] con el reloj 2 s después de cada una.</summary>
            public void Bars(DateTime from, DateTime to, double p0, double p1, bool clock = true)
            {
                int n = (int)(to - from).TotalMinutes;
                for (int i = 1; i <= n; i++)
                {
                    double px = Math.Round((p0 + (p1 - p0) * (i - 1) / Math.Max(1, n - 1)) * 4) / 4;
                    M(from.AddMinutes(i), px);
                    if (clock) Clock(from.AddMinutes(i).AddSeconds(2));
                }
            }

            /// <summary>Niveles previos amplios. Con las velas del histórico el motor todavía no opera.</summary>
            public void History()
            {
                foreach (EtBar b in Sim.AtrHistory(Day)) Wide(b.CloseEt, b.High, b.Low);
                DateTime prev = Day.AddDays(-1);
                Wide(prev.AddHours(10), 5100, 4900);
                Wide(prev.AddHours(18).AddMinutes(1), 5090, 4950);
                Wide(Day.AddHours(9), 5001, 4999);
            }

            private void Wide(DateTime et, double h, double l)
            {
                E.OnBar1m(et, SessionFilter.EtToUtc(et), 5000, h, l, 5000, 100, Equity);
            }

            /// <summary>Arranque 09:20, archivos a las 09:30 y OR 5000–5009 hasta las 09:45.</summary>
            public void Morning()
            {
                History();
                E.OnRealtime(Et(9, 20), false);
                Clock(Et(9, 20));
                Bars(Et(9, 29), Et(9, 30), 5000, 5000);
                Bars(Et(9, 30), Et(9, 45), 5000.5, 5008.5);
            }

            public EngineCommand Enter { get { return Cmds.LastOrDefault(c => c.Kind == EngineCommandKind.Enter); } }
        }

        private static DateTime Et(int h, int m, int s = 0) { return Day.AddHours(h).AddMinutes(m).AddSeconds(s); }

        private static DayConfigResult Cfg(string date, string mode = "TRADE", int daily = 50)
        {
            return DayConfigReader.Parse("{\"date_et\":\"" + date + "\",\"mode\":\"" + mode + "\",\"instrument\":\"MES 03-27\"," +
                "\"news_block_windows\":[],\"daily_loss_usd\":" + daily + ",\"weekly_loss_usd\":100,\"equity_floor_usd\":350," +
                "\"version\":\"1.3.0\"}", Day);
        }

        private static DayStateResult State(int longs = 0, int shorts = 0, int unresolved = 0, bool winner = false,
                                            double pnl = 0, double week = 0, StateReason lockReason = StateReason.None)
        {
            var run = new DayStateRun
            {
                LongTaken = longs, ShortTaken = shorts, UnresolvedToday = unresolved, Winner = winner,
                RealizedPnlUsd = pnl, WeekPnlBeforeTodayUsd = week
            };
            return new DayStateResult(DayStateStatus.Valid, new DayState
            {
                DateEt = Day, Complete = true, LockReason = lockReason, Sim = run,
                Live = new DayStateRun { LongTaken = 9, ShortTaken = 9, Winner = true }
            }, null);
        }

        [Fact]
        public void Dia_normal_lee_al_arrancar_y_otra_vez_a_las_0930_y_opera()
        {
            var s = new Live();
            s.State.Next = State();
            s.Morning();
            Assert.Equal(BotState.Armed, s.E.State);
            Assert.Equal(1, s.State.Restarts);
            Assert.Equal(2, s.State.Polls);                 // arranque y 09:30; después no se vuelve a leer
            s.Bars(Et(9, 45), Et(9, 50), 5009, 5010);
            Assert.NotNull(s.Enter);
            Assert.True(s.Bus.Signals.Single().Taken);
        }

        [Fact]
        public void La_semana_de_day_state_limita_el_presupuesto()
        {
            // Stop de 4,5 pts ⇒ pérdida posible USD 23,74.
            var ok = new Live();
            ok.State.Next = State(week: -76.26);
            ok.Morning();
            Assert.Equal(BotState.Armed, ok.E.State);

            var s = new Live();
            s.State.Next = State(week: -76.27);
            s.Morning();
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.FilterFail, s.E.Reason);
            Assert.Contains("límite semanal", s.E.Detail);
        }

        [Fact]
        public void El_limite_de_day_config_limita_el_presupuesto()
        {
            var s = new Live { Config = Cfg("2027-01-12", daily: 23) };
            s.State.Next = State();
            s.Morning();
            Assert.Equal(StateReason.FilterFail, s.E.Reason);
            Assert.Contains("23.00 (límite diario)", s.E.Detail);
        }

        [Fact]
        public void Estado_leido_tarde_vuelve_a_evaluar_el_presupuesto_con_el_OR_ya_cerrado()
        {
            var s = new Live();
            s.Morning();
            Assert.Equal(BotState.PreMarket, s.E.State);
            s.State.Next = State(pnl: -30);
            s.Clock(Et(9, 52));
            Assert.Equal(StateReason.FilterFail, s.E.Reason);
            Assert.Contains("límite diario", s.E.Detail);
        }

        [Fact]
        public void Avisa_al_arrancar_si_no_alcanzan_las_RTH_del_ATR()
        {
            var s = new Live();
            s.E.OnRealtime(Et(9, 20), false);
            Assert.Contains(s.Log, m => m.Contains("RTH previas") && m.Contains("30 días"));
            var ok = new Live();
            ok.History();
            ok.E.OnRealtime(Et(9, 20), false);
            Assert.DoesNotContain(ok.Log, m => m.Contains("RTH previas"));
        }

        [Fact]
        public void Archivos_tarde_recorre_los_estados_y_no_persigue_senales_previas()
        {
            var s = new Live();
            s.Morning();
            s.Bars(Et(9, 45), Et(9, 50), 5009, 5010);       // rompería el OR
            Assert.Equal(BotState.PreMarket, s.E.State);
            Assert.True(s.E.OpeningRange.IsComplete);
            Assert.Null(s.Enter);
            Assert.Contains(s.Log, m => m.Contains("120 s"));

            s.State.Next = State();
            s.Clock(Et(9, 52));
            Assert.Equal(BotState.Armed, s.E.State);
            Assert.Null(s.Enter);
            s.Bars(Et(9, 50), Et(9, 55), 5010, 5011);
            Assert.NotNull(s.Enter);
        }

        [Fact]
        public void Una_vela_que_cierra_justo_al_aplicar_los_archivos_no_genera_senal()
        {
            var s = new Live();
            s.Morning();
            s.Bars(Et(9, 45), Et(9, 49), 5009, 5010);
            s.State.Next = State();
            s.Clock(Et(9, 50, 1));                           // la vela de 09:50 todavía no llegó
            Assert.Equal(BotState.Armed, s.E.State);
            s.Bars(Et(9, 49), Et(9, 50), 5010, 5010);
            Assert.Null(s.Enter);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Sin_archivos_hasta_LastEntryET_CONFIG_INVALID(bool stateMissing)
        {
            var s = new Live();
            if (stateMissing) s.State.Next = DayStateResult.Waiting("ausente.");
            else { s.State.Next = State(); s.Config = Cfg("2027-01-11"); }
            s.Morning();
            s.Bars(Et(9, 45), Et(10, 59), 5009, 5010);
            Assert.Equal(BotState.PreMarket, s.E.State);
            s.Clock(Et(11, 0, 1));
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.ConfigInvalid, s.E.Reason);
            Assert.Contains(stateMissing ? "day_state" : "día anterior", s.E.Detail);
            Assert.Null(s.Enter);
            s.Config = Cfg("2027-01-12");
            s.State.Next = State();
            s.Bars(Et(11, 0), Et(11, 10), 5010, 5011);       // llegan tarde: el día sigue anulado
            Assert.Equal(StateReason.ConfigInvalid, s.E.Reason);
            Assert.Null(s.Enter);
        }

        [Fact]
        public void Config_de_ayer_se_reemplaza_por_la_de_hoy()
        {
            var s = new Live { Config = Cfg("2027-01-11") };
            s.State.Next = State();
            s.Morning();
            Assert.Equal(BotState.PreMarket, s.E.State);
            s.Config = Cfg("2027-01-12", "NO_TRADE");
            s.Clock(Et(9, 46));
            Assert.Equal(StateReason.ModeNoTrade, s.E.Reason);
        }

        [Fact]
        public void Config_de_manana_y_estado_invalido_no_esperan()
        {
            var a = new Live { Config = Cfg("2027-01-13") };
            a.State.Next = State();
            a.Morning();
            Assert.Equal(StateReason.ConfigInvalid, a.E.Reason);

            var b = new Live();
            b.State.Next = DayStateResult.Invalid("major");
            b.Morning();
            Assert.Equal(StateReason.ConfigInvalid, b.E.Reason);
            Assert.Contains("major", b.E.Detail);
        }

        [Fact]
        public void Noticias_Manual_en_sim_vivo_CONFIG_INVALID()
        {
            var s = new Live(x => x.NewsFromDayConfig = false);
            s.State.Next = State();
            s.Morning();
            Assert.Equal(StateReason.ConfigInvalid, s.E.Reason);
            Assert.Contains("Manual", s.E.Detail);
        }

        [Fact]
        public void Reinicio_tras_un_perdedor_conserva_cupo_direccion_y_PnL()
        {
            var s = new Live();
            s.State.Next = State(longs: 1, pnl: -23.74, week: -40);
            s.Morning();
            Assert.Equal(BotState.Armed, s.E.State);
            Assert.Equal(1, s.E.TradesToday);
            Assert.Equal(-23.74, s.E.DailyPnlUsd, 6);
            Assert.Equal(-40, s.E.WeekRealizedBeforeTodayUsd);
            s.Bars(Et(9, 45), Et(9, 50), 5009, 5010);
            Assert.Null(s.Enter);
            Assert.Equal(RejectReason.DirectionDone, s.Bus.Signals.Single().Reject);
        }

        [Fact]
        public void Reinicio_tras_ganador_cupo_agotado_o_senal_sin_cierre()
        {
            var w = new Live();
            w.State.Next = State(longs: 1, winner: true, pnl: 38);
            w.Morning();
            Assert.Equal(StateReason.Winner, w.E.Reason);

            var q = new Live();
            q.State.Next = State(longs: 1, shorts: 1, pnl: -40);
            q.Morning();
            Assert.Equal(StateReason.MaxTrades, q.E.Reason);

            var u = new Live();
            u.State.Next = State(longs: 1, unresolved: 1);
            u.Morning();
            Assert.Equal(BotState.Locked, u.E.State);
            Assert.Equal(StateReason.OrderRejected, u.E.Reason);
        }

        [Fact]
        public void Bloqueo_y_perdidas_leidos_bloquean_y_RESUME_no_los_levanta()
        {
            var l = new Live();
            l.State.Next = State(lockReason: StateReason.EquityFloor);
            l.Morning();
            Assert.Equal(StateReason.EquityFloor, l.E.Reason);
            l.E.OnControl(ControlCommand.Resume);
            Assert.Equal(BotState.Locked, l.E.State);

            var w = new Live();
            w.State.Next = State(longs: 1, pnl: -20, week: -80);
            w.Morning();
            Assert.Equal(StateReason.WeeklyLoss, w.E.Reason);
        }

        [Fact]
        public void El_estado_solo_endurece_y_un_LOCK_manual_no_esconde_al_ganador()
        {
            var s = new Live();
            s.History();
            s.E.OnRealtime(Et(9, 20), false);
            s.E.OnControl(ControlCommand.Lock);
            s.State.Next = State(longs: 1, winner: true, pnl: 38);
            s.Clock(Et(9, 30));
            Assert.Equal(StateReason.ManualLock, s.E.Reason);
            s.E.OnControl(ControlCommand.Resume);
            Assert.Equal(StateReason.Winner, s.E.Reason);

            var d = new Live();
            d.History();
            d.E.OnRealtime(Et(9, 20), false);
            d.E.OnOrderRejected("rechazo");
            d.State.Next = State();                          // lock_reason null
            d.Clock(Et(9, 30));
            Assert.Equal(StateReason.OrderRejected, d.E.Reason);
        }

        [Fact]
        public void El_dia_cambia_por_reloj_antes_de_la_primera_vela()
        {
            var s = new Live();
            s.State.Next = State();
            s.Morning();
            s.E.OnConnectionLost("corte");
            s.Clock(Et(23, 59, 59));
            Assert.Equal(StateReason.Disconnected, s.E.Reason);
            s.Clock(Et(24, 0, 0));
            Assert.Equal(BotState.PreMarket, s.E.State);
            Assert.Equal(Day.AddDays(1), s.E.SessionDateEt);
            Assert.False(s.E.DayReady);
            s.M(Et(23, 59), 5000);                           // vela atrasada: no vuelve al día anterior
            Assert.Equal(Day.AddDays(1), s.E.SessionDateEt);
            Assert.Equal(BotState.PreMarket, s.E.State);
        }

        [Fact]
        public void MANUAL_LOCK_y_semanal_siguen_al_cambiar_de_dia()
        {
            var s = new Live();
            s.State.Next = State(lockReason: StateReason.WeeklyLoss);
            s.Morning();
            s.Clock(Et(24, 0, 1));
            Assert.Equal(StateReason.WeeklyLoss, s.E.Reason);
            s.Clock(new DateTime(2027, 1, 18, 0, 0, 1));    // lunes siguiente
            Assert.Equal(BotState.PreMarket, s.E.State);
        }

        [Fact]
        public void Reinicio_a_media_manana_opera_solo_velas_posteriores()
        {
            var s = new Live();
            s.History();
            s.Bars(Et(9, 30), Et(9, 45), 5000.5, 5008.5, false);  // histórico
            s.Bars(Et(9, 45), Et(10, 0), 5009, 5010, false);
            Assert.Equal(BotState.PreMarket, s.E.State);
            Assert.Empty(s.Bus.Bars);
            s.State.Next = State();
            s.E.OnRealtime(Et(10, 1), false);
            s.Clock(Et(10, 1));
            Assert.Equal(BotState.Armed, s.E.State);
            Assert.Null(s.Enter);
            s.Bars(Et(10, 0), Et(10, 5), 5010, 5011);
            Assert.NotNull(s.Enter);
        }

        [Fact]
        public void Arranque_despues_de_LastEntryET_WINDOW_CLOSED_y_un_bloqueo_se_ve_igual()
        {
            var s = new Live();
            s.History();
            s.E.OnRealtime(Et(14, 0), false);
            s.Clock(Et(14, 0));
            Assert.Equal(StateReason.WindowClosed, s.E.Reason);
            s.State.Next = State(lockReason: StateReason.DailyLoss);
            s.Clock(Et(14, 1));
            Assert.Equal(StateReason.DailyLoss, s.E.Reason);
        }

        [Fact]
        public void Senal_que_no_se_pudo_escribir_no_entra_ni_consume_cupo()
        {
            var s = new Live();
            s.State.Next = State();
            s.Morning();
            s.Bus.FailSignals = true;
            s.Bars(Et(9, 45), Et(9, 50), 5009, 5010);
            Assert.Null(s.Enter);
            Assert.Equal(0, s.E.TradesToday);
            Assert.False(s.E.HasPendingEntry);
            s.Bus.FailSignals = false;
            s.Bars(Et(9, 50), Et(9, 55), 5010, 5011);
            Assert.NotNull(s.Enter);
        }

        [Fact]
        public void Posicion_al_arrancar_bloquea_el_dia_e_impide_entradas_hasta_quedar_plana()
        {
            var s = new Live();
            s.History();
            s.E.OnRealtime(Et(9, 20), true);
            Assert.True((s.E.Impediments & EntryImpediments.StartupPosition) != 0);
            s.E.OnStartupPositionFound();
            Assert.Equal(StateReason.OrderRejected, s.E.Reason);
            Heartbeat hb;
            string err;
            Assert.True(s.E.TryBuildHeartbeat(SessionFilter.EtToUtc(Et(9, 20)), true, -1, 5003.5, out hb, out err), err);
            Assert.Equal(-1, hb.Position);
            Assert.Equal(5003.5, hb.AvgPx);
            Assert.True(s.E.TryBuildHeartbeat(SessionFilter.EtToUtc(Et(9, 20)), true, 1, 0, out hb, out err), err);
            Assert.Equal(5000, hb.AvgPx);                    // la cuenta no informa precio: último cierre

            s.E.OnStartupCloseFailed();
            Assert.Contains("ATI", s.E.Detail);
            s.E.OnControl(ControlCommand.Lock);              // un LOCK manual no tapa el bloqueo a medianoche
            s.Clock(Et(24, 0, 1));                           // sigue abierta: el bloqueo no vence a medianoche
            Assert.Equal(BotState.Locked, s.E.State);
            Assert.Contains("ATI", s.E.Detail);
            s.E.OnControl(ControlCommand.Resume);
            s.E.OnStartupFlat();
            Assert.Equal(BotState.Locked, s.E.State);
            Assert.True((s.E.Impediments & EntryImpediments.StartupPosition) == 0);
        }

        private static Live InTrade()
        {
            var s = new Live();
            s.State.Next = State();
            s.Morning();
            s.Bars(Et(9, 45), Et(9, 50), 5009, 5010);
            s.E.OnEntryFilled(s.Enter.TradeUuid, Direction.Long, 5010, Et(9, 50), SessionFilter.EtToUtc(Et(9, 50)), 0.62);
            Assert.Equal(BotState.InPosition, s.E.State);
            return s;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Trade_abierto_al_cambiar_de_dia_pide_un_cierre_y_queda_bloqueado(bool manual)
        {
            Live s = InTrade();
            if (manual) s.E.OnControl(ControlCommand.Lock);
            else Assert.Equal(1, s.E.Position);
            s.Cmds.Clear();
            s.Clock(Et(24, 0, 1));
            s.Clock(Et(24, 0, 2));
            Assert.Equal(manual ? 0 : 1, s.Cmds.Count(c => c.Kind == EngineCommandKind.Exit)); // con LOCK ya estaba pedido
            Assert.Equal(StateReason.OrderRejected, s.E.Reason);
            s.E.OnControl(ControlCommand.Resume);
            Assert.Equal(BotState.Locked, s.E.State);

            DateTime t = Et(24, 0, 3);
            s.E.OnExitOrderFailed("rechazo", t, true);
            Assert.Equal(EngineCommandKind.Exit, Assert.Single(s.E.OnTick(5009, t.AddSeconds(2), 500)).Kind);
        }

        [Fact]
        public void Equity_ilegible_con_la_entrada_en_vuelo_no_cierra_el_trade()
        {
            var s = new Live();
            s.State.Next = State();
            s.Morning();
            s.Bars(Et(9, 45), Et(9, 50), 5009, 5010);
            Assert.True(s.E.HasPendingEntry);
            s.Equity = double.NaN;
            s.Clock(Et(9, 50, 3));
            Assert.Empty(s.E.OnEntryFilled(s.Enter.TradeUuid, Direction.Long, 5010, Et(9, 50), SessionFilter.EtToUtc(Et(9, 50)), 0.62));
            Assert.Equal(BotState.InPosition, s.E.State);
        }

        [Fact]
        public void Fill_tardio_conserva_su_senal_y_uno_ajeno_no_escribe_trade()
        {
            var s = new Live();
            s.State.Next = State();
            s.Morning();
            s.Bars(Et(9, 45), Et(9, 50), 5009, 5010);
            Guid id = s.Enter.TradeUuid;
            s.E.OnEntryCancelled(id);
            DateTime utc = SessionFilter.EtToUtc(Et(9, 51));
            s.E.OnEntryFilled(id, Direction.Long, 5010, Et(9, 51), utc, 0.62);
            Assert.Equal(StateReason.OrderRejected, s.E.Reason);
            s.E.OnExitFilled(5009, Et(9, 52), utc.AddMinutes(1), 0.62, ExitSource.Engine);
            Assert.Equal(s.Bus.Signals.Single().SignalId, s.Bus.Trades.Single().SignalId);

            s.E.OnEntryFilled(Guid.NewGuid(), Direction.Long, 5010, Et(9, 53), utc.AddMinutes(2), 0.62);
            s.E.OnExitFilled(5009, Et(9, 54), utc.AddMinutes(3), 0.62, ExitSource.Engine);
            Assert.Single(s.Bus.Trades);
            Assert.Equal(2 * (-5 - 1.24), s.E.DailyPnlUsd, 6);
        }

        [Fact]
        public void Cuenta_sin_confirmar_no_arrastra_el_bloqueo_de_ayer()
        {
            var s = new Live();
            s.History();
            s.E.OnRealtime(Et(23, 30), true);
            s.E.OnConnectionLost("sin enlace");
            s.Clock(Et(24, 0, 1));
            Assert.Equal(BotState.PreMarket, s.E.State);
            Assert.True((s.E.Impediments & EntryImpediments.StartupPosition) != 0);
        }

        [Fact]
        public void Pedido_de_ATI_sobrevive_a_un_bloqueo_mas_grave_y_a_la_medianoche()
        {
            var s = new Live();
            s.History();
            s.E.OnRealtime(Et(9, 20), true);
            s.E.OnStartupPositionFound();
            s.E.OnStartupCloseFailed();
            s.Equity = 300;
            s.Clock(Et(9, 21));
            Assert.Equal(StateReason.EquityFloor, s.E.Reason);
            Assert.Contains("ATI", s.E.Detail);
            s.Clock(Et(24, 0, 1));
            Assert.Equal(StateReason.EquityFloor, s.E.Reason);
            Assert.Contains("ATI", s.E.Detail);
        }

        [Fact]
        public void Ordenes_al_arrancar_sin_cerrar_siguen_bloqueando_al_dia_siguiente()
        {
            var s = new Live();
            s.History();
            s.E.OnRealtime(Et(23, 59), true);
            s.E.OnStartupOrdersFound();
            s.Clock(Et(24, 0, 1));
            Assert.Equal(StateReason.OrderRejected, s.E.Reason);
        }

        [Fact]
        public void Historico_no_evalua_el_piso_con_la_cuenta_de_hoy()
        {
            var s = new Live { Equity = 100 };
            s.History();
            Assert.Equal(BotState.PreMarket, s.E.State);
            s.E.OnRealtime(Et(9, 20), false);
            s.Clock(Et(9, 20));
            Assert.Equal(StateReason.EquityFloor, s.E.Reason);
        }

        [Fact]
        public void Playback_no_lee_day_state_y_espera_la_config_por_velas()
        {
            var s = new Live(x => x.RequireDayState = false) { Config = Cfg("2027-01-11") };
            s.History();
            s.E.OnRealtime(Et(9, 20), false);
            s.Bars(Et(9, 30), Et(9, 45), 5000.5, 5008.5);
            Assert.Equal(BotState.PreMarket, s.E.State);
            s.Config = Cfg("2027-01-12");
            s.Bars(Et(9, 45), Et(9, 50), 5009, 5010);
            Assert.Equal(BotState.Armed, s.E.State);
            Assert.NotNull(s.Enter);                         // la config entró a las 09:46
            Assert.Equal(0, s.State.Polls);

            var late = new Live(x => x.RequireDayState = false) { Config = Cfg("2027-01-11") };
            late.History();
            late.E.OnRealtime(Et(9, 20), false);
            late.Bars(Et(9, 30), Et(11, 0), 5000.5, 5008.5);
            Assert.Equal(StateReason.ConfigInvalid, late.E.Reason);
        }
    }
}
