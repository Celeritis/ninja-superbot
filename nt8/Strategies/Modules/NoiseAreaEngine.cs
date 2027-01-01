using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Parte 2 de la cartera (plan de prueba 2, variante A): opera cuando el precio sale de su rango normal del día.
    /// Puro: recibe velas de 1 minuto cerradas y devuelve la posición deseada (1 comprado, -1 vendido, 0 fuera).
    /// Revisa cada media hora de 10:00 a 15:30 ET y cierra a las 16:00 ET.
    /// </summary>
    public sealed class NoiseAreaEngine
    {
        public const int SessionMinutes = 390;
        public const int EarlyMinutes = 210;
        public const int CheckEvery = 30;
        public const int Checks = 12;
        public const int SigmaDays = 14;
        public const int MinimumBars = 350;
        public const int MaxLagMinutes = 5;

        private readonly Queue<double>[] _moves = new Queue<double>[Checks];
        private readonly double[] _sigma = new double[Checks];
        private readonly double[] _close = new double[SessionMinutes];
        private DateTime _day = DateTime.MinValue;
        private DateTime _lastSession = DateTime.MinValue;
        private bool _session;
        private bool _early;
        private bool _sigmaReady;
        private double _open;
        private double _previousClose = double.NaN;
        private int _bars;
        private int _nextCheck;
        private int _position;

        public NoiseAreaEngine()
        {
            for (int i = 0; i < Checks; i++) _moves[i] = new Queue<double>();
        }

        /// <summary>Posición deseada desde la apertura del minuto siguiente.</summary>
        public int Position { get { return _position; } }

        /// <param name="endEt">Hora de cierre de la vela de 1 minuto, en ET.</param>
        public int OnMinute(DateTime endEt, double open, double close)
        {
            DateTime start = endEt.AddMinutes(-1);
            if (start.Date != _day) StartDay(start.Date);
            int minute = (int)(start.TimeOfDay - SessionFilter.RthOpenEt).TotalMinutes;
            if (!_session || minute < 0) return _position;
            if (minute >= SessionMinutes) return _position = 0;

            _close[minute] = close;
            _bars++;
            if (double.IsNaN(_open) && minute <= MaxLagMinutes) _open = open;

            int end = minute + 1;
            while (_nextCheck < Checks && end >= (_nextCheck + 1) * CheckEvery)
            {
                int check = _nextCheck++;
                int at = (check + 1) * CheckEvery;
                if (end - at <= MaxLagMinutes) Check(check, PriceAt(at));
            }
            if (end >= SessionMinutes) _position = 0;
            return _position;
        }

        private void Check(int check, double price)
        {
            if (_early || !_sigmaReady || double.IsNaN(_open) || double.IsNaN(_previousClose) || double.IsNaN(price)) return;
            double upper = Math.Max(_open, _previousClose) * (1 + _sigma[check]);
            double lower = Math.Min(_open, _previousClose) * (1 - _sigma[check]);
            if (_position > 0 && price < upper || _position < 0 && price > lower) _position = 0;
            if (_position == 0 && price > upper) _position = 1;
            else if (_position == 0 && price < lower) _position = -1;
        }

        private void StartDay(DateTime date)
        {
            FinishDay();
            // Una rueda sin ninguna vela deja sin cierre previo a la siguiente.
            if (_lastSession != DateTime.MinValue)
                for (DateTime d = _lastSession.AddDays(1); d < date; d = d.AddDays(1))
                    if (MarketCalendar.IsSession(CashMarket.NewYork, d)) _previousClose = double.NaN;
            _day = date;
            _session = MarketCalendar.IsSession(CashMarket.NewYork, date);
            _early = MarketCalendar.IsEarlyClose(date);
            _position = 0;
            if (!_session) return;
            _lastSession = date;
            for (int i = 0; i < SessionMinutes; i++) _close[i] = double.NaN;
            _open = double.NaN;
            _bars = 0;
            _nextCheck = 0;
            _sigmaReady = true;
            for (int i = 0; i < Checks; i++)
            {
                double sum = 0;
                foreach (double move in _moves[i]) sum += move;
                _sigma[i] = sum / SigmaDays;
                if (_moves[i].Count < SigmaDays) _sigmaReady = false;
            }
        }

        private void FinishDay()
        {
            if (!_session) return;
            _previousClose = PriceAt(_early ? EarlyMinutes : SessionMinutes);
            if (_early || _bars < MinimumBars || double.IsNaN(_open)) return;
            for (int i = 0; i < Checks; i++)
            {
                double price = PriceAt((i + 1) * CheckEvery);
                if (double.IsNaN(price)) continue;
                _moves[i].Enqueue(Math.Abs(price / _open - 1));
                if (_moves[i].Count > SigmaDays) _moves[i].Dequeue();
            }
        }

        /// <summary>Último cierre anterior al minuto pedido, con hasta 5 minutos de atraso.</summary>
        private double PriceAt(int minute)
        {
            for (int i = minute - 1; i >= Math.Max(minute - MaxLagMinutes, 0); i--)
                if (!double.IsNaN(_close[i])) return _close[i];
            return double.NaN;
        }
    }
}
