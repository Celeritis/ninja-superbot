using System;
using System.Collections.Generic;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>
    /// Las tres partes de la cartera contra los programas Python de las pruebas (engine.py, noise.py, dips.py), corridos
    /// sobre la misma serie inventada. Los valores esperados salieron de esos programas, no de este código.
    /// </summary>
    public class CarteraTests
    {
        private struct Minute
        {
            public DateTime EndUtc;
            public double O, H, L, C;
        }

        private static long Unix(DateTime utc)
        {
            return (utc.Ticks - new DateTime(1970, 1, 1).Ticks) / TimeSpan.TicksPerSecond;
        }

        /// <summary>Serie determinista con enteros: la misma cuenta está en el generador de los valores esperados.</summary>
        private static IEnumerable<Minute> Series()
        {
            long x = 20261231;
            long price = 60000; // en ticks de 0,25
            var start = new DateTime(2021, 1, 3, 23, 0, 0, DateTimeKind.Utc);
            var stop = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (DateTime t = start; t < stop; t = t.AddMinutes(1))
            {
                DateTime et = SessionFilter.UtcToEt(t);
                bool open = et.Hour != 17 && et.DayOfWeek != DayOfWeek.Saturday &&
                            !(et.DayOfWeek == DayOfWeek.Friday && et.Hour >= 17) &&
                            !(et.DayOfWeek == DayOfWeek.Sunday && et.Hour < 18);
                if (!open) continue;
                x = (x * 1103515245 + 12345) & 0x7fffffff;
                long step = (x >> 16) % 21 - 10;
                if (et.Hour >= 9 && et.Hour < 16) step *= 3;
                if ((x >> 10) % 37 == 0) step += 1;
                long o = price;
                price = Math.Max(4000, price + step);
                yield return new Minute
                {
                    EndUtc = t.AddMinutes(1),
                    O = o * 0.25,
                    C = price * 0.25,
                    H = (Math.Max(o, price) + (x >> 8) % 5) * 0.25,
                    L = (Math.Min(o, price) - (x >> 12) % 5) * 0.25
                };
            }
        }

        [Fact]
        public void Ruptura_MismasOperacionesQueLaPrueba()
        {
            var engine = new BreakoutEngine();
            var order = new BreakoutOrder();
            var trades = new List<string>();
            bool inPosition = false;
            double stop = 0, target = 0, entry = 0;
            long entryTime = 0;
            foreach (Minute m in Series())
            {
                long start = Unix(m.EndUtc) - 60;
                bool filledNow = false;
                if (!inPosition && order.Active && m.H >= order.Level)
                {
                    entry = Math.Max(order.Level, m.O);
                    stop = entry - order.StopDistance;
                    target = entry + order.TargetDistance;
                    entryTime = start;
                    inPosition = filledNow = true;
                    engine.OnFilled();
                }
                if (inPosition && (m.L <= stop || !filledNow && m.H >= target))
                {
                    double exit = m.L <= stop ? Math.Min(stop, m.O) : target;
                    trades.Add(entryTime + ">" + start + ":" + Math.Round((exit - entry) * 100));
                    inPosition = false;
                }
                order = engine.OnMinute(m.EndUtc, m.O, m.H, m.L, m.C, inPosition);
            }
            AssertSame("52 1611798840>1611848520:-8780 1670881680>1670967000:-8581 3781670992", trades);
        }

        [Fact]
        public void RuidoDia_MismasOperacionesQueLaPrueba()
        {
            var engine = new NoiseAreaEngine();
            var changes = new List<string>();
            int last = 0;
            foreach (Minute m in Series())
            {
                int position = engine.OnMinute(SessionFilter.UtcToEt(m.EndUtc), m.O, m.C);
                if (position == last) continue;
                changes.Add(Unix(m.EndUtc) + ":" + position);
                last = position;
            }
            AssertSame("1092 1611586800:-1 1672434000:0 2685620379", changes);
        }

        [Fact]
        public void Caidas_MismasOperacionesQueLaPrueba()
        {
            var engine = new DipEngine(CashMarket.NewYork);
            var changes = new List<string>();
            bool last = false;
            foreach (Minute m in Series())
            {
                bool now = engine.OnMinute(m.EndUtc, m.H, m.L, m.C);
                if (now == last) continue;
                changes.Add(Unix(m.EndUtc) + ":" + (now ? 1 : 0));
                last = now;
            }
            AssertSame("8 1639515600:1 1663963200:0 500310744", changes);
        }

        /// <summary>Cantidad, primera, última y suma de control de todas.</summary>
        private static void AssertSame(string expected, List<string> actual)
        {
            uint hash = 2166136261;
            foreach (string s in actual)
                foreach (char c in s + "|")
                    hash = unchecked((hash ^ c) * 16777619);
            string got = actual.Count == 0 ? "0" : actual.Count + " " + actual[0] + " " + actual[actual.Count - 1] + " " + hash;
            Assert.Equal(expected, got);
        }

        [Theory]
        [InlineData("2026-12-31", true, false)]
        [InlineData("2027-01-01", false, false)]
        [InlineData("2026-04-03", false, false)] // Viernes Santo
        [InlineData("2026-07-03", false, false)] // 4 de julio en sábado
        [InlineData("2025-07-03", true, true)]
        [InlineData("2026-11-27", true, true)]
        [InlineData("2026-12-24", true, true)]
        [InlineData("2025-01-09", false, false)]
        [InlineData("2022-01-03", true, false)] // 1 de enero en sábado: no se traslada
        [InlineData("2021-12-31", true, false)]
        public void NuevaYork_RuedasYCierresAnticipados(string date, bool session, bool early)
        {
            DateTime d = DateTime.Parse(date, System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(session, MarketCalendar.IsSession(CashMarket.NewYork, d));
            Assert.Equal(early, MarketCalendar.IsEarlyClose(d));
        }

        [Fact]
        public void Tokio_HorarioFeriadosYLimiteDeLaLista()
        {
            Assert.Equal(new TimeSpan(15, 0, 0), MarketCalendar.Close(CashMarket.Tokyo, new DateTime(2024, 11, 1)));
            Assert.Equal(new TimeSpan(15, 30, 0), MarketCalendar.Close(CashMarket.Tokyo, new DateTime(2024, 11, 5)));
            Assert.False(MarketCalendar.IsSession(CashMarket.Tokyo, new DateTime(2020, 10, 1)));
            Assert.False(MarketCalendar.IsSession(CashMarket.Tokyo, new DateTime(2026, 12, 31)));
            Assert.True(MarketCalendar.IsSession(CashMarket.Tokyo, new DateTime(2026, 12, 30)));
            Assert.False(MarketCalendar.IsSession(CashMarket.Tokyo, new DateTime(2028, 3, 1)));
            Assert.Equal(new DateTime(2026, 3, 3, 9, 0, 0),
                         MarketCalendar.ToLocal(CashMarket.Tokyo, new DateTime(2026, 3, 3, 0, 0, 0, DateTimeKind.Utc)));
        }

        [Fact]
        public void RuidoDia_UnMinutoFaltanteEnLaRevisionNoSaltaLaRevision()
        {
            int full = CountPositions(false), missing = CountPositions(true);
            Assert.InRange(missing, full - full / 10, full + full / 10);
            Assert.True(full > 50);
        }

        private static int CountPositions(bool skipLastBeforeCheck)
        {
            var engine = new NoiseAreaEngine();
            int last = 0, n = 0;
            foreach (Minute m in Series())
            {
                if (skipLastBeforeCheck && m.EndUtc.Minute % 30 == 0 && m.EndUtc.Day % 3 == 0) continue;
                int position = engine.OnMinute(SessionFilter.UtcToEt(m.EndUtc), m.O, m.C);
                if (position != last && position != 0) n++;
                last = position;
            }
            return n;
        }

        [Fact]
        public void Ruptura_CierreEnElPrimerMinutoDeLaHoraNoEvaluaEsaHora()
        {
            // Se busca un primer minuto de hora con señal; repetido con posición hasta el minuto previo, no debe haber orden.
            DateTime signal = DateTime.MinValue;
            var probe = new BreakoutEngine();
            foreach (Minute m in Series())
            {
                if (!probe.OnMinute(m.EndUtc, m.O, m.H, m.L, m.C, false).Active) continue;
                signal = m.EndUtc;
                break;
            }
            Assert.Equal(1, signal.Minute);

            foreach (bool filledInside in new[] { false, true })
            {
                var engine = new BreakoutEngine();
                foreach (Minute m in Series())
                {
                    if (m.EndUtc > signal.AddMinutes(30)) break;
                    if (filledInside && m.EndUtc == signal) engine.OnFilled();
                    bool inPosition = !filledInside && m.EndUtc < signal;
                    Assert.False(engine.OnMinute(m.EndUtc, m.O, m.H, m.L, m.C, inPosition).Active);
                }
            }
        }

        [Fact]
        public void Ruptura_ConPosicionNoHayOrden()
        {
            var engine = new BreakoutEngine();
            foreach (Minute m in Series())
                Assert.False(engine.OnMinute(m.EndUtc, m.O, m.H, m.L, m.C, true).Active);
        }
    }
}
