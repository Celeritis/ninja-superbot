using System;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    internal static class T
    {
        public static DateTime Et(int y, int mo, int d, int h, int mi)
        {
            return new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Unspecified);
        }

        public static DateTime Utc(int y, int mo, int d, int h, int mi)
        {
            return new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc);
        }
    }

    public class VwapCalcTests
    {
        [Fact]
        public void Excluye_la_vela_que_cierra_0930_y_promedia_TP_por_volumen()
        {
            var v = new VwapCalc();
            v.StartSession(T.Et(2027, 1, 12, 0, 0));
            Assert.False(v.AddBar1m(T.Et(2027, 1, 12, 9, 30), 100, 90, 95, 1000));
            Assert.False(v.HasValue);
            Assert.True(v.AddBar1m(T.Et(2027, 1, 12, 9, 31), 12, 9, 9, 100));   // TP 10
            Assert.True(v.AddBar1m(T.Et(2027, 1, 12, 9, 32), 22, 19, 19, 300));  // TP 20
            Assert.Equal((10.0 * 100 + 20.0 * 300) / 400, v.Value, 10);
        }

        [Fact]
        public void Ignora_otro_dia_y_velas_repetidas()
        {
            var v = new VwapCalc();
            v.StartSession(T.Et(2027, 1, 12, 0, 0));
            Assert.False(v.AddBar1m(T.Et(2027, 1, 11, 9, 31), 10, 10, 10, 1));
            Assert.True(v.AddBar1m(T.Et(2027, 1, 12, 9, 31), 10, 10, 10, 1));
            Assert.False(v.AddBar1m(T.Et(2027, 1, 12, 9, 31), 50, 50, 50, 1));
            Assert.Equal(10.0, v.Value, 10);
        }

        [Fact]
        public void Pendiente_compara_contra_la_foto_de_tres_velas_5m_atras()
        {
            var v = new VwapCalc();
            v.StartSession(T.Et(2027, 1, 12, 0, 0));
            double[] px = { 100, 102, 104, 110 };
            double slope;
            for (int i = 0; i < px.Length; i++)
            {
                // Una vela 1m por foto basta para el test: VWAP acumulado.
                v.AddBar1m(T.Et(2027, 1, 12, 9, 35 + 5 * i), px[i], px[i], px[i], 1);
                v.Snapshot5m();
                if (i < 3) Assert.False(v.TryGetSlope(out slope));
            }
            Assert.True(v.TryGetSlope(out slope));
            double first = 100.0;
            double last = (100.0 + 102 + 104 + 110) / 4;
            Assert.Equal(last - first, slope, 10);
        }
    }

    public class PreMarketLevelsTests
    {
        private static void Bar(PreMarketLevels lv, DateTime et, double h, double l, double c)
        {
            lv.AddBar1m(et, h, l, c);
        }

        [Fact]
        public void PDH_PDL_PDC_de_RTH_y_ON_desde_las_18()
        {
            var lv = new PreMarketLevels();
            Bar(lv, T.Et(2027, 1, 11, 9, 30), 999, 1, 500);      // cierre 09:30: no es RTH ni cuenta como ON del 12
            Bar(lv, T.Et(2027, 1, 11, 9, 31), 5010, 5000, 5005);
            Bar(lv, T.Et(2027, 1, 11, 15, 59), 5030, 4990, 5020);
            Bar(lv, T.Et(2027, 1, 11, 16, 0), 5025, 5015, 5018);
            Bar(lv, T.Et(2027, 1, 11, 16, 30), 6000, 4000, 5000); // post-cierre: no cuenta
            Bar(lv, T.Et(2027, 1, 11, 18, 1), 5040, 5012, 5030);
            Bar(lv, T.Et(2027, 1, 12, 3, 0), 5050, 5008, 5045);
            Bar(lv, T.Et(2027, 1, 12, 9, 30), 5047, 5041, 5044);

            Levels l;
            string err;
            Assert.True(lv.TryGetLevels(T.Et(2027, 1, 12, 0, 0), out l, out err), err);
            Assert.Equal(5030, l.Pdh);
            Assert.Equal(4990, l.Pdl);
            Assert.Equal(5018, l.Pdc);
            Assert.Equal(5050, l.Onh);
            Assert.Equal(5008, l.Onl);
        }

        [Fact]
        public void Lunes_toma_el_viernes_como_RTH_previa_y_ON_desde_el_domingo()
        {
            var lv = new PreMarketLevels();
            Bar(lv, T.Et(2027, 1, 8, 10, 0), 5100, 5050, 5060);   // viernes
            Bar(lv, T.Et(2027, 1, 10, 18, 1), 5120, 5110, 5115);  // domingo
            Bar(lv, T.Et(2027, 1, 11, 8, 0), 5125, 5090, 5100);   // lunes pre-market
            Levels l;
            string err;
            Assert.True(lv.TryGetLevels(T.Et(2027, 1, 11, 0, 0), out l, out err), err);
            Assert.Equal(5100, l.Pdh);
            Assert.Equal(5125, l.Onh);
            Assert.Equal(5090, l.Onl);
        }

        [Fact]
        public void Sin_RTH_previa_o_sin_ON_no_hay_niveles()
        {
            var lv = new PreMarketLevels();
            Levels l;
            string err;
            Bar(lv, T.Et(2027, 1, 12, 3, 0), 10, 9, 9);
            Assert.False(lv.TryGetLevels(T.Et(2027, 1, 12, 0, 0), out l, out err));
            Assert.Contains("RTH", err);

            var lv2 = new PreMarketLevels();
            Bar(lv2, T.Et(2027, 1, 11, 10, 0), 10, 9, 9);
            Assert.False(lv2.TryGetLevels(T.Et(2027, 1, 12, 0, 0), out l, out err));
            Assert.Contains("overnight", err);
        }

        [Fact]
        public void Room_al_nivel_mas_cercano_en_la_direccion()
        {
            var l = new Levels(pdh: 5030, pdl: 4990, pdc: 5018, onh: 5050, onl: 5008);
            Assert.Equal(5, l.RoomPts(Direction.Long, 5025));
            Assert.Equal(20, l.RoomPts(Direction.Long, 5030)); // el nivel igual al precio no cuenta
            Assert.True(double.IsPositiveInfinity(l.RoomPts(Direction.Long, 5060)));
            Assert.Equal(17, l.RoomPts(Direction.Short, 5025));
            Assert.True(double.IsPositiveInfinity(l.RoomPts(Direction.Short, 4980)));
        }
    }

    public class SignalOrbTests
    {
        private static OrbParams P() { return new OrbParams(); }

        [Fact]
        public void OR_con_tres_velas_y_ancho()
        {
            var or = new OpeningRange(15);
            or.Add(T.Et(2027, 1, 12, 9, 35), 5010, 5004);
            Assert.False(or.IsComplete);
            or.Add(T.Et(2027, 1, 12, 9, 40), 5012, 5006);
            or.Add(T.Et(2027, 1, 12, 9, 45), 5009, 5003);
            Assert.True(or.IsComplete);
            Assert.Equal(5012, or.High);
            Assert.Equal(5003, or.Low);
            Assert.Equal(9, or.Width);
            Assert.Equal(5007.5, or.Mid);
            or.Add(T.Et(2027, 1, 12, 9, 50), 6000, 4000); // una cuarta vela no entra
            Assert.Equal(5012, or.High);
        }

        [Theory]
        [InlineData(0.30, 18.0, true)]    // 0,30 × 60 = 18, inclusivo
        [InlineData(0.30, 18.25, false)]
        [InlineData(0.45, 27.0, true)]
        [InlineData(0.45, 27.25, false)]
        [InlineData(0.0, 500.0, true)]    // sin máximo
        public void Filtro_de_ancho_por_ATR_inclusivo(double maxAtr, double orw, bool ok)
        {
            OrbParams p = P();
            p.OrwMaxAtr = maxAtr;
            Assert.Equal(ok, OrbMath.WidthOk(orw, 60, p));
        }

        [Fact]
        public void Valores_por_defecto_de_la_spec()
        {
            OrbParams p = P();
            Assert.Equal(14, p.AtrDays);
            Assert.Equal(0.30, p.OrwMaxAtr);
            Assert.Equal(0.5, p.StopFactor);
            Assert.Equal(0.15, p.MaxCostR);
            Assert.Equal(4.40, p.CostRtUsd);
        }

        [Theory]
        [InlineData(23, false)] // 5,75 pts = USD 28,75 ⇒ 4,31
        [InlineData(24, true)]  // 6 pts = USD 30 ⇒ 4,50
        public void Filtro_de_costo_exige_6_puntos(int stopTicks, bool ok)
        {
            Assert.Equal(ok, OrbMath.CostOk(stopTicks, P()));
        }

        [Theory]
        [InlineData(4.0, 8, 14)]     // 0,5×4 = 2 pts, sin mínimo; target floor(14,4) = 14
        [InlineData(6.25, 13, 23)]   // 3,125 ⇒ ↑ 3,25 = 13 ticks; floor(23,4) = 23
        [InlineData(9.0, 18, 32)]    // 4,5 = 18 ticks; floor(32,4) = 32
        [InlineData(11.75, 24, 43)]  // 5,875 ⇒ ↑ 6,0 = 24 ticks; floor(43,2) = 43
        [InlineData(14.0, 28, 50)]   // 7 pts: sin tope; floor(50,4) = 50
        [InlineData(42.75, 86, 154)] // 21,375 ⇒ ↑ 21,5 = 86 ticks; floor(154,8) = 154
        public void Stop_medio_rango_y_redondeo(double orw, int stopTicks, int targetTicks)
        {
            int st = OrbMath.StopTicks(orw, P());
            Assert.Equal(stopTicks, st);
            Assert.Equal(targetTicks, OrbMath.TargetTicks(st, P()));
        }

        [Fact]
        public void Candidata_solo_fuera_del_OR()
        {
            Assert.Equal(Direction.Long, SignalOrb.Candidate(5012.25, 5012, 5003));
            Assert.Equal(Direction.Short, SignalOrb.Candidate(5002.75, 5012, 5003));
            Assert.Null(SignalOrb.Candidate(5012, 5012, 5003));
            Assert.Null(SignalOrb.Candidate(5003, 5012, 5003));
        }

        private static SignalContext LongOk()
        {
            return new SignalContext
            {
                Close = 5014, Orh = 5012, Orl = 5003, Vwap = 5010, VwapSlope = 0.5, RoomPts = 10, StopPts = 4.5,
                InEntryWindow = true
            };
        }

        [Fact]
        public void Long_valida_se_toma()
        {
            Assert.Null(SignalOrb.Evaluate(Direction.Long, LongOk()));
        }

        [Fact]
        public void Orden_de_rechazo()
        {
            var c = LongOk();
            c.InEntryWindow = false; c.MaxTradesReached = true; c.DirectionDone = true; c.InNewsBlock = true;
            c.Vwap = 5020; c.VwapSlope = -1; c.RoomPts = 1;
            Assert.Equal(RejectReason.OutsideWindow, SignalOrb.Evaluate(Direction.Long, c));
            c.InEntryWindow = true;
            Assert.Equal(RejectReason.MaxTrades, SignalOrb.Evaluate(Direction.Long, c));
            c.MaxTradesReached = false;
            Assert.Equal(RejectReason.DirectionDone, SignalOrb.Evaluate(Direction.Long, c));
            c.DirectionDone = false;
            Assert.Equal(RejectReason.NewsBlock, SignalOrb.Evaluate(Direction.Long, c));
            c.InNewsBlock = false;
            Assert.Equal(RejectReason.VwapSide, SignalOrb.Evaluate(Direction.Long, c));
            c.Vwap = 5010;
            Assert.Equal(RejectReason.VwapSlope, SignalOrb.Evaluate(Direction.Long, c));
            c.VwapSlope = 0; // pendiente 0 permite long
            Assert.Equal(RejectReason.Room, SignalOrb.Evaluate(Direction.Long, c));
            c.RoomPts = 4.5; // espacio = 1R exacto permite
            Assert.Null(SignalOrb.Evaluate(Direction.Long, c));
        }

        [Fact]
        public void Short_espejo()
        {
            var c = new SignalContext
            {
                Close = 5001, Orh = 5012, Orl = 5003, Vwap = 5005, VwapSlope = 0, RoomPts = double.PositiveInfinity,
                StopPts = 4.5, InEntryWindow = true
            };
            Assert.Null(SignalOrb.Evaluate(Direction.Short, c));
            c.VwapSlope = 0.25;
            Assert.Equal(RejectReason.VwapSlope, SignalOrb.Evaluate(Direction.Short, c));
            c.VwapSlope = -1; c.Vwap = 5000;
            Assert.Equal(RejectReason.VwapSide, SignalOrb.Evaluate(Direction.Short, c));
        }
    }

    public class ConnectionGateTests
    {
        [Fact]
        public void Connecting_inicial_no_bloquea()
        {
            var g = new ConnectionGate();
            Assert.False(g.ShouldLock(LinkState.Connecting, LinkState.Connecting));
            Assert.False(g.ShouldLock(LinkState.Connected, LinkState.Connecting));
            Assert.False(g.ShouldLock(LinkState.Connected, LinkState.Connected));
        }

        [Theory]
        [InlineData(LinkState.Connecting, LinkState.Connected)]
        [InlineData(LinkState.Connected, LinkState.Connecting)]
        [InlineData(LinkState.Down, LinkState.Connected)]
        [InlineData(LinkState.Connected, LinkState.Down)]
        public void Tras_conectar_cualquier_corte_bloquea(LinkState orders, LinkState prices)
        {
            var g = new ConnectionGate();
            Assert.False(g.ShouldLock(LinkState.Connected, LinkState.Connected));
            Assert.True(g.ShouldLock(orders, prices));
        }

        [Fact]
        public void Con_datos_en_tiempo_real_un_Connecting_bloquea()
        {
            var g = new ConnectionGate();
            Assert.False(g.ShouldLock(LinkState.Connecting, LinkState.Connecting));
            g.MarkConnected();
            Assert.True(g.ShouldLock(LinkState.Connecting, LinkState.Connecting));
        }

        [Theory]
        [InlineData(LinkState.Down, LinkState.Connecting)]
        [InlineData(LinkState.Connecting, LinkState.Down)]
        [InlineData(LinkState.Down, LinkState.Down)]
        public void Enlace_caido_antes_de_conectar_bloquea(LinkState orders, LinkState prices)
        {
            Assert.True(new ConnectionGate().ShouldLock(orders, prices));
        }
    }

    public class RiskGuardTests
    {
        private static RiskLimits Spec() { return new RiskLimits(50, 100, 350); }

        [Fact]
        public void Sin_violacion()
        {
            Assert.Equal(StateReason.None, RiskGuard.Check(Spec(), -49.99, -50, 450));
        }

        [Fact]
        public void Diario_bloquea_al_llegar_al_limite()
        {
            Assert.Equal(StateReason.DailyLoss, RiskGuard.Check(Spec(), -50, 0, 450));
        }

        [Fact]
        public void Semanal_suma_la_semana_previa_y_el_dia()
        {
            Assert.Equal(StateReason.WeeklyLoss, RiskGuard.Check(Spec(), -10, -90, 450));
            Assert.Equal(StateReason.WeeklyLoss, RiskGuard.Check(Spec(), 0, -100, 450)); // lunes no llega: bloqueado
        }

        [Fact]
        public void Piso_de_equity_estricto_y_con_prioridad()
        {
            Assert.Equal(StateReason.None, RiskGuard.Check(Spec(), 0, 0, 350));
            Assert.Equal(StateReason.EquityFloor, RiskGuard.Check(Spec(), -60, -200, 349.99));
        }

        [Fact]
        public void No_finito_bloquea()
        {
            Assert.Equal(StateReason.DailyLoss, RiskGuard.Check(Spec(), double.NaN, 0, 450));
            Assert.Equal(StateReason.DailyLoss, RiskGuard.Check(Spec(), 0, double.PositiveInfinity, 450));
        }

        [Theory]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        [InlineData(0.0)]
        [InlineData(-10.0)]
        public void Equity_desconocido_no_es_piso_pero_las_perdidas_se_evaluan(double equity)
        {
            Assert.False(RiskGuard.IsEquityKnown(equity));
            Assert.Equal(StateReason.None, RiskGuard.Check(Spec(), 0, 0, equity));
            Assert.Equal(StateReason.DailyLoss, RiskGuard.Check(Spec(), -50, 0, equity));
        }

        [Fact]
        public void Day_config_solo_endurece()
        {
            string json = "{\"date_et\":\"2027-01-12\",\"mode\":\"TRADE\",\"instrument\":\"MES 03-27\"," +
                          "\"news_block_windows\":[],\"daily_loss_usd\":5000,\"weekly_loss_usd\":80," +
                          "\"equity_floor_usd\":300,\"version\":\"1.2.0\"}";
            DayConfigResult r = DayConfigReader.Parse(json, T.Et(2027, 1, 12, 0, 0));
            Assert.Equal(DayConfigStatus.Valid, r.Status);
            RiskLimits eff = RiskLimits.Effective(Spec(), r.Config);
            Assert.Equal(50, eff.DailyLossUsd);    // 5000 no afloja
            Assert.Equal(80, eff.WeeklyLossUsd);   // 80 endurece
            Assert.Equal(350, eff.EquityFloorUsd); // 300 no baja el piso
            RiskLimits spec = Spec();
            Assert.Same(spec, RiskLimits.Effective(spec, null));
        }

        [Theory]
        [InlineData(2027, 1, 11, 2027, 1, 11)] // lunes
        [InlineData(2027, 1, 15, 2027, 1, 11)] // viernes
        [InlineData(2027, 1, 17, 2027, 1, 11)] // domingo
        public void Semana_empieza_el_lunes(int y, int m, int d, int ey, int em, int ed)
        {
            Assert.Equal(new DateTime(ey, em, ed), RiskGuard.WeekStart(new DateTime(y, m, d)));
        }
    }

    public class TradeManagerTests
    {
        private static TradeManager Long(double entry = 5014, int stopTicks = 18, int targetTicks = 32)
        {
            return new TradeManager(Guid.NewGuid(), Guid.NewGuid(), Direction.Long, 5013.75, entry,
                T.Et(2027, 1, 12, 9, 50), T.Utc(2027, 1, 12, 14, 50), stopTicks, targetTicks, new OrbParams());
        }

        [Fact]
        public void Bracket_desde_el_fill()
        {
            TradeManager t = Long();
            Assert.Equal(4.5, t.StopPts);
            Assert.Equal(5009.5, t.StopPx);
            Assert.Equal(5022, t.TargetPx);
        }

        [Fact]
        public void Break_even_a_1R_una_sola_vez()
        {
            TradeManager t = Long();
            Assert.Equal(ManageAction.None, t.OnPrice(5018.25, T.Et(2027, 1, 12, 9, 55)));
            Assert.Equal(ManageAction.MoveStopToBreakeven, t.OnPrice(5018.5, T.Et(2027, 1, 12, 9, 56)));
            Assert.Equal(5014.25, t.StopPx);
            Assert.Equal(ManageAction.None, t.OnPrice(5019, T.Et(2027, 1, 12, 9, 57)));
            Assert.Equal(ExitReason.Breakeven, t.ClassifyExit(ExitSource.StopLoss, null));
        }

        [Fact]
        public void Short_break_even_espejo()
        {
            var t = new TradeManager(Guid.NewGuid(), Guid.NewGuid(), Direction.Short, 5001, 5001,
                T.Et(2027, 1, 12, 9, 50), T.Utc(2027, 1, 12, 14, 50), 12, 21, new OrbParams());
            Assert.Equal(5004, t.StopPx);
            Assert.Equal(4995.75, t.TargetPx);
            Assert.Equal(ManageAction.MoveStopToBreakeven, t.OnPrice(4998, T.Et(2027, 1, 12, 9, 51)));
            Assert.Equal(5000.75, t.StopPx);
        }

        [Fact]
        public void Time_stop_a_60_min_con_PnL_actual_menor_a_medio_R()
        {
            TradeManager t = Long();
            Assert.Equal(ManageAction.None, t.OnPrice(5015, T.Et(2027, 1, 12, 10, 49)));
            // 60 min, PnL 2 pts < 2,25 (0,5R) ⇒ salir.
            Assert.Equal(ManageAction.ExitTimeStop, t.OnPrice(5016, T.Et(2027, 1, 12, 10, 50)));
            Assert.Equal(ExitReason.TimeStop, t.ClassifyExit(ExitSource.Engine, ExitReason.TimeStop));
        }

        [Fact]
        public void Time_stop_no_sale_con_medio_R_o_mas()
        {
            TradeManager t = Long();
            Assert.Equal(ManageAction.None, t.OnPrice(5016.25, T.Et(2027, 1, 12, 10, 55)));
            // Lectura aprobada: PnL actual, no MFE. Si luego cae bajo 0,5R tras los 60 min, sale.
            Assert.Equal(ManageAction.ExitTimeStop, t.OnPrice(5015, T.Et(2027, 1, 12, 11, 0)));
        }

        [Fact]
        public void MAE_MFE_en_puntos()
        {
            TradeManager t = Long();
            t.OnPrice(5012, T.Et(2027, 1, 12, 9, 51));
            t.OnPrice(5017, T.Et(2027, 1, 12, 9, 52));
            t.OnPrice(5013, T.Et(2027, 1, 12, 9, 53));
            Assert.Equal(2, t.Mae);
            Assert.Equal(3, t.Mfe);
            Assert.Equal(-1 * 5.0, t.UnrealizedUsd);
        }

        [Fact]
        public void Motivos_de_salida()
        {
            TradeManager t = Long();
            Assert.Equal(ExitReason.Stop, t.ClassifyExit(ExitSource.StopLoss, null));
            Assert.Equal(ExitReason.Target, t.ClassifyExit(ExitSource.ProfitTarget, null));
            Assert.Equal(ExitReason.FlatEod, t.ClassifyExit(ExitSource.SessionClose, null));
            Assert.Equal(ExitReason.Manual, t.ClassifyExit(ExitSource.External, null));
            Assert.Equal(ExitReason.RiskFlatten, t.ClassifyExit(ExitSource.Engine, ExitReason.RiskFlatten));
        }

        [Fact]
        public void Slippage_total_en_ticks()
        {
            TradeManager t = Long(entry: 5014); // señal 5013,75 ⇒ +1 tick en contra
            Assert.Equal(1, t.SlippageTicks(5009.5, 5009.5));
            Assert.Equal(3, t.SlippageTicks(5009, 5009.5)); // stop llenado 2 ticks peor
        }
    }
}
