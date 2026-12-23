using System;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>docs/02 §7.1: estado del enlace.</summary>
    public class LinkGuardTests
    {
        // 2027-01-12 (EST, UTC-5): 10:00 ET = 15:00 UTC. Apertura RTH = 14:30 UTC.
        private static readonly DateTime Ten = new DateTime(2027, 1, 12, 15, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Open = new DateTime(2027, 1, 12, 14, 30, 0, DateTimeKind.Utc);

        /// <summary>Simula el temporizador (1 s) con velas y ticks al día mientras haya datos.</summary>
        private sealed class Sim
        {
            public readonly LinkGuard G = new LinkGuard(new TimeSpan(11, 0, 0));
            public DateTime Now;
            public LinkState Orders = LinkState.Connected;
            public LinkState Prices = LinkState.Connected;
            public bool Mute;
            public bool Rth = true;
            private DateTime? _bar;
            private DateTime? _tick;

            public Sim(DateTime start) { Now = start; }

            public LinkSample Sample()
            {
                if (!Mute && Prices == LinkState.Connected)
                {
                    _tick = Now;
                    if (Now.Second == 0) _bar = Now;
                }
                return new LinkSample
                {
                    NowUtc = Now, Orders = Orders, Prices = Prices, LastBarUtc = _bar, LastTickUtc = _tick,
                    RthOpenUtc = Rth ? Open : (DateTime?)null
                };
            }

            public LinkPhase Run(int seconds)
            {
                LinkPhase p = G.Phase;
                for (int i = 0; i < seconds; i++)
                {
                    Now = Now.AddSeconds(1);
                    p = G.Update(Sample());
                }
                return p;
            }

            /// <summary>Corre hasta OK como lo haría la estrategia: comprueba la cuenta y pide velas.</summary>
            public int RunToOk(int max = 200)
            {
                for (int i = 1; i <= max; i++)
                {
                    Run(1);
                    if (G.Phase == LinkPhase.Ok) return i;
                    G.AccountPassed();
                    G.BarsPassed(Now);
                }
                return -1;
            }

            public static Sim Ok(DateTime? start = null)
            {
                var s = new Sim(start ?? Ten);
                Assert.True(s.RunToOk() > 0);
                return s;
            }
        }

        [Fact]
        public void Arranca_en_corte_y_no_cuenta()
        {
            var s = new Sim(Ten);
            Assert.Equal(LinkPhase.Cut, s.G.Update(s.Sample()));
            Assert.Equal(CutCause.Startup, s.G.Cause);
            Assert.Equal(0, s.G.CutsToday);
            Assert.Equal(LinkPhase.Cut, s.Run(14));
            Assert.Equal(LinkPhase.Verifying, s.Run(1)); // 15 s estable
            Assert.False(s.G.AllowEntry(s.Sample(), s.Now));
        }

        [Fact]
        public void Enlace_caido_al_arrancar_no_verifica()
        {
            var s = new Sim(Ten) { Orders = LinkState.Down };
            Assert.Equal(LinkPhase.Cut, s.Run(300));
            Assert.False(s.G.CanCheckAccount);
            Assert.False(s.G.AccountDeadlineExpired); // sin enlace no corre el plazo
        }

        [Theory]
        [InlineData(LinkState.Down, LinkState.Connected, CutCause.Orders)]
        [InlineData(LinkState.Connecting, LinkState.Connected, CutCause.Orders)]
        [InlineData(LinkState.Connected, LinkState.Down, CutCause.Prices)]
        [InlineData(LinkState.Connected, LinkState.Connecting, CutCause.Prices)]
        [InlineData(LinkState.Down, LinkState.Down, CutCause.Orders)]
        public void Todo_estado_no_conectado_corta(LinkState orders, LinkState prices, CutCause cause)
        {
            Sim s = Sim.Ok();
            s.Orders = orders;
            s.Prices = prices;
            Assert.Equal(LinkPhase.Cut, FirstPhase(s));
            Assert.Equal(cause, s.G.Cause);
            Assert.Equal(orders != LinkState.Connected, s.G.OrdersWereDown);
            Assert.Equal(1, s.G.CutsToday);
        }

        private static LinkPhase FirstPhase(Sim s)
        {
            LinkPhase p = s.Run(1);
            // En un corte solo de datos, órdenes ya estable ⇒ se puede verificar en el mismo ciclo.
            return p == LinkPhase.Verifying ? LinkPhase.Cut : p;
        }

        [Fact]
        public void Corte_largo_se_recupera_sin_limite_de_duracion()
        {
            Sim s = Sim.Ok();
            s.Orders = s.Prices = LinkState.Down;
            s.Run(20 * 60);
            s.Orders = s.Prices = LinkState.Connected;
            int secs = s.RunToOk();
            Assert.InRange(secs, 15, 80);
            s.Run(1);
            Assert.True(s.G.AllowEntry(s.Sample(), s.Now));
        }

        [Fact]
        public void No_vuelve_a_ok_sin_cuenta_ni_sin_velas()
        {
            Sim s = Sim.Ok();
            s.Orders = s.Prices = LinkState.Down;
            s.Run(5);
            s.Orders = s.Prices = LinkState.Connected;
            for (int i = 0; i < 180; i++) { s.Run(1); s.G.AccountPassed(); }
            Assert.Equal(LinkPhase.Verifying, s.G.Phase);
            Assert.True(s.G.AccountVerified);
            Assert.False(s.G.BarsVerified);

            Sim t = Sim.Ok();
            t.Orders = t.Prices = LinkState.Down;
            t.Run(5);
            t.Orders = t.Prices = LinkState.Connected;
            for (int i = 0; i < 180; i++) { t.Run(1); t.G.BarsPassed(t.Now); }
            Assert.Equal(LinkPhase.Verifying, t.G.Phase);
            Assert.False(t.G.AccountVerified);
        }

        [Fact]
        public void Cuenta_no_se_acepta_antes_de_15s_estables()
        {
            Sim s = Sim.Ok();
            s.Orders = LinkState.Down;
            s.Run(3);
            s.Orders = LinkState.Connected;
            s.Run(15); // el primer ciclo con enlace es el segundo 0
            s.G.AccountPassed();
            Assert.False(s.G.AccountVerified);
            s.Run(1);
            s.G.AccountPassed();
            Assert.True(s.G.AccountVerified);
        }

        [Fact]
        public void Vela_del_minuto_de_vuelta_exige_un_pedido_posterior()
        {
            Sim s = Sim.Ok(Ten);
            while (s.Now.Second != 10) s.Run(1);
            s.Orders = s.Prices = LinkState.Down;
            s.Run(10);
            s.Orders = s.Prices = LinkState.Connected;
            s.Run(1); // vuelve a :21
            Assert.Equal(21, s.G.LinkBackUtc.Value.Second);
            s.Run(30);
            Assert.False(s.G.BarsPassed(s.Now)); // :51, el minuto sigue abierto
            s.Run(9);
            Assert.Equal(0, s.Now.Second);
            Assert.False(s.G.BarsPassed(s.Now.AddMinutes(5))); // pedido anterior a un salto de reloj
            Assert.True(s.G.BarsPassed(s.Now));
        }

        [Fact]
        public void Si_vuelven_solo_las_ordenes_se_puede_comprobar_la_cuenta()
        {
            Sim s = Sim.Ok();
            s.Orders = s.Prices = LinkState.Down;
            s.Run(30);
            s.Orders = LinkState.Connected;
            Assert.Equal(LinkPhase.Verifying, s.Run(16));
            s.G.AccountPassed();
            Assert.True(s.G.AccountVerified);
            Assert.False(s.G.BarsPassed(s.Now));
            Assert.Equal(LinkPhase.Verifying, s.Run(300)); // sin precios nunca OK
        }

        [Fact]
        public void Plazo_de_60s_no_se_reinicia_con_enlace_intermitente()
        {
            Sim s = Sim.Ok();
            s.Orders = LinkState.Down;
            s.Run(5);
            int cuts = s.G.CutsToday;
            for (int i = 0; i < 6; i++) // 5 s arriba, 5 s abajo
            {
                s.Orders = LinkState.Connected;
                s.Run(5);
                s.Orders = LinkState.Down;
                s.Run(5);
            }
            Assert.False(s.G.AccountDeadlineExpired); // 59 s desde la primera vuelta
            s.Run(1);
            Assert.True(s.G.AccountDeadlineExpired);  // aunque no haya enlace
            Assert.Equal(cuts, s.G.CutsToday);        // es el mismo corte
        }

        [Fact]
        public void Plazo_cumplido_no_vence_esperando_velas()
        {
            Sim s = Sim.Ok();
            s.Orders = s.Prices = LinkState.Down;
            s.Run(5);
            s.Orders = s.Prices = LinkState.Connected;
            s.Run(20);
            s.G.AccountPassed();
            s.Run(600);
            Assert.False(s.G.AccountDeadlineExpired);
        }

        [Fact]
        public void Caida_tras_verificar_la_cuenta_es_un_corte_nuevo_con_plazo_nuevo()
        {
            Sim s = Sim.Ok();
            s.Orders = s.Prices = LinkState.Down;
            s.Run(5);
            s.Orders = s.Prices = LinkState.Connected;
            s.Run(20);
            s.G.AccountPassed();
            DateTime gap = s.G.GapStartUtc;
            s.Run(120);
            s.Orders = LinkState.Down;
            s.Run(1);
            Assert.Equal(2, s.G.CutsToday);
            Assert.False(s.G.AccountVerified);
            Assert.Equal(gap, s.G.GapStartUtc); // las velas del primer corte siguen pendientes
            s.Orders = LinkState.Connected;
            s.Run(59);
            Assert.False(s.G.AccountDeadlineExpired);
            s.Run(2);
            Assert.True(s.G.AccountDeadlineExpired);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void Precios_que_caen_antes_que_ordenes_son_un_solo_corte(int outages)
        {
            Sim s = Sim.Ok();
            for (int i = 0; i < outages; i++)
            {
                s.Prices = LinkState.Down;
                for (int k = 0; k < 2; k++) { s.Run(1); s.G.AccountPassed(); }
                Assert.True(s.G.AccountVerified); // el enlace de órdenes seguía estable
                s.Orders = LinkState.Down;
                s.Run(10);
                Assert.Equal(CutCause.Orders, s.G.Cause);
                s.Orders = LinkState.Connected; // órdenes vuelven antes que precios
                s.Run(6);
                s.Prices = LinkState.Connected;
                Assert.True(s.RunToOk() > 0);
            }
            Assert.Equal(outages, s.G.CutsToday);
            Assert.Equal(outages == 3, s.G.CutLimitReached);
        }

        [Fact]
        public void Dos_cortes_seguidos_sin_llegar_a_ok_cuentan_dos()
        {
            // Prueba del 23/12/2026: 10 s de corte, 20 s de enlace y otros 10 s.
            Sim s = Sim.Ok();
            for (int i = 0; i < 2; i++)
            {
                s.Prices = LinkState.Down;
                for (int k = 0; k < 2; k++) { s.Run(1); s.G.AccountPassed(); }
                s.Orders = LinkState.Down;
                s.Run(8);
                s.Orders = LinkState.Connected;
                s.Run(6);
                s.Prices = LinkState.Connected;
                for (int k = 0; k < 14; k++) { s.Run(1); s.G.AccountPassed(); }
                Assert.NotEqual(LinkPhase.Ok, s.G.Phase);
                Assert.True(s.G.AccountVerified);
            }
            Assert.Equal(2, s.G.CutsToday);
        }

        [Fact]
        public void Caidas_de_ordenes_sin_que_vuelvan_los_precios_son_un_corte()
        {
            Sim s = Sim.Ok();
            s.Prices = LinkState.Down;
            for (int i = 0; i < 4; i++)
            {
                s.Orders = LinkState.Connected;
                for (int k = 0; k < 17; k++) { s.Run(1); s.G.AccountPassed(); }
                Assert.True(s.G.AccountVerified);
                s.Orders = LinkState.Down;
                s.Run(3);
            }
            Assert.Equal(1, s.G.CutsToday);
        }

        [Fact]
        public void Tras_el_corte_inicial_la_primera_caida_no_suma()
        {
            var s = new Sim(Ten);
            s.Run(17);
            s.G.AccountPassed();
            Assert.True(s.G.AccountVerified);
            s.Orders = LinkState.Down;
            s.Run(3);
            Assert.Equal(CutCause.Orders, s.G.Cause);
            Assert.Equal(0, s.G.CutsToday);
        }

        [Fact]
        public void Tras_feed_mudo_la_primera_caida_no_suma_y_la_siguiente_si()
        {
            Sim s = Sim.Ok();
            s.Mute = true;
            s.Run(200);
            Assert.Equal(CutCause.MuteFeed, s.G.Cause);
            s.G.AccountPassed();
            s.Orders = s.Prices = LinkState.Down;
            s.Run(5);
            Assert.Equal(1, s.G.CutsToday);
            s.Orders = s.Prices = LinkState.Connected;
            s.Run(17);
            s.G.AccountPassed();
            s.Orders = LinkState.Down;
            s.Run(1);
            Assert.Equal(2, s.G.CutsToday);
        }

        [Fact]
        public void Feed_mudo_corta_a_los_90s_y_exige_un_tick_nuevo()
        {
            Sim s = Sim.Ok();
            while (s.Now.Second != 0) s.Run(1);
            DateTime lastBar = s.Now;
            s.Mute = true;
            Assert.Equal(LinkPhase.Ok, s.Run(90));
            s.Run(1);
            Assert.NotEqual(LinkPhase.Ok, s.G.Phase);
            Assert.Equal(CutCause.MuteFeed, s.G.Cause);
            Assert.Equal(lastBar, s.G.GapStartUtc);
            Assert.False(s.G.OrdersWereDown);
            Assert.Equal(-1, s.RunToOk(300)); // Connected, pero sin ticks
            Assert.Equal(1, s.G.CutsToday);   // un solo corte, sin oscilar
            s.Mute = false;
            Assert.True(s.RunToOk() > 0);
        }

        [Fact]
        public void Feed_mudo_no_aplica_fuera_de_rth_y_en_la_apertura_cuenta_desde_0930()
        {
            Sim s = Sim.Ok();
            s.Rth = false;
            s.Mute = true;
            Assert.Equal(LinkPhase.Ok, s.Run(1000));

            var t = new Sim(Open.AddMinutes(-10)) { Rth = false };
            Assert.True(t.RunToOk() > 0);
            t.Mute = true;
            while (t.Now < Open) t.Run(1);
            t.Rth = true;
            Assert.Equal(LinkPhase.Ok, t.Run(90));
            t.Run(1);
            Assert.Equal(CutCause.MuteFeed, t.G.Cause);
        }

        [Fact]
        public void Congelamiento_y_reloj_hacia_atras_cortan()
        {
            Sim s = Sim.Ok();
            DateTime before = s.Now;
            s.Now = s.Now.AddSeconds(30);
            Assert.Equal(LinkPhase.Ok, s.G.Update(s.Sample()));
            before = s.Now;
            s.Now = s.Now.AddSeconds(31);
            Assert.Equal(LinkPhase.Cut, s.G.Update(s.Sample()));
            Assert.Equal(CutCause.Frozen, s.G.Cause);
            Assert.True(s.G.GapStartUtc <= before);
            Assert.False(s.G.CanCheckAccount); // la estabilidad previa no vale
            Assert.True(s.RunToOk() > 0);
            s.Now = s.Now.AddSeconds(-5);
            Assert.Equal(LinkPhase.Cut, s.G.Update(s.Sample()));
        }

        [Fact]
        public void Congelamiento_durante_la_verificacion_descarta_lo_comprobado()
        {
            Sim s = Sim.Ok();
            s.Orders = s.Prices = LinkState.Down;
            s.Run(5);
            s.Orders = s.Prices = LinkState.Connected;
            s.Run(20);
            s.G.AccountPassed();
            s.Now = s.Now.AddMinutes(2);
            s.G.Update(s.Sample());
            Assert.False(s.G.AccountVerified);
            Assert.False(s.G.CanCheckAccount);
            Assert.False(s.G.AccountDeadlineExpired); // plazo nuevo
            s.Run(61);
            Assert.True(s.G.AccountDeadlineExpired);
        }

        [Fact]
        public void Entrada_con_señal_vieja_no_se_envia_y_corta()
        {
            Sim s = Sim.Ok();
            s.Run(60);
            Assert.True(s.G.AllowEntry(s.Sample(), s.Now.AddSeconds(-30)));
            Assert.False(s.G.AllowEntry(s.Sample(), s.Now.AddSeconds(-31)));
            Assert.Equal(CutCause.Frozen, s.G.Cause);
            Assert.Equal(1, s.G.CutsToday);
            Assert.False(s.G.AllowEntry(s.Sample(), s.Now));
            Assert.True(s.RunToOk() > 0);
        }

        [Fact]
        public void Entrada_reevalua_el_enlace_en_el_momento()
        {
            Sim s = Sim.Ok();
            s.Orders = LinkState.Down;
            Assert.False(s.G.AllowEntry(s.Sample(), s.Now));
            Assert.Equal(CutCause.Orders, s.G.Cause);
        }

        [Fact]
        public void Tercer_corte_en_la_ventana_alcanza_el_limite_y_se_reinicia_al_otro_dia()
        {
            Sim s = Sim.Ok();
            for (int i = 1; i <= 3; i++)
            {
                Assert.False(s.G.CutLimitReached);
                s.Prices = LinkState.Down;
                s.Run(2);
                s.Prices = LinkState.Connected;
                Assert.True(s.RunToOk() > 0);
                Assert.Equal(i, s.G.CutsToday);
            }
            Assert.True(s.G.CutLimitReached);
            s.Run(1);
            Assert.Equal(LinkPhase.Ok, s.G.Phase);
            Assert.False(s.G.AllowEntry(s.Sample(), s.Now));
            s.Rth = false;
            s.Now = s.Now.Date.AddDays(1).AddHours(6);
            s.G.Update(s.Sample());
            Assert.Equal(0, s.G.CutsToday);
        }

        [Theory]
        [InlineData(14, 29, 59, 0)] // 09:29:59 ET
        [InlineData(14, 30, 0, 1)]
        [InlineData(16, 0, 0, 1)]   // 11:00:00 ET
        [InlineData(16, 0, 1, 0)]
        public void Solo_cuentan_los_cortes_de_0930_a_LastEntryET(int h, int m, int sec, int expected)
        {
            var at = new DateTime(2027, 1, 12, h, m, sec, DateTimeKind.Utc);
            var s = new Sim(at.AddMinutes(-5)) { Rth = false };
            Assert.True(s.RunToOk() > 0);
            while (s.Now < at.AddSeconds(-1)) s.Run(1);
            s.Orders = LinkState.Down;
            s.Run(1);
            Assert.Equal(expected, s.G.CutsToday);
        }

        [Fact]
        public void Señal_cerrada_durante_el_corte_no_se_persigue()
        {
            Sim s = Sim.Ok();
            s.Orders = s.Prices = LinkState.Down;
            s.Run(5);
            s.Orders = s.Prices = LinkState.Connected;
            Assert.True(s.RunToOk() > 0);
            DateTime ok = s.G.OkSinceUtc;
            Assert.Equal(s.Now, ok);
            s.Run(5);
            Assert.False(s.G.AllowEntry(s.Sample(), ok.AddSeconds(-10)));
            Assert.False(s.G.AllowEntry(s.Sample(), ok));
            Assert.Equal(LinkPhase.Ok, s.G.Phase); // se descarta sin abrir otro corte
            Assert.True(s.G.AllowEntry(s.Sample(), ok.AddSeconds(1)));
        }

        [Theory]
        [InlineData(CutCause.Startup)]
        [InlineData(CutCause.Frozen)]
        [InlineData(CutCause.Prices)]
        public void El_plazo_corre_desde_que_vuelven_las_ordenes(CutCause cause)
        {
            Sim s = cause == CutCause.Startup ? new Sim(Ten) : Sim.Ok();
            if (cause == CutCause.Frozen) s.Now = s.Now.AddSeconds(40);
            if (cause == CutCause.Prices) s.Prices = LinkState.Down;
            s.G.Update(s.Sample());
            s.Run(3);
            Assert.Equal(cause, s.G.Cause);
            s.Orders = LinkState.Down;
            s.Run(300);
            Assert.False(s.G.AccountDeadlineExpired);
            s.Orders = LinkState.Connected;
            s.Run(60);
            Assert.False(s.G.AccountDeadlineExpired);
            s.Run(1);
            Assert.True(s.G.AccountDeadlineExpired);
        }

        [Fact]
        public void Precios_conectados_sin_ticks_no_fijan_la_vuelta()
        {
            Sim s = Sim.Ok();
            s.Prices = LinkState.Down;
            s.Run(5);
            s.Prices = LinkState.Connected;
            s.Mute = true;
            s.Run(120);
            Assert.Null(s.G.LinkBackUtc);
            Assert.False(s.G.BarsPassed(s.Now));
            s.Mute = false;
            s.Run(1);
            Assert.Equal(s.Now, s.G.LinkBackUtc);
        }

        [Fact]
        public void Un_tick_de_una_reconexion_anterior_no_alcanza()
        {
            Sim s = Sim.Ok();
            s.Prices = LinkState.Down;
            s.Run(5);
            s.Prices = LinkState.Connected;
            s.Run(5); // llega un tick
            s.Prices = LinkState.Down;
            s.Run(5);
            s.Prices = LinkState.Connected;
            s.Mute = true;
            s.Run(30);
            Assert.Null(s.G.LinkBackUtc);
            Assert.Equal(-1, s.RunToOk(200));
        }

        [Fact]
        public void Si_enmudece_esperando_la_cuenta_caducan_las_velas()
        {
            Sim s = Sim.Ok();
            s.Prices = LinkState.Down;
            s.Run(5);
            s.Prices = LinkState.Connected;
            for (int i = 0; i < 90; i++) { s.Run(1); s.G.BarsPassed(s.Now); }
            Assert.True(s.G.BarsVerified);
            s.Mute = true;
            s.Run(160);
            Assert.False(s.G.BarsVerified);
            Assert.Null(s.G.LinkBackUtc);
        }

        [Fact]
        public void Congelado_y_caido_a_la_vez_conserva_el_hueco()
        {
            Sim s = Sim.Ok();
            s.Rth = false;
            s.Run(1);
            DateTime before = s.Now;
            s.Now = s.Now.AddMinutes(20);
            s.Orders = s.Prices = LinkState.Down;
            s.G.Update(s.Sample());
            Assert.Equal(CutCause.Orders, s.G.Cause);
            Assert.Equal(before, s.G.GapStartUtc);
        }

        [Fact]
        public void En_rth_el_hueco_empieza_en_la_ultima_vela()
        {
            Sim s = Sim.Ok();
            while (s.Now.Second != 0) s.Run(1);
            DateTime bar = s.Now;
            s.Run(40);
            s.Prices = LinkState.Down;
            s.Run(1);
            Assert.Equal(bar, s.G.GapStartUtc);
        }

        [Fact]
        public void Reloj_hacia_atras_con_feed_mudo_no_usa_marcas_futuras()
        {
            Sim s = Sim.Ok();
            s.Run(60);
            s.Mute = true;
            s.Now = s.Now.AddMinutes(-5);
            s.G.Update(s.Sample());
            Assert.Equal(-1, s.RunToOk(600)); // el último tick "futuro" no sirve ni al alcanzarlo el reloj
        }

        [Fact]
        public void Reloj_hacia_atras_en_un_corte_no_alarga_el_plazo()
        {
            Sim s = Sim.Ok();
            s.Orders = LinkState.Down;
            s.Run(5);
            s.Orders = LinkState.Connected;
            s.Run(30);
            s.Now = s.Now.AddMinutes(-5);
            s.G.Update(s.Sample());
            s.Run(32);
            Assert.True(s.G.AccountDeadlineExpired);
        }

        [Fact]
        public void Exige_utc()
        {
            var g = new LinkGuard(new TimeSpan(11, 0, 0));
            Assert.Throws<ArgumentException>(() => g.Update(new LinkSample { NowUtc = new DateTime(2027, 1, 12) }));
        }
    }
}
