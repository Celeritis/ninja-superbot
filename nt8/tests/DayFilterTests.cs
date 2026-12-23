using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>ATR diario, presupuesto previo y validación de parámetros (docs/02 v0.9 §1, §3, §7.2; ADR 0012).</summary>
    public class DayFilterTests
    {
        private static readonly DateTime Day = new DateTime(2027, 1, 12); // martes

        private static DateTime Et(int h, int m) { return Sim.Et(Day, h, m); }
        private static DateTime Utc(DateTime et) { return SessionFilter.EtToUtc(et); }

        // ------------------------------------------------------------------ ATR

        private static PreMarketLevels Levels(IEnumerable<EtBar> bars, int atrDays = 14)
        {
            var lv = new PreMarketLevels(atrDays);
            foreach (EtBar b in bars) lv.AddBar1m(b.CloseEt, b.High, b.Low, b.Close);
            return lv;
        }

        private static EtBar Rth(DateTime day, double h, double l, double c)
        {
            return new EtBar(Sim.Et(day, 16, 0), c, h, l, c, 100);
        }

        [Fact]
        public void ATR_usa_el_rango_verdadero_con_el_cierre_previo()
        {
            PreMarketLevels lv = Levels(new[]
            {
                Rth(new DateTime(2027, 1, 7), 110, 90, 100),
                Rth(new DateTime(2027, 1, 8), 130, 120, 125),  // gap alcista: 130 − 100 = 30
                Rth(new DateTime(2027, 1, 11), 105, 95, 100)   // gap bajista: 125 − 95 = 30, a través del fin de semana
            }, 2);
            double atr;
            string err;
            Assert.True(lv.TryGetAtr(Day, out atr, out err), err);
            Assert.Equal(30, atr);
        }

        [Fact]
        public void ATR_no_usa_la_RTH_de_hoy_ni_la_noche()
        {
            var bars = new List<EtBar>(Sim.AtrHistory(Day)) { Rth(Day.AddDays(-1), 5100, 4900, 5000) };
            bars.Add(new EtBar(Sim.Et(Day.AddDays(-1), 18, 1), 5000, 9000, 1000, 5000, 1));
            bars.Add(new EtBar(Et(9, 30), 5000, 9000, 1000, 5000, 1));
            bars.Add(new EtBar(Et(9, 31), 5000, 9000, 1000, 5000, 1));
            double atr;
            string err;
            Assert.True(Levels(bars).TryGetAtr(Day, out atr, out err), err);
            Assert.Equal(200, atr);
        }

        [Fact]
        public void ATR_exige_15_RTH_previas()
        {
            double atr;
            string err;
            Assert.False(Levels(Sim.AtrHistory(Day, 14)).TryGetAtr(Day, out atr, out err));
            Assert.Equal("ATR(14): 14 RTH previas de 15.", err);
            Assert.True(Levels(Sim.AtrHistory(Day, 15)).TryGetAtr(Day, out atr, out err), err);
        }

        [Fact]
        public void Las_RTH_del_ATR_caben_con_dos_feriados()
        {
            Assert.Equal(25, PreMarketLevels.AtrWindowDays(14));
            // Lunes 04/01/2027: Navidad y Año Nuevo caen viernes. La 15.ª RTH previa es la del 10/12, a 25 días.
            var monday = new DateTime(2027, 1, 4);
            var bars = Sim.AtrHistory(monday, 17).Where(b => b.CloseEt.Date != new DateTime(2026, 12, 25) &&
                                                              b.CloseEt.Date != new DateTime(2027, 1, 1));
            double atr;
            string err;
            // AtrHistory empieza en la penúltima rueda: el 31/12.
            Assert.True(Levels(bars).TryGetAtr(monday, out atr, out err), err);
        }

        [Fact]
        public void Una_RTH_de_hace_una_semana_sirve_para_el_ATR_pero_no_como_PDH()
        {
            PreMarketLevels lv = Levels(Sim.AtrHistory(Day.AddDays(-5), 15));
            lv.AddBar1m(Et(9, 0), 5001, 4999, 5000);
            Levels l;
            string err;
            Assert.False(lv.TryGetLevels(Day, out l, out err));
            Assert.Contains("RTH", err);
        }

        [Fact]
        public void Rearmar_tras_un_corte_conserva_las_RTH_viejas_y_reemplaza_las_del_corte()
        {
            var old = new List<EtBar>(Sim.AtrHistory(Day)) { Rth(Day.AddDays(-1), 9000, 1000, 5000) }; // vela falsa del corte
            PreMarketLevels rebuilt = Levels(new[] { Rth(Day.AddDays(-1), 5100, 4900, 5000) });
            rebuilt.MergeRthBefore(Levels(old), Day.AddDays(-1));
            double atr;
            string err;
            Assert.True(rebuilt.TryGetAtr(Day, out atr, out err), err);
            Assert.Equal(200, atr);
        }

        // ------------------------------------------------------------------ presupuesto

        [Theory]
        [InlineData(0, 0, 500, 50, "límite diario")]
        [InlineData(-34.4, 0, 465.6, 15.6, "límite diario")]
        [InlineData(0, -68.8, 500, 31.2, "límite semanal")]
        [InlineData(-10, -65, 500, 25, "límite semanal")]
        [InlineData(0, 0, 384.39, 34.39, "piso de equity")]
        [InlineData(0, 0, double.NaN, 50, "límite diario")]
        public void Presupuesto_es_el_menor_de_los_tres(double today, double week, double equity, double budget, string name)
        {
            string limit;
            Assert.Equal(budget, RiskGuard.Budget(new RiskLimits(50, 100, 350), today, week, equity, out limit), 6);
            Assert.Equal(name, limit);
        }

        [Theory]
        [InlineData(double.NaN, 0)]
        [InlineData(0, double.NaN)]
        public void PnL_no_finito_no_admite_ninguna_entrada(double today, double week)
        {
            string limit;
            Assert.False(RiskGuard.Budget(new RiskLimits(50, 100, 350), today, week, 500, out limit) >= 0);
        }

        // ------------------------------------------------------------------ motor con los valores de §9

        /// <summary>OR de <paramref name="width"/> puntos desde 5000 con los parámetros por defecto.</summary>
        private static Sim Or(double width, double equity = 500, Action<EngineSettings> tweak = null)
        {
            var s = new Sim(st =>
            {
                st.Params.CostRtUsd = 4.40;
                if (tweak != null) tweak(st);
            }) { Equity = equity };
            s.History(Day);
            s.Ramp(Et(9, 30), Et(9, 45), 5000.5, 5000 + width - 0.5);
            Assert.Equal(width, s.E.OpeningRange.Width);
            return s;
        }

        private static EngineCommand Signal(Sim s, double width)
        {
            s.Ramp(Et(9, 45), Et(9, 50), 5000 + width, 5001 + width);
            return s.Last(EngineCommandKind.Enter);
        }

        private static void FailsWith(Sim s, string text)
        {
            Assert.Equal(BotState.Done, s.E.State);
            Assert.Equal(StateReason.FilterFail, s.E.Reason);
            Assert.Contains(text, s.E.Detail);
        }

        [Theory]
        [InlineData(12.0, 24)] // OR mínimo que paga el costo
        [InlineData(18.0, 36)] // OR máximo operable con USD 50: 45 + 4,40
        public void Opera_entre_12_y_18_puntos(double width, int stopTicks)
        {
            Sim s = Or(width);
            Assert.Equal(BotState.Armed, s.E.State);
            Assert.Equal(stopTicks, Signal(s, width).StopTicks);
        }

        [Fact]
        public void No_opera_por_costo_ni_por_limite_diario()
        {
            FailsWith(Or(11.0), "Costo");
            FailsWith(Or(18.25), "límite diario"); // 9,25 pts ⇒ USD 50,65
        }

        [Fact]
        public void No_opera_un_OR_ancho_para_el_ATR()
        {
            FailsWith(Or(18.0, tweak: st => st.Params.OrwMaxAtr = 0.05), "ATR 200.00"); // máximo 10
        }

        [Fact]
        public void Sin_historia_para_el_ATR_no_opera_aunque_no_haya_maximo()
        {
            var s = new Sim(st => st.Params.OrwMaxAtr = 0);
            s.M(Sim.Et(Day.AddDays(-1), 16, 0), 5100, 4900, 5000);
            s.M(Sim.Et(Day.AddDays(-1), 18, 1), 5090, 4950, 5000);
            s.Ramp(Et(9, 30), Et(9, 45), 5000.5, 5008.5);
            FailsWith(s, "RTH previas");
        }

        [Fact]
        public void Con_equity_cerca_del_piso_DONE_sin_bloquear()
        {
            FailsWith(Or(12.0, 384.39), "piso de equity");
            Assert.Equal(BotState.Armed, Or(12.0, 384.40).E.State);
        }

        [Fact]
        public void Tras_un_stop_completo_no_hay_segundo_trade()
        {
            Sim s = Or(12.0);
            EngineCommand e = Signal(s, 12.0);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5013, Et(9, 50), Utc(Et(9, 50)), 0.95);
            s.E.OnExitFilled(5007, Et(9, 53), Utc(Et(9, 53)), 0.95, ExitSource.StopLoss);
            FailsWith(s, "límite diario"); // resta 18,10
        }

        [Fact]
        public void Una_perdida_chica_deja_el_segundo_trade()
        {
            Sim s = Or(12.0);
            EngineCommand e = Signal(s, 12.0);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5013, Et(9, 50), Utc(Et(9, 50)), 0.95);
            s.E.OnExitFilled(5012, Et(9, 53), Utc(Et(9, 53)), 0.95, ExitSource.Engine); // −6,90 ⇒ restan 43,10
            Assert.Equal(BotState.Armed, s.E.State);
        }

        [Fact]
        public void Cupo_y_ganador_tienen_precedencia()
        {
            Sim s = Or(12.0, tweak: st => st.Params.MaxTradesDay = 1);
            EngineCommand e = Signal(s, 12.0);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5013, Et(9, 50), Utc(Et(9, 50)), 0.95);
            s.E.OnExitFilled(5007, Et(9, 53), Utc(Et(9, 53)), 0.95, ExitSource.StopLoss);
            Assert.Equal(StateReason.MaxTrades, s.E.Reason);
        }

        [Fact]
        public void Tras_el_trade_el_piso_espera_la_proxima_lectura_de_equity()
        {
            Sim s = Or(12.0, 390);
            EngineCommand e = Signal(s, 12.0);
            s.E.OnEntryFilled(e.TradeUuid, e.Side, 5013, Et(9, 50), Utc(Et(9, 50)), 0.95);
            s.E.OnExitFilled(5012, Et(9, 53), Utc(Et(9, 53)), 0.95, ExitSource.Engine);
            Assert.Equal(BotState.Armed, s.E.State);
            s.Equity = 383.10;
            s.M(Et(9, 54), 5011, 5010, 5010.5);
            FailsWith(s, "piso de equity");
        }

        [Fact]
        public void Con_equity_desconocido_espera_la_primera_lectura_valida()
        {
            Sim s = Or(12.0, double.NaN);
            Assert.Equal(BotState.Armed, s.E.State);
            s.Equity = 380;
            s.M(Et(9, 46), 5006, 5005, 5005.5);
            FailsWith(s, "piso de equity");
        }

        [Fact]
        public void El_control_se_repite_justo_antes_de_enviar()
        {
            Sim s = Or(12.0);
            s.Equity = 380; // la vela de 09:46 a 09:50 trae el equity nuevo y nadie marcó el control como pendiente
            Assert.Null(Signal(s, 12.0));
            Assert.Empty(s.Bus.Signals); // sin fila ni cupo
            Assert.Equal(0, s.E.TradesToday);
            FailsWith(s, "piso de equity");
        }

        [Fact]
        public void Un_RESUME_no_saltea_el_presupuesto()
        {
            Sim s = Or(12.0, double.NaN);
            s.E.OnControl(ControlCommand.Lock);
            s.Equity = 380;
            s.M(Et(9, 46), 5006, 5005, 5005.5);
            Assert.Equal(StateReason.ManualLock, s.E.Reason);
            s.E.OnControl(ControlCommand.Resume);
            FailsWith(s, "piso de equity");
        }

        [Fact]
        public void Fill_desconocido_registra_R_del_OR_o_6_puntos_sin_OR()
        {
            Sim s = Or(14.0);
            s.E.OnEntryFilled(Guid.NewGuid(), Direction.Long, 5010, Et(9, 46), Utc(Et(9, 46)), 0.95);
            Assert.Equal(5003, s.E.StopPx);

            var before = new Sim();
            before.History(Day);
            before.E.OnEntryFilled(Guid.NewGuid(), Direction.Long, 5010, Et(9, 20), Utc(Et(9, 20)), 0.95);
            Assert.Equal(5004, before.E.StopPx);
            Assert.Equal(BotState.Locked, before.E.State);
        }

        [Fact]
        public void Backtest_sin_limites_en_USD_no_corta_por_capital()
        {
            Assert.Equal(500, RiskGuard.BacktestCapital(350));
            Sim s = Or(42.0, RiskGuard.BacktestCapital(1) - 5000, st => st.ParamLimits = new RiskLimits(100000, 100000, 1));
            Assert.Equal(84, Signal(s, 42.0).StopTicks);
        }

        // ------------------------------------------------------------------ parámetros

        private static string Check(Action<OrbParams> tweak = null, double daily = 50, double weekly = 100, double floor = 350,
                                    bool account = true)
        {
            var p = new OrbParams();
            if (tweak != null) tweak(p);
            return ParamCheck.Error(p, daily, weekly, floor, account);
        }

        [Fact]
        public void Parametros_por_defecto_validos()
        {
            Assert.Null(Check());
            Assert.Null(Check(p => p.OrwMaxAtr = 0));
            Assert.Null(Check(null, 30, 80, 400)); // más estrictos
        }

        [Theory]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        [InlineData(double.NegativeInfinity)]
        [InlineData(-0.1)]
        [InlineData(0.0)]
        public void Parametros_invalidos_en_cualquier_cuenta(double x)
        {
            foreach (bool account in new[] { true, false })
            {
                Assert.Contains("StopFactor", Check(p => p.StopFactor = x, account: account));
                Assert.Contains("MaxCostR", Check(p => p.MaxCostR = x, account: account));
                Assert.Contains("CostRtUSD", Check(p => p.CostRtUsd = x, account: account));
                Assert.Contains("TargetR", Check(p => p.TargetR = x, account: account));
                Assert.Contains("BEatR", Check(p => p.BeAtR = x, account: account));
                Assert.Contains("DailyLossUSD", Check(daily: x, account: account));
                Assert.Contains("WeeklyLossUSD", Check(weekly: x, account: account));
                Assert.Contains("EquityFloorUSD", Check(floor: x, account: account));
                if (x != 0) Assert.Contains("ORwMaxAtr", Check(p => p.OrwMaxAtr = x, account: account));
            }
            Assert.Contains("AtrDays", Check(p => p.AtrDays = 0));
        }

        [Fact]
        public void Limites_de_backtest_no_llegan_a_una_cuenta()
        {
            Assert.Contains("DailyLossUSD", Check(daily: 50.01));
            Assert.Contains("WeeklyLossUSD", Check(weekly: 100.01));
            Assert.Contains("EquityFloorUSD", Check(floor: 349.99));
            Assert.Null(Check(null, 100000, 100000, 1, account: false));
        }
    }
}
