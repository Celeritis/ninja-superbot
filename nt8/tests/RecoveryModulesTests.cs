using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>docs/02 §7.1: tabla motor / cuenta.</summary>
    public class AccountReconcilerTests
    {
        private static EngineView Long() { return new EngineView { Position = 1, StopPx = 7000, TargetPx = 7010 }; }
        private static EngineView Short() { return new EngineView { Position = -1, StopPx = 7010, TargetPx = 7000 }; }
        private static EngineView Flat() { return new EngineView(); }

        private static AccountView Account(int pos, double? price, params ActiveOrder[] orders)
        {
            return new AccountView { Position = pos, Price = price, Orders = orders.ToList() };
        }

        private static ActiveOrder Stop(double p) { return new ActiveOrder(ProtectionKind.Stop, p); }
        private static ActiveOrder Target(double p) { return new ActiveOrder(ProtectionKind.Target, p); }

        private static void Check(EngineView e, AccountView a, ReconcileAction action, StateReason reason, bool canResume = true)
        {
            ReconcileResult r = AccountReconciler.Evaluate(e, a, canResume, 0.25);
            Assert.Equal(action, r.Action);
            Assert.Equal(reason, r.LockReason);
            Assert.Equal(action == ReconcileAction.CloseAndLock, r.Detail != null);
        }

        [Fact]
        public void Planos()
        {
            Check(Flat(), Account(0, null), ReconcileAction.Rearm, StateReason.None);
            Check(Flat(), Account(0, null), ReconcileAction.Rearm, StateReason.None, canResume: false);
            Check(Flat(), Account(0, 7005, Stop(7000)), ReconcileAction.CloseAndLock, StateReason.OrderRejected);
        }

        [Fact]
        public void Retoma_con_bracket_exacto_y_precio_dentro()
        {
            Check(Long(), Account(1, 7005, Stop(7000), Target(7010)), ReconcileAction.Resume, StateReason.None);
            Check(Short(), Account(-1, 7005, Target(7000), Stop(7010)), ReconcileAction.Resume, StateReason.None);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(double.NaN)]
        [InlineData(0.0)]
        public void Sin_precio_valido_mantiene(double? price)
        {
            Check(Long(), Account(1, price, Stop(7000), Target(7010)), ReconcileAction.Hold, StateReason.None);
        }

        [Theory]
        [InlineData(7000.0)]
        [InlineData(6990.0)]
        [InlineData(7010.0)]
        [InlineData(7020.0)]
        public void Precio_fuera_del_bracket_cierra(double price)
        {
            Check(Long(), Account(1, price, Stop(7000), Target(7010)), ReconcileAction.CloseAndLock, StateReason.Disconnected);
            Check(Short(), Account(-1, price, Stop(7010), Target(7000)), ReconcileAction.CloseAndLock, StateReason.Disconnected);
        }

        [Fact]
        public void En_vivo_tras_caida_de_ordenes_no_retoma()
        {
            Check(Long(), Account(1, 7005, Stop(7000), Target(7010)), ReconcileAction.CloseAndLock, StateReason.Disconnected, false);
            Check(Long(), Account(1, null, Stop(7000), Target(7010)), ReconcileAction.CloseAndLock, StateReason.Disconnected, false);
        }

        [Fact]
        public void Protecciones_que_no_coinciden_cierran()
        {
            var bad = new[]
            {
                new ActiveOrder[0],
                new[] { Stop(7000) },
                new[] { Target(7010) },
                new[] { Stop(7000), Stop(7000) },
                new[] { Stop(7000.25), Target(7010) },
                new[] { Stop(7000), Target(7009.75) },
                new[] { Stop(double.NaN), Target(7010) },
                new[] { Stop(7000), Target(7010), Target(7010) },
                new[] { Stop(7000), Target(7010), new ActiveOrder(ProtectionKind.Other, 7005) },
                new[] { Target(7000), Stop(7010) } // tipos cruzados
            };
            foreach (ActiveOrder[] o in bad)
                Check(Long(), Account(1, 7005, o), ReconcileAction.CloseAndLock, StateReason.Disconnected);
        }

        [Fact]
        public void Cuenta_plana_con_y_sin_ejecucion()
        {
            AccountView found = Account(0, 7010, Stop(7000)); // OCO local: queda el stop vivo
            found.ExitFillFound = true;
            Check(Long(), found, ReconcileAction.RegisterExit, StateReason.None);
            Check(Long(), found, ReconcileAction.RegisterExit, StateReason.None, canResume: false);
            Check(Long(), Account(0, 7005), ReconcileAction.CloseAndLock, StateReason.Disconnected);

            AccountView two = Account(0, 7010, Stop(7000), Stop(7000));
            two.ExitFillFound = true;
            Check(Long(), two, ReconcileAction.CloseAndLock, StateReason.Disconnected);
            AccountView other = Account(0, 7010, new ActiveOrder(ProtectionKind.Other, 7005));
            other.ExitFillFound = true;
            Check(Long(), other, ReconcileAction.CloseAndLock, StateReason.Disconnected);
        }

        [Fact]
        public void Ordenes_desconocidas_no_son_evidencia()
        {
            Assert.Throws<ArgumentException>(
                () => AccountReconciler.Evaluate(Flat(), new AccountView { Orders = null }, true, 0.25));
        }

        [Theory]
        [InlineData(1, -1)]
        [InlineData(1, 2)]
        [InlineData(-1, 1)]
        [InlineData(0, 1)]
        [InlineData(0, -1)]
        public void Posicion_inversa_otra_cantidad_o_motor_plano(int engine, int account)
        {
            EngineView e = engine == 0 ? Flat() : engine > 0 ? Long() : Short();
            Check(e, Account(account, 7005, Stop(7000), Target(7010)), ReconcileAction.CloseAndLock, StateReason.OrderRejected);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void Entrada_sin_confirmar_cierra_siempre(int account)
        {
            var e = new EngineView { PendingEntry = true };
            Check(e, Account(account, 7005), ReconcileAction.CloseAndLock, StateReason.Disconnected);
        }
    }

    /// <summary>docs/02 §7.1: recuperación de velas.</summary>
    public class BarRecoveryTests
    {
        private static readonly DateTime Day = new DateTime(2027, 1, 12);

        private static DateTime Et(int h, int m, int s = 0) { return Day + new TimeSpan(h, m, s); }

        private static EtBar Bar(DateTime close, double px = 7000)
        {
            return new EtBar(close, px, px + 1, px - 1, px + 0.5, 100);
        }

        private static List<EtBar> Range(DateTime first, DateTime last)
        {
            var l = new List<EtBar>();
            for (DateTime t = first; t <= last; t = t.AddMinutes(1)) l.Add(Bar(t));
            return l;
        }

        /// <summary>Globex: cerrado 17:00–18:00 ET.</summary>
        private static bool Globex(DateTime close)
        {
            return close.TimeOfDay <= new TimeSpan(17, 0, 0) || close.TimeOfDay > new TimeSpan(18, 0, 0);
        }

        [Fact]
        public void Rth_completa_hasta_el_ultimo_minuto_cerrado()
        {
            List<EtBar> bars = Range(Et(9, 31), Et(10, 7));
            BarRecoveryResult r = BarRecovery.Check(bars, Et(10, 7, 40), Et(10, 2), Et(10, 5), Globex);
            Assert.True(r.Complete);
            Assert.Equal(37, r.Bars.Count);
            Assert.False(BarRecovery.Check(bars, Et(10, 8), Et(10, 2), Et(10, 5), Globex).Complete);
        }

        [Fact]
        public void Falta_cualquier_minuto_de_rth_aunque_no_sea_del_corte()
        {
            List<EtBar> bars = Range(Et(9, 31), Et(10, 7));
            bars.RemoveAll(b => b.CloseEt == Et(9, 33));
            BarRecoveryResult r = BarRecovery.Check(bars, Et(10, 7, 1), Et(10, 2), Et(10, 5), Globex);
            Assert.False(r.Complete);
            Assert.Contains("09:33", r.Missing);
        }

        [Fact]
        public void El_minuto_en_formacion_no_se_usa()
        {
            List<EtBar> bars = Range(Et(9, 31), Et(10, 8)); // el proveedor devolvió también 10:07–10:08
            BarRecoveryResult r = BarRecovery.Check(bars, Et(10, 7, 40), Et(10, 2), Et(10, 5), Globex);
            Assert.True(r.Complete);
            Assert.Equal(Et(10, 7), r.Bars.Last().CloseEt);
        }

        [Fact]
        public void Ordena_y_quita_repetidos_y_descarta_velas_rotas()
        {
            List<EtBar> bars = Range(Et(9, 31), Et(9, 40));
            bars.Reverse();
            bars.Add(Bar(Et(9, 35), 7005));
            BarRecoveryResult r = BarRecovery.Check(bars, Et(9, 40, 5), Et(9, 34), Et(9, 36), Globex);
            Assert.True(r.Complete);
            Assert.Equal(10, r.Bars.Count);
            Assert.Equal(r.Bars.OrderBy(b => b.CloseEt).Select(b => b.CloseEt), r.Bars.Select(b => b.CloseEt));

            bars.RemoveAll(b => b.CloseEt == Et(9, 38));
            bars.Add(new EtBar(Et(9, 38), 7000, 6990, 7010, 7000, 5)); // máximo < mínimo
            Assert.False(BarRecovery.Check(bars, Et(9, 40, 5), Et(9, 34), Et(9, 36), Globex).Complete);
        }

        [Fact]
        public void Noche_corto_sin_operaciones_no_bloquea()
        {
            Assert.True(BarRecovery.Check(new EtBar[0], Et(3, 2), Et(3, 0, 10), Et(3, 0, 40), Globex).Complete);
            Assert.True(BarRecovery.Check(new EtBar[0], Et(3, 6), Et(3, 0), Et(3, 4), Globex).Complete);
        }

        [Fact]
        public void Noche_largo_exige_alguna_vela_del_tramo()
        {
            Assert.False(BarRecovery.Check(new[] { Bar(Et(2, 59)), Bar(Et(3, 31)) }, Et(3, 32), Et(3, 0), Et(3, 30), Globex).Complete);
            Assert.True(BarRecovery.Check(new[] { Bar(Et(3, 12)) }, Et(3, 32), Et(3, 0), Et(3, 30), Globex).Complete);
        }

        [Fact]
        public void Noche_de_18_a_24_tambien_exige_velas()
        {
            List<EtBar> rth = Range(Et(9, 31), Et(16, 0));
            Assert.False(BarRecovery.Check(rth, Et(20, 0), Et(18, 5), Et(19, 59), Globex).Complete);
            rth.Add(Bar(Et(19, 0)));
            Assert.True(BarRecovery.Check(rth, Et(20, 0), Et(18, 5), Et(19, 59), Globex).Complete);
        }

        [Fact]
        public void Corte_de_la_rth_de_ayer_a_hoy_exige_la_rth_de_ayer_y_cada_tramo()
        {
            DateTime prev = Day.AddDays(-1);
            List<EtBar> bars = Range(prev + new TimeSpan(14, 1, 0), prev + new TimeSpan(16, 0, 0));
            DateTime start = prev + new TimeSpan(14, 0, 0);
            Assert.False(BarRecovery.Check(new[] { Bar(Et(3, 0)) }, Et(8, 1), start, Et(8, 0), Globex).Complete);
            bars.Add(Bar(Et(3, 0)));
            Assert.False(BarRecovery.Check(bars, Et(8, 1), start, Et(8, 0), Globex).Complete); // falta 16:00–17:00
            bars.Add(Bar(prev + new TimeSpan(16, 30, 0)));
            Assert.True(BarRecovery.Check(bars, Et(8, 1), start, Et(8, 0), Globex).Complete);
        }

        [Fact]
        public void Mantenimiento_no_exige_velas()
        {
            DateTime prev = Day.AddDays(-1);
            Assert.True(BarRecovery.Check(new EtBar[0], prev + new TimeSpan(18, 2, 0), prev + new TimeSpan(17, 0, 30),
                                          prev + new TimeSpan(18, 1, 0), t => t.Date == Day && Globex(t) ||
                                          t.TimeOfDay > new TimeSpan(18, 0, 0)).Complete);
        }

        [Fact]
        public void Corte_de_noche_que_termina_en_rth_exige_ambos_tramos()
        {
            List<EtBar> rth = Range(Et(9, 31), Et(9, 40));
            Assert.False(BarRecovery.Check(rth, Et(9, 40, 1), Et(8, 0), Et(9, 39), Globex).Complete);
            rth.Add(Bar(Et(8, 30)));
            Assert.True(BarRecovery.Check(rth, Et(9, 40, 1), Et(8, 0), Et(9, 39), Globex).Complete);
        }

        [Fact]
        public void Arma_la_vela_de_5m_con_sus_5_minutos()
        {
            var bars = new List<EtBar>();
            for (int i = 1; i <= 6; i++) bars.Add(new EtBar(Et(9, 30 + i), 100 + i, 110 + i, 90 + i, 105 + i, i));
            EtBar b;
            Assert.True(BarRecovery.TryBuild5m(bars, Et(9, 35), out b));
            Assert.Equal(101, b.Open);
            Assert.Equal(115, b.High);
            Assert.Equal(91, b.Low);
            Assert.Equal(110, b.Close);
            Assert.Equal(15, b.Volume);
            Assert.False(BarRecovery.TryBuild5m(bars, Et(9, 40), out b));
        }
    }
}
