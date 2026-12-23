using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>docs/03 §4.1: reconexión después del Panic y link.json.</summary>
    public class LinkSupervisorTests
    {
        private const string Mes = "MES 03-27";
        private static readonly DateTime T0 = new DateTime(2027, 1, 12, 15, 0, 0, DateTimeKind.Utc);
        private const LinkState Up = LinkState.Connected, Down = LinkState.Down, Wait = LinkState.Connecting;

        private static LinkReading R(LinkState orders, LinkState prices, bool closed = false)
        {
            return new LinkReading { Orders = orders, Prices = prices, Closed = closed };
        }

        private sealed class World
        {
            public DateTime Now = T0;
            public LinkReading Link = R(Up, Up);
            public DateTime? Heartbeat;
            public readonly LinkSupervisor L;
            public readonly List<int> Connects = new List<int>(); // segundos desde el último Panic
            private DateTime _panic;

            public World(DateTime? gaveUp = null)
            {
                L = new LinkSupervisor(T0, gaveUp);
                L.Tick(Now, Link, null);
            }

            public void Run(int seconds)
            {
                for (int i = 0; i < seconds; i++)
                {
                    Now = Now.AddSeconds(1);
                    if (L.Tick(Now, Link, Heartbeat)) Connects.Add((int)(Now - _panic).TotalSeconds);
                }
            }

            public void Event(LinkState orders, LinkState prices, LinkSignal s = LinkSignal.None, bool closed = false)
            {
                Link = R(orders, prices, closed);
                L.OnConnectionEvent(Now, Link, s);
            }

            public void Closed(LinkSignal s = LinkSignal.None) { Event(Down, Down, s, true); }

            /// <summary>Secuencia medida el 23/12/2026: caída, ~105 s, Panic y Disconnected sin error.</summary>
            public World Panic()
            {
                Event(Up, Down);
                Run(2);
                Event(Down, Down);
                Run(103);
                Assert.Equal(LinkFileStatus.Lost, L.Status);
                _panic = Now;
                Event(Down, Down, LinkSignal.Panic);
                Closed();
                return this;
            }
        }

        [Fact]
        public void Sin_panic_no_reconecta()
        {
            var w = new World();
            Assert.Equal(LinkFileStatus.Connected, w.L.Status);
            w.Event(Down, Down); // corte breve o desconexión manual
            w.Run(3600);
            Assert.Empty(w.Connects);
            Assert.Equal(LinkFileStatus.Lost, w.L.Status);
            Assert.Null(w.L.GaveUpUtc);
        }

        [Fact]
        public void Tras_el_panic_reintenta_a_los_10_20_40_y_despues_cada_60_sin_tope()
        {
            World w = new World().Panic();
            Assert.Equal(LinkFileStatus.GaveUp, w.L.Status);
            w.Run(3600);
            Assert.Equal(new[] { 10, 20, 40, 100, 160, 220 }, w.Connects.GetRange(0, 6));
            Assert.Equal(62, w.Connects.Count);
            Assert.Equal(62, w.L.Attempts);
        }

        [Fact]
        public void Intento_en_curso_no_se_repite_y_al_fallar_sigue_la_serie()
        {
            World w = new World().Panic();
            w.Run(10);
            Assert.Equal(LinkFileStatus.Reconnecting, w.L.Status);
            w.Event(Wait, Wait);
            w.Run(50);
            Assert.Equal(new[] { 10 }, w.Connects); // NT8 está conectando
            DateTime? gaveUp = w.L.GaveUpUtc;
            w.Event(Down, Down, LinkSignal.Panic);  // el intento propio falló
            w.Closed();
            Assert.Equal(LinkFileStatus.GaveUp, w.L.Status);
            Assert.Equal(gaveUp, w.L.GaveUpUtc);
            w.Run(1);
            Assert.Equal(new[] { 10, 61 }, w.Connects);
            Assert.Equal(2, w.L.Attempts);
        }

        [Fact]
        public void Reconectado_termina_la_serie_y_conserva_gave_up()
        {
            World w = new World().Panic();
            DateTime? gaveUp = w.L.GaveUpUtc;
            w.Run(10);
            w.Event(Wait, Wait);
            w.Run(2);
            w.Event(Up, Down);
            Assert.Equal(LinkFileStatus.Lost, w.L.Status); // faltan los precios
            Assert.NotNull(w.L.DownSinceUtc);
            w.Event(Up, Up);
            Assert.Equal(LinkFileStatus.Connected, w.L.Status);
            Assert.Null(w.L.DownSinceUtc);
            Assert.Equal(0, w.L.Attempts);
            Assert.Equal(gaveUp, w.L.GaveUpUtc);
            w.Run(600);
            Assert.Single(w.Connects);

            // Otra caída larga antes de reactivar: serie nueva, mismo gave_up_ts.
            w.Panic();
            Assert.Equal(gaveUp, w.L.GaveUpUtc);
            w.Run(15);
            Assert.Equal(new[] { 10, 10 }, w.Connects);
        }

        [Theory]
        [InlineData(LinkSignal.None)]
        [InlineData(LinkSignal.UserAbort)]
        public void Una_accion_manual_termina_la_serie(LinkSignal signal)
        {
            World w = new World().Panic();
            w.Run(5);
            if (signal == LinkSignal.None) w.Event(Wait, Wait); // conectó René antes del primer intento
            w.Closed(signal);
            w.Run(600);
            Assert.Empty(w.Connects);
            Assert.Equal(LinkFileStatus.Lost, w.L.Status);
        }

        [Fact]
        public void Sesion_vencida_no_reintenta_hasta_que_se_conecte()
        {
            World w = new World().Panic();
            w.Run(10);
            w.Closed(LinkSignal.LoginExpired);
            w.Closed(LinkSignal.Panic); // del mismo cierre: no abre otra serie
            w.Run(600);
            Assert.Single(w.Connects);
            Assert.Equal(LinkFileStatus.SessionExpired, w.L.Status);
            w.Event(Up, Up);
            w.Event(Down, Down);
            Assert.Equal(LinkFileStatus.Lost, w.L.Status);
        }

        [Fact]
        public void Sesion_vencida_informada_antes_de_caer_no_se_pierde()
        {
            var w = new World();
            w.Event(Up, Up, LinkSignal.LoginExpired);
            w.Run(1);
            w.Closed();
            Assert.Equal(LinkFileStatus.SessionExpired, w.L.Status);
        }

        [Fact]
        public void Aviso_de_sesion_vencida_sin_caida_caduca_y_el_panic_siguiente_reconecta()
        {
            var w = new World();
            w.Event(Up, Up, LinkSignal.LoginExpired);
            w.Run(61);
            w.Panic();
            Assert.Equal(LinkFileStatus.GaveUp, w.L.Status);
            w.Run(10);
            Assert.Equal(new[] { 10 }, w.Connects);
        }

        [Fact]
        public void Sesion_vencida_y_caida_enseguida_no_reconecta()
        {
            var w = new World();
            w.Event(Up, Up, LinkSignal.LoginExpired);
            w.Run(30);
            w.Event(Down, Down);
            w.Event(Down, Down, LinkSignal.Panic);
            w.Closed();
            w.Run(600);
            Assert.Empty(w.Connects);
            Assert.Equal(LinkFileStatus.SessionExpired, w.L.Status);
        }

        [Fact]
        public void Gave_up_futuro_se_limita_a_la_hora_actual()
        {
            var w = new World(T0.AddYears(1));
            Assert.Equal(T0, w.L.GaveUpUtc);
            w.Heartbeat = T0.AddSeconds(10);
            w.Run(11);
            Assert.Null(w.L.GaveUpUtc);
        }

        [Fact]
        public void Panic_tras_una_desconexion_manual_no_reconecta()
        {
            var w = new World();
            w.Event(Down, Down, LinkSignal.UserAbort);
            w.Event(Down, Down, LinkSignal.Panic);
            w.Closed();
            w.Run(600);
            Assert.Empty(w.Connects);
        }

        [Theory]
        [InlineData(false)] // ConnectionLost: NT8 sigue con el mismo intento
        [InlineData(true)]  // la conexión nueva todavía no figura
        public void Una_lectura_caida_en_medio_del_intento_propio_no_para_la_serie(bool closed)
        {
            World w = new World().Panic();
            w.Run(10);
            w.Event(Wait, Wait);
            w.Event(Down, Down, LinkSignal.None, closed);
            w.Run(1);
            w.Event(Wait, Wait);
            Assert.Equal(LinkFileStatus.Reconnecting, w.L.Status);
            w.Run(5);
            w.Closed();
            w.Run(30);
            Assert.Equal(new[] { 10, 20, 40 }, w.Connects);
        }

        [Fact]
        public void Un_intento_propio_largo_con_un_cierre_en_medio_sigue_siendo_propio()
        {
            World w = new World().Panic();
            w.Run(10);
            w.Event(Wait, Wait);
            w.Run(40);
            w.Closed();
            w.Event(Wait, Wait);
            Assert.Equal(LinkFileStatus.Reconnecting, w.L.Status);
            w.Closed();
            w.Run(70);
            Assert.True(w.Connects.Count >= 2);
        }

        [Fact]
        public void Con_connection_lost_espera_a_que_nt8_termine()
        {
            World w = new World().Panic();
            w.Event(Down, Down);
            w.Run(300);
            Assert.Empty(w.Connects);
            w.Closed();
            w.Run(1);
            Assert.Single(w.Connects);
        }

        [Fact]
        public void Conexion_manual_entre_intentos_termina_la_serie_y_cambia_su_numero()
        {
            World w = new World().Panic();
            int cycle = w.L.CycleId;
            w.Run(95); // 55 s después del tercer intento
            w.Event(Wait, Wait);
            Assert.NotEqual(cycle, w.L.CycleId);
            w.Closed();
            w.Run(600);
            Assert.Equal(new[] { 10, 20, 40 }, w.Connects);
        }

        [Fact]
        public void La_cuenta_se_informa_recien_a_los_15s_de_ordenes_conectadas()
        {
            var w = new World();
            w.Run(14);
            Assert.False(w.L.AccountReadable);
            Assert.Contains("\"account_position\":null,\"active_orders\":null", w.L.Body(Mes, 0, 0));
            w.Run(1);
            Assert.Contains("\"account_position\":0,\"active_orders\":0", w.L.Body(Mes, 0, 0));
            w.Event(Down, Down);
            w.Event(Up, Up);
            Assert.False(w.L.AccountReadable);
        }

        [Fact]
        public void Gave_up_vuelve_a_null_solo_con_una_estrategia_viva()
        {
            World w = new World().Panic();
            DateTime gaveUp = w.L.GaveUpUtc.Value;
            w.Heartbeat = gaveUp.AddSeconds(3); // el último, escrito al cerrarse
            w.Run(20);
            Assert.NotNull(w.L.GaveUpUtc);
            w.Heartbeat = gaveUp.AddSeconds(30); // futuro: no prueba nada
            w.Run(1);
            Assert.NotNull(w.L.GaveUpUtc);
            w.Run(10);
            Assert.Null(w.L.GaveUpUtc);
        }

        [Fact]
        public void Heartbeat_viejo_no_borra_gave_up_guardado_en_disco()
        {
            var w = new World(T0.AddHours(-2)) { Heartbeat = T0.AddHours(-1) };
            w.Run(5);
            Assert.Equal(T0.AddHours(-2), w.L.GaveUpUtc);
            Assert.Empty(w.Connects); // tras reiniciar NT8 no retoma la serie
        }

        [Fact]
        public void Salto_de_reloj_no_deja_la_serie_parada_ni_en_rafaga()
        {
            World w = new World().Panic();
            w.Run(45);
            Assert.Equal(3, w.Connects.Count);
            w.Now = w.Now.AddHours(-3);
            w.Run(61);
            Assert.Equal(4, w.Connects.Count);
            Assert.True(w.L.DownSinceUtc <= w.Now);
            Assert.True(w.L.GaveUpUtc <= w.Now);
            w.Now = w.Now.AddHours(6);
            w.Run(5);
            Assert.Equal(5, w.Connects.Count);
        }

        [Fact]
        public void Suspension_durante_los_primeros_intentos_no_los_encadena()
        {
            World w = new World().Panic();
            w.Now = w.Now.AddMinutes(10);
            w.Run(59);
            Assert.Single(w.Connects);
        }

        [Fact]
        public void Json_igual_a_los_ejemplos_del_contrato()
        {
            var w = new World();
            w.Run(15);
            Check("conectado.json", w.L, new DateTime(2027, 1, 12, 14, 30, 0, 250, DateTimeKind.Utc), 0, 0);

            var l = new LinkSupervisor(T0.AddHours(-1), null);
            l.Tick(T0.AddHours(-1), R(Up, Up), null);
            l.OnConnectionEvent(new DateTime(2027, 1, 12, 14, 30, 12, 100, DateTimeKind.Utc), R(Down, Down), LinkSignal.None);
            Check("corte_breve.json", l, new DateTime(2027, 1, 12, 14, 30, 20, DateTimeKind.Utc), 1, 2); // sin enlace ⇒ null
            l.OnConnectionEvent(new DateTime(2027, 1, 12, 14, 31, 57, 400, DateTimeKind.Utc), R(Down, Down), LinkSignal.Panic);
            Check("nt8_dejo_de_reintentar.json", l, new DateTime(2027, 1, 12, 14, 32, 0, DateTimeKind.Utc), null, null);
            l.OnConnectionEvent(new DateTime(2027, 1, 12, 14, 33, 50, DateTimeKind.Utc), R(Up, Up), LinkSignal.None);
            l.Tick(new DateTime(2027, 1, 12, 14, 34, 10, DateTimeKind.Utc), R(Up, Up), null);
            Check("reconectado_sin_estrategia.json", l, new DateTime(2027, 1, 12, 14, 34, 10, DateTimeKind.Utc), 1, 2);
        }

        private static void Check(string example, LinkSupervisor l, DateTime now, int? position, int? orders)
        {
            string error;
            string json = l.ToJson(now, Mes, position, orders, out error);
            Assert.Null(error);
            Assert.Equal(Canon(File.ReadAllText(RepoPaths.Example("link", example))), Canon(json));
        }

        private static string Canon(string json)
        {
            object root;
            string error;
            Assert.True(BusJson.TryParse(json, out root, out error), error);
            var parts = new List<string>();
            foreach (KeyValuePair<string, object> kv in (Dictionary<string, object>)root)
            {
                var n = kv.Value as BusJson.Number;
                parts.Add(kv.Key + "=" + (n != null ? n.Value.ToString() : kv.Value ?? "null"));
            }
            parts.Sort(StringComparer.Ordinal);
            return string.Join("\n", parts).Replace(".000Z", "Z");
        }

        [Fact]
        public void Json_invalido_se_rechaza()
        {
            var w = new World();
            string error;
            Assert.Null(w.L.ToJson(T0, "MES MAR27", 0, 0, out error));
            Assert.Null(w.L.ToJson(T0, Mes, 0, -1, out error));
            Assert.Null(w.L.ToJson(T0.ToLocalTime(), Mes, 0, 0, out error));
            Assert.NotNull(error);
        }

        [Fact]
        public void Archivos_locales_ida_y_vuelta()
        {
            string dir = Path.Combine(Path.GetTempPath(), "sb_link_" + Guid.NewGuid().ToString("N"));
            try
            {
                Assert.Null(LinkFiles.LoadTarget(dir));
                Assert.Null(LinkFiles.LoadGaveUp(dir));
                var t = new LinkTarget { Account = "Sim\"101", Instrument = Mes, NtInstrument = "MES MAR27", BusDirectory = @"C:\SuperBot\bus\" };
                Assert.True(LinkFiles.SaveTarget(dir, t).Ok);
                LinkTarget r = LinkFiles.LoadTarget(dir);
                Assert.Equal(t.Account, r.Account);
                Assert.Equal(t.BusDirectory, r.BusDirectory);
                Assert.False(LinkFiles.StateIsBroken(dir));
                Assert.True(LinkFiles.SaveGaveUp(dir, T0).Ok);
                Assert.False(LinkFiles.StateIsBroken(dir));
                Assert.Equal(T0, LinkFiles.LoadGaveUp(dir));
                Assert.True(LinkFiles.SaveGaveUp(dir, null).Ok);
                Assert.Null(LinkFiles.LoadGaveUp(dir));
                Assert.False(LinkFiles.StateIsBroken(dir));
                File.WriteAllText(Path.Combine(dir, LinkFiles.StateFileName), "{\"gave");
                Assert.True(LinkFiles.StateIsBroken(dir));
                File.WriteAllText(Path.Combine(dir, LinkFiles.TargetFileName), "{\"account\":1}");
                Assert.Null(LinkFiles.LoadTarget(dir));
                foreach (string bus in new[] { @"\\srv\bus", "//srv/bus", "bus", @"C:bus", @"\\?\C:\bus", "" })
                {
                    t.BusDirectory = bus;
                    Assert.False(LinkFiles.TargetIsDisabled(dir));
                    Assert.False(LinkFiles.SaveTarget(dir, t).Ok);
                    Assert.True(LinkFiles.TargetIsDisabled(dir)); // el destino anterior deja de valer
                    Assert.Null(LinkFiles.LoadTarget(dir));
                    File.WriteAllText(Path.Combine(dir, LinkFiles.TargetFileName),
                                      "{\"account\":\"Sim101\",\"instrument\":\"MES 03-27\",\"nt_instrument\":\"MES MAR27\",\"bus_directory\":\"" +
                                      bus.Replace("\\", "\\\\") + "\"}");
                    Assert.Null(LinkFiles.LoadTarget(dir));
                }
                File.WriteAllText(Path.Combine(dir, "heartbeat.json"), "{\"ts\":\"2027-01-12 14:30Z\"}");
                Assert.Null(LinkFiles.ReadHeartbeatTs(dir));
                File.Delete(Path.Combine(dir, "heartbeat.json"));
                File.Copy(RepoPaths.Example("heartbeat", "armed_flat.json"), Path.Combine(dir, "heartbeat.json"));
                Assert.Equal(DateTimeKind.Utc, LinkFiles.ReadHeartbeatTs(dir).Value.Kind);
                Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }
}
