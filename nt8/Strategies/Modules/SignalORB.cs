using System;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Opening Range (docs/02 §2): velas 5m con cierre ET en (09:30, 09:30 + ORMinutes]. Con ORMinutes = 15 son las
    /// velas que cierran 09:35, 09:40 y 09:45. Solo velas cerradas (sin look-ahead).
    /// </summary>
    public sealed class OpeningRange
    {
        private readonly int _expectedBars;
        private int _count;
        private double _high = double.MinValue;
        private double _low = double.MaxValue;
        private DateTime _lastCloseEt = DateTime.MinValue;

        /// <param name="orMinutes">ORMinutes (§9), múltiplo de 5 y &gt; 0.</param>
        public OpeningRange(int orMinutes)
        {
            if (orMinutes <= 0 || orMinutes % 5 != 0)
                throw new ArgumentOutOfRangeException("orMinutes", "ORMinutes debe ser múltiplo de 5 y > 0.");
            _expectedBars = orMinutes / 5;
        }

        public int ExpectedBars { get { return _expectedBars; } }
        public int Count { get { return _count; } }
        public bool IsComplete { get { return _count == _expectedBars; } }
        public double High { get { return _high; } }
        public double Low { get { return _low; } }
        public double Mid { get { return (_high + _low) / 2.0; } }
        public double Width { get { return _high - _low; } }

        /// <summary>Agrega una vela del OR (el llamador ya verificó con <see cref="SessionFilter.IsOpeningRangeBar"/>).</summary>
        public void Add(DateTime closeEt, double high, double low)
        {
            if (closeEt <= _lastCloseEt || high < low || _count >= _expectedBars) return;
            _lastCloseEt = closeEt;
            _count++;
            if (high > _high) _high = high;
            if (low < _low) _low = low;
        }
    }

    /// <summary>Parámetros de la estrategia de docs/02 §9 que usa la señal y la gestión.</summary>
    public sealed class OrbParams
    {
        public int OrMinutes = 15;
        public double OrwMin = 4;
        public double OrwMax = 14;
        public double StopFactor = 0.5;
        public double StopMin = 3;
        public double StopMax = 6;
        public double TargetR = 1.8;
        public double BeAtR = 1.0;
        public int TimeStopMin = 60;
        public TimeSpan LastEntryEt = new TimeSpan(11, 0, 0);
        public TimeSpan FlatEt = new TimeSpan(15, 50, 0);
        public int MaxTradesDay = 2;
        public double TickSize = 0.25;
        /// <summary>USD por punto (MES = 5).</summary>
        public double PointValue = 5.0;
    }

    /// <summary>Cálculos de bracket en ticks (docs/02 §6, redondeo aprobado 21/12: stop ↑, target ↓).</summary>
    public static class OrbMath
    {
        private const double Eps = 1e-9;

        /// <summary>
        /// Stop en ticks: <c>clamp(StopFactor × ORw, StopMin, StopMax)</c>, redondeado <b>hacia arriba</b> al tick y
        /// vuelto a acotar a StopMax (el riesgo nunca supera StopMax).
        /// </summary>
        public static int StopTicks(double orWidth, OrbParams p)
        {
            double raw = p.StopFactor * orWidth;
            if (raw < p.StopMin) raw = p.StopMin;
            if (raw > p.StopMax) raw = p.StopMax;
            int ticks = (int)Math.Ceiling(raw / p.TickSize - Eps);
            int maxTicks = (int)Math.Floor(p.StopMax / p.TickSize + Eps);
            if (ticks > maxTicks) ticks = maxTicks;
            return ticks;
        }

        /// <summary>Target en ticks: <c>floor(TargetR × stopTicks)</c> (redondeo hacia la entrada).</summary>
        public static int TargetTicks(int stopTicks, OrbParams p)
        {
            return (int)Math.Floor(p.TargetR * stopTicks + Eps);
        }

        /// <summary>ORw dentro de [ORwMin, ORwMax], ambos incluidos (docs/02 §3).</summary>
        public static bool WidthOk(double orWidth, OrbParams p)
        {
            return orWidth >= p.OrwMin - Eps && orWidth <= p.OrwMax + Eps;
        }
    }

    /// <summary>Datos de una vela 5m candidata a señal, ya medidos por el motor.</summary>
    public sealed class SignalContext
    {
        public double Close;
        public double Orh;
        public double Orl;
        public double Vwap;
        public double VwapSlope;
        /// <summary>Espacio al próximo nivel en la dirección de la señal, en puntos (+∞ si no hay nivel).</summary>
        public double RoomPts;
        public double StopPts;
        public bool InEntryWindow;
        public bool MaxTradesReached;
        public bool DirectionDone;
        public bool InNewsBlock;
    }

    /// <summary>Regla de entrada CloseConfirm (docs/02 §5) y orden de rechazo aprobado (diseño F1a).</summary>
    public static class SignalOrb
    {
        /// <summary>
        /// Dirección candidata: Long si el cierre supera ORH, Short si queda bajo ORL; null si cierra dentro del OR.
        /// Solo las candidatas se registran en <c>signals</c>.
        /// </summary>
        public static Direction? Candidate(double close, double orh, double orl)
        {
            if (close > orh) return Direction.Long;
            if (close < orl) return Direction.Short;
            return null;
        }

        /// <summary>
        /// Primer filtro que falla, en este orden: OUTSIDE_WINDOW, MAX_TRADES, DIRECTION_DONE, NEWS_BLOCK, VWAP_SIDE,
        /// VWAP_SLOPE, ROOM. Null = señal tomada. Espacio ≥ 1R con R = StopPts.
        /// </summary>
        public static RejectReason? Evaluate(Direction dir, SignalContext c)
        {
            if (!c.InEntryWindow) return RejectReason.OutsideWindow;
            if (c.MaxTradesReached) return RejectReason.MaxTrades;
            if (c.DirectionDone) return RejectReason.DirectionDone;
            if (c.InNewsBlock) return RejectReason.NewsBlock;
            if (dir == Direction.Long)
            {
                if (!(c.Close > c.Vwap)) return RejectReason.VwapSide;
                if (!(c.VwapSlope >= 0)) return RejectReason.VwapSlope;
            }
            else
            {
                if (!(c.Close < c.Vwap)) return RejectReason.VwapSide;
                if (!(c.VwapSlope <= 0)) return RejectReason.VwapSlope;
            }
            if (!(c.RoomPts >= c.StopPts)) return RejectReason.Room;
            return null;
        }
    }
}
