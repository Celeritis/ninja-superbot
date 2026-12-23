using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class DayStateReaderTests
    {
        private static readonly DateTime Day = new DateTime(2027, 1, 12);
        private static readonly DateTime T0 = new DateTime(2027, 1, 12, 15, 0, 0, DateTimeKind.Utc);

        private static string Json(DateTime tsUtc, string date = "2027-01-12", bool complete = true)
        {
            const string run = "{\"long_taken\":1,\"short_taken\":0,\"unresolved_today\":0,\"winner\":false," +
                               "\"realized_pnl_usd\":-16.25,\"week_pnl_before_today_usd\":-20}";
            return "{\"ts\":\"" + tsUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") + "\",\"date_et\":\"" + date + "\",\"complete\":" +
                   (complete ? "true,\"incomplete_reason\":null" : "false,\"incomplete_reason\":\"1 lote pendiente\"") +
                   ",\"lock_reason\":null,\"sim\":" + run + ",\"live\":" + run + ",\"version\":\"1.3.0\"}";
        }

        private static void Write(TempDir d, string json)
        {
            File.WriteAllText(d.File(DayStateReader.FileName), json);
        }

        /// <summary>Lector con el reloj que fija cada Poll.</summary>
        private sealed class Clocked
        {
            private readonly DayStateReader _r;
            private DateTime _now;
            public Clocked(string dir) { _r = new DayStateReader(dir, new BusWriter(dir, null), () => _now); }
            public void Restart() { _r.Restart(); }
            public DayStateResult Poll(DateTime day, DateTime nowUtc) { _now = nowUtc; return _r.Poll(day); }
        }

        private static Clocked Reader(TempDir d) { return new Clocked(d.Path); }

        [Fact]
        public void Si_el_reloj_retrocede_la_marca_se_renueva()
        {
            using (var d = new TempDir())
            {
                Clocked r = Reader(d);
                r.Poll(Day, T0.AddMinutes(10));
                r.Poll(Day, T0);
                Write(d, Json(T0.AddSeconds(1)));
                Assert.Equal(DayStateStatus.Valid, r.Poll(Day, T0.AddSeconds(5)).Status);
            }
        }

        [Theory]
        [InlineData("sin_actividad.json")]
        [InlineData("long_perdedor.json")]
        [InlineData("bloqueo_semanal.json")]
        [InlineData("incompleto.json")]
        [InlineData("trade_sin_cierre.json")]
        public void Ejemplos_del_contrato(string file)
        {
            DayState s;
            string error;
            Assert.True(DayStateReader.TryParse(File.ReadAllText(RepoPaths.Example("day_state", file)), out s, out error), error);
            Assert.Equal(DateTimeKind.Utc, s.TsUtc.Kind);
            if (file == "bloqueo_semanal.json")
            {
                Assert.Equal(StateReason.WeeklyLoss, s.LockReason);
                Assert.Equal(-104.2, s.For(RunMode.Sim).WeekPnlBeforeTodayUsd);
                Assert.Equal(0, s.For(RunMode.Live).WeekPnlBeforeTodayUsd);
            }
            Assert.Equal(file != "incompleto.json", s.Complete);
        }

        [Fact]
        public void Solo_acepta_un_ts_posterior_a_ver_el_bus_vacio()
        {
            using (var d = new TempDir())
            {
                Clocked r = Reader(d);
                Write(d, Json(T0));
                DayStateResult x = r.Poll(Day, T0);          // mismo instante: no alcanza
                Assert.Equal(DayStateStatus.Waiting, x.Status);
                Assert.Contains("sin actualizar", x.Detail);
                Write(d, Json(T0.AddMilliseconds(1)));
                x = r.Poll(Day, T0.AddSeconds(5));
                Assert.Equal(DayStateStatus.Valid, x.Status);
                Assert.Equal(1, x.State.Sim.LongTaken);

                r.Restart();                                  // lectura de las 09:30: el mismo archivo ya no sirve
                Assert.Equal(DayStateStatus.Waiting, r.Poll(Day, T0.AddSeconds(10)).Status);
            }
        }

        [Theory]
        [InlineData("signals_20270112T145959000Z.csv")]
        [InlineData("trades_20270112T145959000Z.csv")]
        [InlineData("trades.csv")]
        public void Espera_a_que_el_core_archive_los_lotes(string batch)
        {
            using (var d = new TempDir())
            {
                Clocked r = Reader(d);
                File.WriteAllText(d.File(batch), "x");
                Write(d, Json(T0.AddSeconds(1)));
                Assert.Contains("sin archivar", r.Poll(Day, T0.AddSeconds(2)).Detail);
                File.Delete(d.File(batch));
                // El archivo es anterior a ver el bus vacío: puede no incluir ese lote.
                Assert.Equal(DayStateStatus.Waiting, r.Poll(Day, T0.AddSeconds(7)).Status);
                Write(d, Json(T0.AddSeconds(8)));
                Assert.Equal(DayStateStatus.Valid, r.Poll(Day, T0.AddSeconds(12)).Status);
            }
        }

        [Fact]
        public void Un_lote_de_velas_o_un_tmp_no_frenan()
        {
            using (var d = new TempDir())
            {
                Clocked r = Reader(d);
                File.WriteAllText(d.File("bars_1m_20270112T145959000Z.csv"), "x");
                File.WriteAllText(d.File("signals_20270112T145959000Z.csv.tmp"), "x");
                r.Poll(Day, T0);
                Write(d, Json(T0.AddSeconds(1)));
                Assert.Equal(DayStateStatus.Valid, r.Poll(Day, T0.AddSeconds(5)).Status);
            }
        }

        [Fact]
        public void Ausente_de_otro_dia_incompleto_o_adelantado_sigue_esperando()
        {
            using (var d = new TempDir())
            {
                Clocked r = Reader(d);
                Assert.Contains("ausente", r.Poll(Day, T0).Detail);
                DateTime now = T0.AddSeconds(5);
                Write(d, Json(T0.AddSeconds(1), "2027-01-11"));
                Assert.Contains("otro día", r.Poll(Day, now).Detail);
                Write(d, Json(T0.AddSeconds(1), complete: false));
                Assert.Contains("1 lote pendiente", r.Poll(Day, now).Detail);
                Write(d, Json(T0.AddHours(1)));
                Assert.Contains("adelantado", r.Poll(Day, now).Detail);
                Assert.Equal(DayStateStatus.Waiting, r.Poll(Day, now).Status);
            }
        }

        [Fact]
        public void Archivo_en_uso_sigue_esperando()
        {
            using (var d = new TempDir())
            {
                Clocked r = Reader(d);
                Write(d, Json(T0.AddSeconds(1)));
                using (new FileStream(d.File(DayStateReader.FileName), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Assert.Equal(DayStateStatus.Waiting, r.Poll(Day, T0).Status);
                }
            }
        }

        [Fact]
        public void Directorio_inexistente_es_invalido_sin_rutas()
        {
            using (var d = new TempDir())
            {
                string dir = d.File("no-existe");
                DayStateResult x = new Clocked(dir).Poll(Day, T0);
                Assert.Equal(DayStateStatus.Invalid, x.Status);
                Assert.DoesNotContain(d.Path, x.Detail);
            }
        }

        public static IEnumerable<object[]> Broken()
        {
            string ok = Json(T0);
            yield return new object[] { "{", null };
            yield return new object[] { "[]", "objeto" };
            yield return new object[] { ok.Replace("1.3.0", "2.0.0"), "major" };
            yield return new object[] { ok.Replace("\"1.3.0\"", "\"1.3\""), "semver" };
            yield return new object[] { ok.Replace("\"complete\":true", "\"complete\":1"), "complete" };
            yield return new object[] { ok.Replace("\"incomplete_reason\":null", "\"incomplete_reason\":\"x\""), "incomplete_reason" };
            yield return new object[] { ok.Replace("\"lock_reason\":null", "\"lock_reason\":\"MANUAL_LOCK\""), "lock_reason" };
            yield return new object[] { ok.Replace("\"lock_reason\":null", "\"lock_reason\":0"), "lock_reason" };
            yield return new object[] { ok.Replace("\"lock_reason\":null,", ""), "lock_reason" };
            yield return new object[] { ok.Replace("\"lock_reason\"", "\"otro\":1,\"lock_reason\""), "otro" };
            yield return new object[] { ok.Replace("\"unresolved_today\":0", "\"unresolved_today\":2"), "unresolved_today" };
            yield return new object[] { ok.Replace("\"long_taken\":1", "\"long_taken\":-1"), "contador" };
            yield return new object[] { ok.Replace("\"long_taken\":1", "\"long_taken\":1.5"), "contador" };
            yield return new object[] { ok.Replace("\"winner\":false", "\"winner\":null"), "winner" };
            yield return new object[] { ok.Replace("-16.25", "\"-16.25\""), "PnL" };
            yield return new object[] { ok.Replace("2027-01-12T", "2027-13-12T"), "ts" };
            yield return new object[] { ok.Replace("\"date_et\":\"2027-01-12\"", "\"date_et\":\"2027-02-30\""), "date_et" };
        }

        [Theory]
        [MemberData(nameof(Broken))]
        public void Fuera_de_schema_es_invalido_sin_esperar(string json, string fragment)
        {
            using (var d = new TempDir())
            {
                Write(d, json);
                DayStateResult x = Reader(d).Poll(Day, T0);
                Assert.Equal(DayStateStatus.Invalid, x.Status);
                if (fragment != null) Assert.Contains(fragment, x.Detail);
                Assert.True(x.Detail.Length <= 200);
            }
        }

        [Fact]
        public void Bom_o_tamano_excesivo_es_invalido()
        {
            using (var d = new TempDir())
            {
                Clocked r = Reader(d);
                File.WriteAllText(d.File(DayStateReader.FileName), Json(T0), new System.Text.UTF8Encoding(true));
                Assert.Equal(DayStateStatus.Invalid, r.Poll(Day, T0).Status);
                Write(d, new string(' ', DayStateReader.MaxBytes + 1));
                Assert.Equal(DayStateStatus.Invalid, r.Poll(Day, T0).Status);
            }
        }
    }

    public class BusWriterDurableTests
    {
        private static SignalRow Signal()
        {
            SignalRow row;
            string error;
            Assert.True(SignalRow.TryCreate(Guid.NewGuid(), BusRowsTests.Utc(2027, 1, 12, 14, 50), Direction.Long, true, null,
                                            BusRowsTests.Filters(), RunMode.Sim, "0.2.0", out row, out error), error);
            return row;
        }

        [Fact]
        public void WriteNow_escribe_solo_esa_fila_y_si_falla_la_descarta()
        {
            using (var d = new TempDir())
            {
                string bus = d.File("bus");
                var w = new BusWriter(bus, null);
                Assert.False(w.WriteNow(Signal()).Ok);
                Assert.Equal(0, w.PendingRows);
                Assert.False(w.HasPendingTradingRows);

                Directory.CreateDirectory(bus);
                w.Enqueue(Signal());
                Assert.True(w.HasPendingTradingRows);
                Assert.True(w.WriteNow(Signal()).Ok);
                Assert.Equal(1, w.PendingRows);
                Assert.Single(Directory.GetFiles(bus, "signals_*.csv"));
                Assert.False(w.WriteNow(null).Ok);
            }
        }
    }
}
