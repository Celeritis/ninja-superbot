using System;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>
    /// Imita a SessionIterator de NT8 8.1.9.3 (medido el 23/12/2026): parado en una sesión, toda hora anterior a su
    /// apertura da false; una hora posterior al cierre lo pasa a la sesión siguiente. Sesiones de 18:00 a 17:00 ET.
    /// </summary>
    internal sealed class ForwardOnlySessions
    {
        private readonly Func<DateTime, bool> _closed;
        private DateTime? _day; // día de la sesión actual
        public int Resets;

        public ForwardOnlySessions(Func<DateTime, bool> closed) { _closed = closed; }

        public void Reset() { _day = null; Resets++; }

        public bool IsInSession(DateTime t)
        {
            if (!_day.HasValue || t > _day.Value.AddHours(17))
            {
                DateTime day = t.TimeOfDay > TimeSpan.FromHours(17) ? t.Date.AddDays(1) : t.Date;
                while (_closed(day.AddHours(12))) day = day.AddDays(1);
                _day = day;
            }
            return t > _day.Value.AddHours(-6) && t <= _day.Value.AddHours(17);
        }
    }

    public class SessionLookupTests
    {
        private static readonly DateTime Wed = new DateTime(2026, 12, 23, 12, 0, 0);

        private static bool Weekend(DateTime t)
        {
            return t.DayOfWeek == DayOfWeek.Saturday || t.DayOfWeek == DayOfWeek.Sunday;
        }

        [Fact]
        public void Responde_bien_por_dias_anteriores_aunque_el_iterador_solo_avance()
        {
            var raw = new ForwardOnlySessions(Weekend);
            Assert.True(raw.IsInSession(Wed));
            Assert.False(raw.IsInSession(Wed.AddDays(-1))); // el defecto de NT8

            var it = new ForwardOnlySessions(Weekend);
            var s = new SessionLookup(it.IsInSession, it.Reset);
            Assert.True(s.IsInSession(Wed));
            Assert.True(s.IsInSession(Wed.AddDays(-1)));
            Assert.True(s.IsInSession(Wed.AddDays(-5)));  // viernes 18
            Assert.False(s.IsInSession(Wed.AddDays(-3))); // domingo 20 al mediodía
            Assert.True(s.IsInSession(Wed));
        }

        [Fact]
        public void Un_recorrido_ascendente_no_reinicia()
        {
            var it = new ForwardOnlySessions(Weekend);
            var s = new SessionLookup(it.IsInSession, it.Reset);
            for (int i = 0; i < 390; i++) Assert.True(s.IsInSession(Wed.AddMinutes(i - 150)));
            Assert.True(s.IsInSession(Wed.AddMinutes(239))); // repetir la misma hora tampoco
            Assert.Equal(0, it.Resets);
        }
    }
}
