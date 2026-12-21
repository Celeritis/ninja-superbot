using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Niveles de referencia del día (docs/02 §1). Precios en puntos MES.</summary>
    public sealed class Levels
    {
        public Levels(double pdh, double pdl, double pdc, double onh, double onl)
        {
            Pdh = pdh; Pdl = pdl; Pdc = pdc; Onh = onh; Onl = onl;
        }

        /// <summary>Máximo de la RTH previa (09:30–16:00 ET).</summary>
        public double Pdh { get; private set; }
        /// <summary>Mínimo de la RTH previa.</summary>
        public double Pdl { get; private set; }
        /// <summary>Cierre de la RTH previa (último cierre 1m hasta 16:00 ET; en días de cierre temprano, el de ese día).</summary>
        public double Pdc { get; private set; }
        /// <summary>Máximo overnight (18:00 ET previa – 09:30 ET).</summary>
        public double Onh { get; private set; }
        /// <summary>Mínimo overnight.</summary>
        public double Onl { get; private set; }

        /// <summary>
        /// Distancia en puntos desde <paramref name="referencePx"/> al nivel más cercano (PDH/PDL/ONH/ONL) estrictamente
        /// en la dirección del trade (arriba para Long, abajo para Short). Sin nivel en esa dirección ⇒ +∞.
        /// </summary>
        public double RoomPts(Direction direction, double referencePx)
        {
            double best = double.PositiveInfinity;
            double[] all = { Pdh, Pdl, Onh, Onl };
            for (int i = 0; i < all.Length; i++)
            {
                double d = direction == Direction.Long ? all[i] - referencePx : referencePx - all[i];
                if (d > 0 && d < best) best = d;
            }
            return best;
        }
    }

    /// <summary>
    /// Calcula PDH/PDL/PDC y ONH/ONL a partir de velas 1m cerradas, todas en ET y selladas al <b>cierre</b> (NT8).
    /// RTH de un día D = velas con cierre en (09:30, 16:00] de D. Overnight de D = velas con cierre en
    /// (18:00 del día RTH previo con datos, 09:30 de D]: el lunes toma desde el domingo 18:00 sin cambios de código.
    /// La vela 16:00–17:00 (post-cierre ETH) y el mantenimiento 17:00–18:00 no cuentan para ningún nivel.
    /// </summary>
    public sealed class PreMarketLevels
    {
        public static readonly TimeSpan RthOpenEt = new TimeSpan(9, 30, 0);
        public static readonly TimeSpan RthCloseEt = new TimeSpan(16, 0, 0);
        public static readonly TimeSpan OvernightStartEt = new TimeSpan(18, 0, 0);

        /// <summary>Días calendario de velas fuera de RTH que se conservan.</summary>
        public const int KeepDays = 6;

        private sealed class RthDay
        {
            public double High = double.MinValue;
            public double Low = double.MaxValue;
            public double LastClose;
        }

        private struct EthBar
        {
            public DateTime CloseEt;
            public double High;
            public double Low;
        }

        private readonly SortedDictionary<DateTime, RthDay> _rth = new SortedDictionary<DateTime, RthDay>();
        private readonly List<EthBar> _eth = new List<EthBar>();
        private DateTime _lastCloseEt = DateTime.MinValue;

        /// <summary>Agrega una vela 1m cerrada (hora ET de cierre). Velas fuera de orden o repetidas se ignoran.</summary>
        public void AddBar1m(DateTime closeEt, double high, double low, double close)
        {
            if (closeEt <= _lastCloseEt || high < low) return;
            _lastCloseEt = closeEt;

            TimeSpan t = closeEt.TimeOfDay;
            if (t > RthOpenEt && t <= RthCloseEt)
            {
                RthDay day;
                if (!_rth.TryGetValue(closeEt.Date, out day))
                {
                    day = new RthDay();
                    _rth[closeEt.Date] = day;
                }
                if (high > day.High) day.High = high;
                if (low < day.Low) day.Low = low;
                day.LastClose = close;
            }
            else
            {
                _eth.Add(new EthBar { CloseEt = closeEt, High = high, Low = low });
            }
            Prune(closeEt);
        }

        /// <summary>
        /// Niveles para el día de sesión ET <paramref name="sessionDateEt"/>. False si no hay RTH previa
        /// o no hay ninguna vela overnight: sin niveles no se puede verificar el filtro de espacio.
        /// </summary>
        public bool TryGetLevels(DateTime sessionDateEt, out Levels levels, out string error)
        {
            levels = null;
            DateTime d = sessionDateEt.Date;

            RthDay prev = null;
            DateTime prevDate = DateTime.MinValue;
            foreach (KeyValuePair<DateTime, RthDay> kv in _rth)
            {
                if (kv.Key >= d) break;
                prev = kv.Value;
                prevDate = kv.Key;
            }
            if (prev == null)
            {
                error = "Sin RTH previa para PDH/PDL/PDC.";
                return false;
            }

            DateTime onStart = prevDate + OvernightStartEt;
            DateTime onEnd = d + RthOpenEt;
            double onh = double.MinValue, onl = double.MaxValue;
            for (int i = 0; i < _eth.Count; i++)
            {
                EthBar b = _eth[i];
                if (b.CloseEt > onStart && b.CloseEt <= onEnd)
                {
                    if (b.High > onh) onh = b.High;
                    if (b.Low < onl) onl = b.Low;
                }
            }
            if (onh == double.MinValue)
            {
                error = "Sin velas overnight (18:00–09:30 ET).";
                return false;
            }

            levels = new Levels(prev.High, prev.Low, prev.LastClose, onh, onl);
            error = null;
            return true;
        }

        private void Prune(DateTime nowEt)
        {
            DateTime limit = nowEt.Date.AddDays(-KeepDays);
            int remove = 0;
            while (remove < _eth.Count && _eth[remove].CloseEt < limit) remove++;
            if (remove > 0) _eth.RemoveRange(0, remove);

            var old = new List<DateTime>();
            foreach (DateTime k in _rth.Keys)
            {
                if (k < limit) old.Add(k);
                else break;
            }
            for (int i = 0; i < old.Count; i++) _rth.Remove(old[i]);
        }
    }
}
