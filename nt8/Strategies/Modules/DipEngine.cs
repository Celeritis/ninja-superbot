using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Parte 3 de la cartera (plan de prueba 3): compra un índice en alza que cae fuerte en pocos días.
    /// Puro: arma la vela de la rueda al contado con minutos cerrados y decide al cierre de la bolsa.
    /// </summary>
    public sealed class DipEngine
    {
        public const int TrendDays = 200;
        public const int ExitDays = 5;
        public const int AtrDays = 14;
        public const int MaxHoldDays = 10;
        public const double RsiLevel = 5.0;
        public const double AtrMultiple = 3.0;

        private readonly CashMarket _market;
        private readonly List<double> _close = new List<double>();
        private readonly List<double> _range = new List<double>();
        private DateTime _day = DateTime.MinValue;
        private bool _building;
        private double _h, _l, _c;
        private double _gain, _loss;
        private double _stop;
        private int _entry = -1;

        public DipEngine(CashMarket market)
        {
            _market = market;
        }

        public bool Long { get { return _entry >= 0; } }

        /// <summary>Ruedas cerradas.</summary>
        public int Days { get { return _close.Count; } }

        /// <param name="endUtc">Hora de cierre de la vela de 1 minuto, en UTC.</param>
        /// <returns>true si la posición deseada es comprada.</returns>
        public bool OnMinute(DateTime endUtc, double high, double low, double close)
        {
            DateTime start = MarketCalendar.ToLocal(_market, endUtc.AddMinutes(-1));
            // Faltó el último minuto de la rueda: se cierra con lo que hay, en cuanto llega una vela posterior.
            if (_building && (start.Date != _day || start.TimeOfDay >= MarketCalendar.Close(_market, _day))) CloseDay();

            TimeSpan t = start.TimeOfDay;
            if (!MarketCalendar.IsSession(_market, start) || t < MarketCalendar.Open(_market)) return Long;
            TimeSpan end = MarketCalendar.Close(_market, start);
            if (t >= end) return Long;

            if (!_building)
            {
                _building = true;
                _day = start.Date;
                _h = high;
                _l = low;
            }
            else
            {
                _h = Math.Max(_h, high);
                _l = Math.Min(_l, low);
            }
            _c = close;
            if (t.Add(TimeSpan.FromMinutes(1)) >= end) CloseDay();
            return Long;
        }

        private void CloseDay()
        {
            _building = false;
            OnDay(_h, _l, _c);
        }

        /// <summary>Procesa una rueda completa.</summary>
        public bool OnDay(double high, double low, double close)
        {
            int i = _close.Count;
            double previous = i == 0 ? double.NaN : _close[i - 1];
            _range.Add(i == 0 ? high - low : Math.Max(high, previous) - Math.Min(low, previous));
            _close.Add(close);
            double rsi = UpdateRsi(i, close - previous);

            if (_entry >= 0)
            {
                if (close > Mean(_close, ExitDays) || close <= _stop || i - _entry == MaxHoldDays) _entry = -1;
            }
            else if (i >= TrendDays - 1 && close > Mean(_close, TrendDays) && rsi < RsiLevel)
            {
                _entry = i;
                _stop = close - AtrMultiple * Mean(_range, AtrDays);
            }
            return Long;
        }

        /// <summary>RSI de Wilder de 2 ruedas; semilla = media de los dos primeros cambios.</summary>
        private double UpdateRsi(int i, double change)
        {
            if (i == 0) return double.NaN;
            double up = Math.Max(change, 0), down = Math.Max(-change, 0);
            _gain = i == 1 ? up : (_gain + up) / 2;
            _loss = i == 1 ? down : (_loss + down) / 2;
            if (i == 1) return double.NaN;
            return _gain + _loss == 0 ? 50 : 100 * _gain / (_gain + _loss);
        }

        private static double Mean(List<double> values, int n)
        {
            double sum = 0;
            for (int i = values.Count - n; i < values.Count; i++) sum += values[i];
            return sum / n;
        }
    }
}
