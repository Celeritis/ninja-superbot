using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Bolsa cuyo horario al contado define la rueda (cartera, docs/adr/0017).</summary>
    public enum CashMarket { NewYork, Tokyo }

    /// <summary>
    /// Ruedas de las bolsas de Nueva York y Tokio. Puro. Nueva York sale por regla (igual que nyse.py, el programa de las
    /// pruebas); Tokio, de una lista de feriados que vale de 2019 a 2027.
    /// </summary>
    public static class MarketCalendar
    {
        /// <summary>Último año con feriados de Tokio cargados. Después, Tokio se trata como cerrado.</summary>
        public const int LastTokyoYear = 2027;

        private const int FirstTokyoYear = 2019;

        /// <summary>Desde esta fecha Tokio cierra 15:30 en lugar de 15:00.</summary>
        private static readonly DateTime TokyoLateCloseFrom = new DateTime(2024, 11, 5);

        // Feriados de Japón en día hábil, 31/12 y 2-3/01, más el corte de sistemas del 01/10/2020.
        private static readonly HashSet<int> TokyoClosed = new HashSet<int>
        {
            20190101, 20190102, 20190103, 20190114, 20190211, 20190321, 20190429, 20190430, 20190501, 20190502,
            20190503, 20190506, 20190715, 20190812, 20190916, 20190923, 20191014, 20191022, 20191104, 20191231,
            20200101, 20200102, 20200103, 20200113, 20200211, 20200224, 20200320, 20200429, 20200504, 20200505,
            20200506, 20200723, 20200724, 20200810, 20200921, 20200922, 20201001, 20201103, 20201123, 20201231,
            20210101, 20210111, 20210211, 20210223, 20210429, 20210503, 20210504, 20210505, 20210722, 20210723,
            20210809, 20210920, 20210923, 20211103, 20211123, 20211231, 20220103, 20220110, 20220211, 20220223,
            20220321, 20220429, 20220503, 20220504, 20220505, 20220718, 20220811, 20220919, 20220923, 20221010,
            20221103, 20221123, 20230102, 20230103, 20230109, 20230223, 20230321, 20230503, 20230504, 20230505,
            20230717, 20230811, 20230918, 20231009, 20231103, 20231123, 20240101, 20240102, 20240103, 20240108,
            20240212, 20240223, 20240320, 20240429, 20240503, 20240506, 20240715, 20240812, 20240916, 20240923,
            20241014, 20241104, 20241231, 20250101, 20250102, 20250103, 20250113, 20250211, 20250224, 20250320,
            20250429, 20250505, 20250506, 20250721, 20250811, 20250915, 20250923, 20251013, 20251103, 20251124,
            20251231, 20260101, 20260102, 20260112, 20260211, 20260223, 20260320, 20260429, 20260504, 20260505,
            20260506, 20260720, 20260811, 20260921, 20260922, 20260923, 20261012, 20261103, 20261123, 20261231,
            20270101, 20270111, 20270211, 20270223, 20270322, 20270429, 20270503, 20270504, 20270505, 20270719,
            20270811, 20270920, 20270923, 20271011, 20271103, 20271123, 20271231
        };

        private static readonly Dictionary<int, HashSet<DateTime>> NyHolidays = new Dictionary<int, HashSet<DateTime>>();
        private static readonly object Sync = new object();

        public static bool IsSession(CashMarket market, DateTime date)
        {
            DateTime d = date.Date;
            if (d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday) return false;
            if (market == CashMarket.NewYork) return !NewYorkHolidays(d.Year).Contains(d);
            if (d.Year < FirstTokyoYear || d.Year > LastTokyoYear) return false;
            return !TokyoClosed.Contains(d.Year * 10000 + d.Month * 100 + d.Day);
        }

        /// <summary>Rueda de Nueva York con cierre a las 13:00.</summary>
        public static bool IsEarlyClose(DateTime date)
        {
            DateTime d = date.Date;
            if (!IsSession(CashMarket.NewYork, d)) return false;
            if (d == Nth(d.Year, 11, DayOfWeek.Thursday, 4).AddDays(1)) return true;
            if (d.Month == 12 && d.Day == 24) return true;
            if (d.Month != 7 || d.Day != 3) return false;
            DayOfWeek fourth = d.AddDays(1).DayOfWeek;
            return fourth >= DayOfWeek.Tuesday && fourth <= DayOfWeek.Friday;
        }

        /// <summary>Apertura al contado, en hora local de la bolsa.</summary>
        public static TimeSpan Open(CashMarket market)
        {
            return market == CashMarket.NewYork ? new TimeSpan(9, 30, 0) : new TimeSpan(9, 0, 0);
        }

        /// <summary>Cierre al contado de esa rueda, en hora local de la bolsa.</summary>
        public static TimeSpan Close(CashMarket market, DateTime date)
        {
            if (market == CashMarket.NewYork) return new TimeSpan(IsEarlyClose(date) ? 13 : 16, 0, 0);
            return date.Date >= TokyoLateCloseFrom ? new TimeSpan(15, 30, 0) : new TimeSpan(15, 0, 0);
        }

        /// <summary>Hora local de la bolsa a partir de UTC.</summary>
        public static DateTime ToLocal(CashMarket market, DateTime utc)
        {
            return market == CashMarket.NewYork
                ? SessionFilter.UtcToEt(utc)
                : DateTime.SpecifyKind(utc.AddHours(9), DateTimeKind.Unspecified); // Japón no tiene horario de verano
        }

        private static HashSet<DateTime> NewYorkHolidays(int year)
        {
            lock (Sync)
            {
                HashSet<DateTime> set;
                if (NyHolidays.TryGetValue(year, out set)) return set;
                DateTime memorial = new DateTime(year, 5, 31);
                while (memorial.DayOfWeek != DayOfWeek.Monday) memorial = memorial.AddDays(-1);
                set = new HashSet<DateTime>
                {
                    Nth(year, 1, DayOfWeek.Monday, 3),
                    Nth(year, 2, DayOfWeek.Monday, 3),
                    Easter(year).AddDays(-2),
                    memorial,
                    Observed(new DateTime(year, 7, 4)),
                    Nth(year, 9, DayOfWeek.Monday, 1),
                    Nth(year, 11, DayOfWeek.Thursday, 4),
                    Observed(new DateTime(year, 12, 25))
                };
                // Si el 1 de enero cae sábado, la bolsa no lo traslada al viernes.
                var newYear = new DateTime(year, 1, 1);
                if (newYear.DayOfWeek != DayOfWeek.Saturday) set.Add(Observed(newYear));
                if (year >= 2022) set.Add(Observed(new DateTime(year, 6, 19)));
                if (year == 2012) { set.Add(new DateTime(2012, 10, 29)); set.Add(new DateTime(2012, 10, 30)); }
                if (year == 2018) set.Add(new DateTime(2018, 12, 5));
                if (year == 2025) set.Add(new DateTime(2025, 1, 9));
                NyHolidays[year] = set;
                return set;
            }
        }

        private static DateTime Observed(DateTime d)
        {
            if (d.DayOfWeek == DayOfWeek.Saturday) return d.AddDays(-1);
            return d.DayOfWeek == DayOfWeek.Sunday ? d.AddDays(1) : d;
        }

        private static DateTime Nth(int year, int month, DayOfWeek day, int n)
        {
            var first = new DateTime(year, month, 1);
            return first.AddDays(((int)day - (int)first.DayOfWeek + 7) % 7 + 7 * (n - 1));
        }

        private static DateTime Easter(int y)
        {
            int a = y % 19, b = y / 100, c = y % 100;
            int h = (19 * a + b - b / 4 - (b - (b + 8) / 25 + 1) / 3 + 15) % 30;
            int l = (32 + 2 * (b % 4) + 2 * (c / 4) - h - c % 4) % 7;
            int m = (a + 11 * h + 22 * l) / 451;
            int k = h + l - 7 * m + 114;
            return new DateTime(y, k / 31, k % 31 + 1);
        }
    }
}
