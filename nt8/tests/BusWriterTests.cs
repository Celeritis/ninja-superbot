using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class BusWriterTests
    {
        // Mismo patrón que consume el core (docs/03 §3, ADR 0005 I1).
        private static readonly Regex CoreBatchPattern = new Regex(@"^(trades|signals|bars_1m)(_[0-9TZ]+)?\.csv$");

        private static BarRow Bar(int minute)
        {
            BarRow row;
            string error;
            Assert.True(BarRow.TryCreate("MES 03-27", BusRowsTests.Utc(2027, 1, 12, 14, minute), 10, 10.25, 9.75, 10, 1, out row, out error), error);
            return row;
        }

        private static SignalRow Signal()
        {
            SignalRow row;
            string error;
            Assert.True(SignalRow.TryCreate(Guid.NewGuid(), BusRowsTests.Utc(2027, 1, 12, 14, 50), Direction.Long, true, null,
                                            BusRowsTests.Filters(), RunMode.Sim, "0.1.0", out row, out error), error);
            return row;
        }

        private static Heartbeat Hb(BotState state, StateReason reason)
        {
            Heartbeat hb;
            string error;
            Assert.True(Heartbeat.TryCreate(BusRowsTests.Utc(2027, 1, 12, 14, 0), state, 0, null, 0, true, "0.1.0", reason,
                                            reason == StateReason.None ? null : "detalle", out hb, out error), error);
            return hb;
        }

        [Fact]
        public void Flush_escribe_un_lote_por_mensaje_con_nombre_I1()
        {
            using (var dir = new TempDir())
            {
                var w = new BusWriter(dir.Path, () => BusRowsTests.Utc(2027, 1, 12, 15, 14, 37, 480));
                Assert.True(w.Enqueue(Bar(31)).Ok);
                Assert.True(w.Enqueue(Bar(32)).Ok);
                Assert.True(w.Enqueue(Signal()).Ok);
                Assert.Equal(3, w.PendingRows);

                BusResult r = w.Flush();
                Assert.True(r.Ok, r.Error);
                Assert.Equal(0, w.PendingRows);

                string[] names = Directory.GetFiles(dir.Path).Select(Path.GetFileName).OrderBy(n => n).ToArray();
                Assert.Equal(new[] { "bars_1m_20270112T151437480Z.csv", "signals_20270112T151437481Z.csv" }, names);
                Assert.All(names, n => Assert.Matches(CoreBatchPattern, n));
            }
        }

        [Fact]
        public void Lote_utf8_sin_bom_lf_y_encabezado_del_contrato()
        {
            using (var dir = new TempDir())
            {
                var w = new BusWriter(dir.Path, () => BusRowsTests.Utc(2027, 1, 12, 15, 0));
                w.Enqueue(Bar(31));
                Assert.True(w.Flush().Ok);
                byte[] bytes = File.ReadAllBytes(dir.File("bars_1m_20270112T150000000Z.csv"));
                Assert.NotEqual(0xEF, bytes[0]);
                Assert.Equal(
                    "instrument,ts,o,h,l,c,v\nMES 03-27,2027-01-12T14:30:00Z,10,10.25,9.75,10,1\n",
                    Encoding.UTF8.GetString(bytes));
            }
        }

        [Fact]
        public void Flush_sin_filas_no_escribe_nada()
        {
            using (var dir = new TempDir())
            {
                var w = new BusWriter(dir.Path, null);
                Assert.True(w.Flush().Ok);
                Assert.Empty(Directory.GetFiles(dir.Path));
            }
        }

        [Fact]
        public void Nunca_pisa_un_lote_existente_ni_anexa()
        {
            using (var dir = new TempDir())
            {
                DateTime now = BusRowsTests.Utc(2027, 1, 12, 15, 0);
                File.WriteAllText(dir.File("bars_1m_20270112T150000000Z.csv"), "previo");
                var w = new BusWriter(dir.Path, () => now);
                w.Enqueue(Bar(31));
                Assert.True(w.Flush().Ok);
                w.Enqueue(Bar(32));
                Assert.True(w.Flush().Ok); // mismo reloj: el nombre avanza 1 ms

                Assert.Equal("previo", File.ReadAllText(dir.File("bars_1m_20270112T150000000Z.csv")));
                Assert.True(File.Exists(dir.File("bars_1m_20270112T150000001Z.csv")));
                Assert.True(File.Exists(dir.File("bars_1m_20270112T150000002Z.csv")));
            }
        }

        [Fact]
        public void Directorio_inexistente_conserva_filas_y_reintenta_en_el_proximo_flush()
        {
            using (var dir = new TempDir())
            {
                string bus = Path.Combine(dir.Path, "bus");
                var w = new BusWriter(bus, () => BusRowsTests.Utc(2027, 1, 12, 15, 0));
                w.Enqueue(Bar(31));
                BusResult r = w.Flush();
                Assert.False(r.Ok);
                Assert.DoesNotContain(dir.Path, r.Error); // sin rutas en el error
                Assert.Equal(1, w.PendingRows);
                Assert.False(Directory.Exists(bus)); // no lo crea

                Directory.CreateDirectory(bus);
                Assert.True(w.Flush().Ok);
                Assert.Equal(0, w.PendingRows);
                Assert.Single(Directory.GetFiles(bus));
            }
        }

        [Fact]
        public void Tope_de_filas_pendientes()
        {
            using (var dir = new TempDir())
            {
                var w = new BusWriter(Path.Combine(dir.Path, "no-existe"), null);
                BarRow bar = Bar(31);
                SignalRow sig = Signal();
                int barLimit = BusWriter.MaxPendingRows - BusWriter.ReservedRows;
                for (int i = 0; i < barLimit; i++)
                    Assert.True(w.Enqueue(bar).Ok);
                Assert.False(w.Enqueue(bar).Ok); // las barras no ocupan la reserva
                for (int i = 0; i < BusWriter.ReservedRows; i++)
                    Assert.True(w.Enqueue(sig).Ok);
                Assert.False(w.Enqueue(sig).Ok);
                Assert.Equal(BusWriter.MaxPendingRows, w.PendingRows);
            }
        }

        [Fact]
        public void Enqueue_null_es_error_sin_excepcion()
        {
            var w = new BusWriter("C:\\no-importa", null);
            Assert.False(w.Enqueue((BarRow)null).Ok);
            Assert.False(w.Enqueue((SignalRow)null).Ok);
            Assert.False(w.Enqueue((TradeRow)null).Ok);
            Assert.False(w.WriteHeartbeat(null).Ok);
        }

        [Fact]
        public void Heartbeat_crea_y_reemplaza_sin_dejar_tmp()
        {
            using (var dir = new TempDir())
            {
                var w = new BusWriter(dir.Path, null);
                Assert.True(w.WriteHeartbeat(Hb(BotState.Armed, StateReason.None)).Ok);
                Assert.Contains("\"state\":\"ARMED\"", File.ReadAllText(dir.File("heartbeat.json")));

                BusResult r = w.WriteHeartbeat(Hb(BotState.Locked, StateReason.ManualLock));
                Assert.True(r.Ok, r.Error);
                Assert.Contains("\"state_reason\":\"MANUAL_LOCK\"", File.ReadAllText(dir.File("heartbeat.json")));
                Assert.Equal(new[] { "heartbeat.json" }, Directory.GetFiles(dir.Path).Select(Path.GetFileName).ToArray());
            }
        }

        [Fact]
        public void Heartbeat_directorio_inexistente_es_error()
        {
            using (var dir = new TempDir())
            {
                var w = new BusWriter(Path.Combine(dir.Path, "no-existe"), null);
                Assert.False(w.WriteHeartbeat(Hb(BotState.Armed, StateReason.None)).Ok);
            }
        }

        [Fact]
        public void BatchFileName_formato()
        {
            Assert.Equal("trades_20270112T151437480Z.csv",
                         BusWriter.BatchFileName("trades", BusRowsTests.Utc(2027, 1, 12, 15, 14, 37, 480)));
        }
    }
}
