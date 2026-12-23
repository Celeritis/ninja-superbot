// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §7.1, "Recuperación de velas, sin look-ahead".
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Vela cerrada, sellada al cierre en ET.</summary>
    public struct EtBar
    {
        public DateTime CloseEt;
        public double Open;
        public double High;
        public double Low;
        public double Close;
        public long Volume;

        public EtBar(DateTime closeEt, double open, double high, double low, double close, long volume)
        {
            CloseEt = closeEt;
            Open = open;
            High = high;
            Low = low;
            Close = close;
            Volume = volume;
        }
    }

    public sealed class BarRecoveryResult
    {
        internal BarRecoveryResult(List<EtBar> bars, string missing)
        {
            Bars = bars;
            Missing = missing;
        }

        /// <summary>Velas 1m cerradas, ordenadas y sin repetidos.</summary>
        public IList<EtBar> Bars { get; private set; }
        /// <summary>Se puede volver a OK por el lado de las velas.</summary>
        public bool Complete { get { return Missing == null; } }
        /// <summary>Qué falta (para el log), o null.</summary>
        public string Missing { get; private set; }
    }

    /// <summary>Valida las velas 1m que el proveedor devuelve tras un corte y arma las de 5m con ellas.</summary>
    public static class BarRecovery
    {
        /// <summary>De noche, un tramo cortado con al menos estos minutos de mercado tiene que traer alguna vela.</summary>
        public const int NightMinutesNeedingBar = 5;

        /// <param name="requested">Respuesta del proveedor, en cualquier orden.</param>
        /// <param name="requestEt">Hora ET del pedido: no se usa ninguna vela que cierre después.</param>
        /// <param name="cutStartEt">Inicio del corte (ET).</param>
        /// <param name="cutEndEt">Vuelta del enlace (ET).</param>
        /// <param name="isTradingMinute">
        /// La vela 1m que cierra a esa hora ET pertenece a una sesión abierta (calendario de la plantilla ETH: excluye
        /// mantenimiento, fines de semana, feriados y cierres tempranos).
        /// </param>
        public static BarRecoveryResult Check(IEnumerable<EtBar> requested, DateTime requestEt, DateTime cutStartEt,
                                              DateTime cutEndEt, Func<DateTime, bool> isTradingMinute)
        {
            if (requested == null) throw new ArgumentNullException("requested");
            if (isTradingMinute == null) throw new ArgumentNullException("isTradingMinute");
            if (cutEndEt < cutStartEt) throw new ArgumentException("cutEndEt anterior a cutStartEt.", "cutEndEt");

            SortedDictionary<DateTime, EtBar> byClose = Closed(requested, requestEt);
            var bars = new List<EtBar>(byClose.Values);

            DateTime day = requestEt.Date;
            DateTime lastClosed = FloorMinute(requestEt);
            DateTime rthOpen = day + SessionFilter.RthOpenEt;

            // RTH: ningún minuto puede faltar.
            for (DateTime t = rthOpen.AddMinutes(1); t <= lastClosed && t.TimeOfDay <= PreMarketLevels.RthCloseEt; t = t.AddMinutes(1))
            {
                if (isTradingMinute(t) && !byClose.ContainsKey(t))
                    return new BarRecoveryResult(bars, "Falta la vela de " + t.ToString("HH:mm") + " ET.");
            }

            // Tramo cortado: cada minuto RTH (también de un día anterior, por PDH/PDL) y, en cada tramo nocturno de 5 min o
            // más de mercado abierto, al menos una vela. De noche un minuto sin operaciones no tiene vela.
            DateTime end = cutEndEt < lastClosed ? cutEndEt : lastClosed;
            int night = 0;
            bool any = false;
            for (DateTime t = FloorMinute(cutStartEt).AddMinutes(1); t <= end; t = t.AddMinutes(1))
            {
                bool trading = isTradingMinute(t);
                bool has = byClose.ContainsKey(t);
                bool rth = t.TimeOfDay > SessionFilter.RthOpenEt && t.TimeOfDay <= PreMarketLevels.RthCloseEt;
                if (trading && !rth)
                {
                    night++;
                    any |= has;
                    continue;
                }
                if (trading && !has)
                    return new BarRecoveryResult(bars, "Falta la vela de " + t.ToString("yyyy-MM-dd HH:mm") + " ET.");
                if (night >= NightMinutesNeedingBar && !any) return NightMissing(bars, night);
                night = 0;
                any = false;
            }
            if (night >= NightMinutesNeedingBar && !any) return NightMissing(bars, night);

            return new BarRecoveryResult(bars, null);
        }

        /// <summary>Velas válidas ya cerradas a la hora del pedido, por cierre: sin la que está en formación ni repetidas.</summary>
        public static SortedDictionary<DateTime, EtBar> Closed(IEnumerable<EtBar> requested, DateTime requestEt)
        {
            var byClose = new SortedDictionary<DateTime, EtBar>();
            foreach (EtBar b in requested)
            {
                if (b.CloseEt > requestEt || !IsValid(b)) continue; // minuto en formación o vela rota
                byClose[b.CloseEt] = b;
            }
            return byClose;
        }

        /// <summary>
        /// Arma la vela 5m que cierra a <paramref name="closeEt"/> con sus 5 velas 1m. False si falta alguna: esa vela no
        /// genera señal ni entra al OR.
        /// </summary>
        public static bool TryBuild5m(IEnumerable<EtBar> bars1m, DateTime closeEt, out EtBar bar5m)
        {
            if (bars1m == null) throw new ArgumentNullException("bars1m");
            bar5m = default(EtBar);
            var found = new EtBar[5];
            var has = new bool[5];
            foreach (EtBar b in bars1m)
            {
                double back = (closeEt - b.CloseEt).TotalMinutes;
                if (back < 0 || back > 4 || back != Math.Floor(back)) continue;
                found[4 - (int)back] = b;
                has[4 - (int)back] = true;
            }
            double high = double.MinValue, low = double.MaxValue;
            long volume = 0;
            for (int i = 0; i < 5; i++)
            {
                if (!has[i]) return false;
                if (found[i].High > high) high = found[i].High;
                if (found[i].Low < low) low = found[i].Low;
                volume += found[i].Volume;
            }
            bar5m = new EtBar(closeEt, found[0].Open, high, low, found[4].Close, volume);
            return true;
        }

        private static BarRecoveryResult NightMissing(List<EtBar> bars, int minutes)
        {
            return new BarRecoveryResult(bars, "Sin velas en un tramo nocturno del corte (" + minutes + " min de mercado).");
        }

        private static DateTime FloorMinute(DateTime t)
        {
            return new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute, t.Kind);
        }

        private static bool IsValid(EtBar b)
        {
            return b.Volume >= 0 && b.Low > 0 && b.High >= b.Low && b.Open >= b.Low && b.Open <= b.High &&
                   b.Close >= b.Low && b.Close <= b.High && !double.IsInfinity(b.High);
        }
    }
}
