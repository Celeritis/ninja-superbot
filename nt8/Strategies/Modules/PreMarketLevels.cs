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
    /// Con las mismas RTH calcula el ATR diario.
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
            public DateTime LastCloseEt;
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
        private readonly int _atrDays;
        private readonly int _keepRthDays;

        /// <param name="atrDays">RTH que promedia el ATR (AtrDays, docs/02 §9).</param>
        public PreMarketLevels(int atrDays = 14)
        {
            if (atrDays < 1) throw new ArgumentOutOfRangeException("atrDays", "AtrDays debe ser ≥ 1.");
            _atrDays = atrDays;
            _keepRthDays = AtrWindowDays(atrDays);
        }

        /// <summary>
        /// Días corridos en los que tienen que caber las AtrDays + 1 RTH previas, con lugar para 2 feriados (más uno cada 20
        /// ruedas). Un histórico con huecos mayores no alcanza las RTH y el día no se opera.
        /// </summary>
        public static int AtrWindowDays(int atrDays)
        {
            int weekdays = atrDays + 1 + 2 + atrDays / 20;
            return (weekdays - 1) / 5 * 7 + (weekdays - 1) % 5 + 1 + 2;
        }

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
                day.LastCloseEt = closeEt;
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
                if (kv.Key < d.AddDays(-KeepDays)) continue; // sirve para el ATR, no como RTH previa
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

        /// <summary>
        /// ATR diario (docs/02 §1): media simple del rango verdadero de las AtrDays RTH anteriores a
        /// <paramref name="sessionDateEt"/>, nunca la de hoy. False si no están las AtrDays + 1 RTH (la primera solo aporta
        /// su cierre).
        /// </summary>
        public bool TryGetAtr(DateTime sessionDateEt, out double atr, out string error)
        {
            atr = 0;
            DateTime d = sessionDateEt.Date;
            var days = new List<RthDay>();
            foreach (KeyValuePair<DateTime, RthDay> kv in _rth)
            {
                if (kv.Key >= d) break;
                if (kv.Key >= d.AddDays(-_keepRthDays)) days.Add(kv.Value);
            }
            if (days.Count < _atrDays + 1)
            {
                error = "ATR(" + _atrDays + "): " + days.Count + " RTH previas de " + (_atrDays + 1) + ".";
                return false;
            }
            double sum = 0;
            for (int i = days.Count - _atrDays; i < days.Count; i++)
            {
                double prevClose = days[i - 1].LastClose;
                sum += Math.Max(days[i].High, prevClose) - Math.Min(days[i].Low, prevClose);
            }
            atr = sum / _atrDays;
            if (!(atr > 0) || double.IsInfinity(atr))
            {
                error = "ATR(" + _atrDays + ") inválido.";
                return false;
            }
            error = null;
            return true;
        }

        /// <summary>
        /// Suma las RTH anteriores a <paramref name="beforeDateEt"/> de otro cálculo. Tras un corte los niveles se rearman con
        /// las velas de pocos días y el ATR necesita más; las RTH desde la fecha del corte salen solo de las recuperadas.
        /// </summary>
        public void MergeRthBefore(PreMarketLevels other, DateTime beforeDateEt)
        {
            if (other == null) throw new ArgumentNullException("other");
            foreach (KeyValuePair<DateTime, RthDay> kv in other._rth)
            {
                if (kv.Key >= beforeDateEt.Date) break;
                RthDay src = kv.Value, day;
                if (!_rth.TryGetValue(kv.Key, out day))
                {
                    day = new RthDay();
                    _rth[kv.Key] = day;
                }
                if (src.High > day.High) day.High = src.High;
                if (src.Low < day.Low) day.Low = src.Low;
                if (src.LastCloseEt > day.LastCloseEt)
                {
                    day.LastClose = src.LastClose;
                    day.LastCloseEt = src.LastCloseEt;
                }
            }
        }

        private void Prune(DateTime nowEt)
        {
            DateTime limit = nowEt.Date.AddDays(-KeepDays);
            int remove = 0;
            while (remove < _eth.Count && _eth[remove].CloseEt < limit) remove++;
            if (remove > 0) _eth.RemoveRange(0, remove);

            DateTime rthLimit = nowEt.Date.AddDays(-_keepRthDays);
            var old = new List<DateTime>();
            foreach (DateTime k in _rth.Keys)
            {
                if (k < rthLimit) old.Add(k);
                else break;
            }
            for (int i = 0; i < old.Count; i++) _rth.Remove(old[i]);
        }
    }
}
