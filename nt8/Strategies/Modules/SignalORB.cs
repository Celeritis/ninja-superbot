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
        /// <summary>RTH previas que promedia el ATR.</summary>
        public int AtrDays = 14;
        /// <summary>Ancho máximo del OR como fracción del ATR; 0 = sin máximo.</summary>
        public double OrwMaxAtr = 0.30;
        public double StopFactor = 0.5;
        /// <summary>Costo ida y vuelta máximo, en R.</summary>
        public double MaxCostR = 0.15;
        /// <summary>Costo ida y vuelta estimado por contrato. Solo filtra: el PnL usa los costos reales.</summary>
        public double CostRtUsd = 4.40;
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

    /// <summary>Cálculos de bracket en ticks (docs/02 §6: stop redondeado ↑, target ↓) y filtros del día sobre el OR.</summary>
    public static class OrbMath
    {
        private const double Eps = 1e-9;

        /// <summary>
        /// Stop en ticks: <c>StopFactor × ORw</c>, redondeado <b>hacia arriba</b> al tick. Sin mínimo ni tope: si el riesgo
        /// no cabe en el presupuesto, no se opera (docs/02 §7.2).
        /// </summary>
        public static int StopTicks(double orWidth, OrbParams p)
        {
            return (int)Math.Ceiling(p.StopFactor * orWidth / p.TickSize - Eps);
        }

        /// <summary>R en USD por contrato.</summary>
        public static double RiskUsd(int stopTicks, OrbParams p)
        {
            return stopTicks * p.TickSize * p.PointValue;
        }

        /// <summary>Pérdida posible con costos (docs/02 §7.2).</summary>
        public static double PossibleLossUsd(int stopTicks, OrbParams p)
        {
            return RiskUsd(stopTicks, p) + p.CostRtUsd;
        }

        /// <summary>Target en ticks: <c>floor(TargetR × stopTicks)</c> (redondeo hacia la entrada).</summary>
        public static int TargetTicks(int stopTicks, OrbParams p)
        {
            return (int)Math.Floor(p.TargetR * stopTicks + Eps);
        }

        /// <summary><c>ORw ≤ ORwMaxAtr × ATR</c>; con ORwMaxAtr = 0 no hay máximo (docs/02 §3).</summary>
        public static bool WidthOk(double orWidth, double atr, OrbParams p)
        {
            return p.OrwMaxAtr == 0 || orWidth <= p.OrwMaxAtr * atr + Eps;
        }

        /// <summary><c>CostRtUSD ≤ MaxCostR × R</c> (docs/02 §3).</summary>
        public static bool CostOk(int stopTicks, OrbParams p)
        {
            return p.CostRtUsd <= p.MaxCostR * RiskUsd(stopTicks, p) + Eps;
        }
    }

    /// <summary>Validación de parámetros (docs/02 §7.2): un valor inválido deja el día en CONFIG_INVALID.</summary>
    public static class ParamCheck
    {
        /// <summary>Límites de §9: en una cuenta sim o live no se admite nada más laxo.</summary>
        public const double MaxDailyLossUsd = 50;
        public const double MaxWeeklyLossUsd = 100;
        public const double MinEquityFloorUsd = 350;

        /// <param name="account">Cuenta sim o live (no backtest ni Playback): rigen además los topes de §9.</param>
        /// <returns>El primer error, o null.</returns>
        public static string Error(OrbParams p, double dailyLossUsd, double weeklyLossUsd, double equityFloorUsd, bool account)
        {
            if (p.AtrDays < 1) return "AtrDays debe ser ≥ 1.";
            if (!Finite(p.OrwMaxAtr) || p.OrwMaxAtr < 0) return "ORwMaxAtr debe ser ≥ 0 (0 = sin máximo).";
            if (!Positive(p.StopFactor)) return "StopFactor debe ser > 0.";
            if (!Positive(p.MaxCostR)) return "MaxCostR debe ser > 0.";
            if (!Positive(p.CostRtUsd)) return "CostRtUSD debe ser > 0.";
            if (!Positive(p.TargetR)) return "TargetR debe ser > 0.";
            if (!Positive(p.BeAtR)) return "BEatR debe ser > 0.";
            if (!Positive(p.TickSize) || !Positive(p.PointValue)) return "Tick o valor del punto inválido.";
            if (!Positive(dailyLossUsd)) return "DailyLossUSD debe ser > 0.";
            if (!Positive(weeklyLossUsd)) return "WeeklyLossUSD debe ser > 0.";
            if (!Positive(equityFloorUsd)) return "EquityFloorUSD debe ser > 0.";
            if (!account) return null;
            if (dailyLossUsd > MaxDailyLossUsd) return "DailyLossUSD mayor a 50 no se permite en sim/vivo.";
            if (weeklyLossUsd > MaxWeeklyLossUsd) return "WeeklyLossUSD mayor a 100 no se permite en sim/vivo.";
            if (equityFloorUsd < MinEquityFloorUsd) return "EquityFloorUSD menor a 350 no se permite en sim/vivo.";
            return null;
        }

        private static bool Finite(double x) { return !double.IsNaN(x) && !double.IsInfinity(x); }
        private static bool Positive(double x) { return Finite(x) && x > 0; }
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
