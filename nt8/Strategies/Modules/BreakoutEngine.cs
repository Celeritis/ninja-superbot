using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Orden de compra stop que tiene que estar activa. Distancias medidas desde el precio de entrada.</summary>
    public struct BreakoutOrder
    {
        public bool Active;
        public double Level;
        public double StopDistance;
        public double TargetDistance;
    }

    /// <summary>
    /// Parte 1 de la cartera (plan de prueba 1, configuración 2): compra la ruptura del máximo de 25 horas tras una caída.
    /// Puro: recibe velas de 1 minuto cerradas, arma las de 1 hora en UTC y devuelve la orden vigente.
    /// La apertura de la hora se conoce al cerrar su primer minuto: la orden rige desde el minuto siguiente.
    /// </summary>
    public sealed class BreakoutEngine
    {
        public const int LevelBars = 25;
        public const int ValidBars = 35;
        public const int SignalBars = 56; // 50 + 6 aperturas previas
        public const int StopAtrBars = 190;
        public const int TargetAtrBars = 285;
        public const double AtrMultiple = 3.0;

        private readonly List<double> _open = new List<double>();
        private readonly List<double> _high = new List<double>();
        private readonly List<double> _range = new List<double>();
        private long _hour = -1;
        private double _o, _h, _l, _c, _previousClose;
        private int _placed;
        private BreakoutOrder _order;
        private bool _busy; // hubo posición hasta este minuto o dentro de él

        /// <summary>Velas de 1 hora cerradas.</summary>
        public int ClosedBars { get { return _open.Count; } }

        /// <param name="endUtc">Hora de cierre de la vela de 1 minuto, en UTC (NT8 fecha las velas por su cierre).</param>
        /// <param name="inPosition">Hay posición abierta al cerrar este minuto.</param>
        public BreakoutOrder OnMinute(DateTime endUtc, double open, double high, double low, double close, bool inPosition)
        {
            if (endUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("Se esperaba una hora UTC.", "endUtc");
            long hour = endUtc.AddMinutes(-1).Ticks / TimeSpan.TicksPerHour;
            bool newHour = hour != _hour;
            if (newHour)
            {
                if (_hour >= 0) CloseHour();
                _hour = hour;
                _o = open;
                _h = high;
                _l = low;
            }
            else
            {
                _h = Math.Max(_h, high);
                _l = Math.Min(_l, low);
            }
            _c = close;

            // Con posición no hay órdenes; tras cerrar, la primera señal posible es la de la hora siguiente.
            // Si se cerró en el primer minuto de una hora, esa hora tampoco se evalúa.
            if (inPosition || _busy) _order = new BreakoutOrder();
            else if (newHour) Evaluate();
            _busy = inPosition;

            // El último minuto de la hora vence la orden a tiempo, sin esperar al primero de la siguiente.
            if (_order.Active && endUtc.Minute == 0 && _open.Count + 1 >= _placed + ValidBars) _order = new BreakoutOrder();
            return _order;
        }

        /// <summary>La orden se ejecutó: deja de estar vigente aunque la posición se cierre en el mismo minuto.</summary>
        public void OnFilled()
        {
            _order = new BreakoutOrder();
            _busy = true;
        }

        private void CloseHour()
        {
            double previous = _open.Count == 0 ? _o : _previousClose;
            _range.Add(Math.Max(_h, previous) - Math.Min(_l, previous));
            _open.Add(_o);
            _high.Add(_h);
            _previousClose = _c;
        }

        private void Evaluate()
        {
            int bar = _open.Count; // índice de la hora en curso
            if (bar < TargetAtrBars)
            {
                _order = new BreakoutOrder();
                return;
            }
            if (_order.Active && bar >= _placed + ValidBars) _order = new BreakoutOrder();

            double lowestOpen = double.MaxValue;
            for (int i = bar - SignalBars; i < bar; i++) lowestOpen = Math.Min(lowestOpen, _open[i]);
            if (!(_o < lowestOpen)) return;

            double level = double.MinValue;
            for (int i = bar - LevelBars; i < bar; i++) level = Math.Max(level, _high[i]);
            _placed = bar;
            _order = new BreakoutOrder
            {
                Active = true,
                Level = level,
                StopDistance = AtrMultiple * Mean(_range, StopAtrBars),
                TargetDistance = AtrMultiple * Mean(_range, TargetAtrBars)
            };
        }

        private static double Mean(List<double> values, int n)
        {
            double sum = 0;
            for (int i = values.Count - n; i < values.Count; i++) sum += values[i];
            return sum / n;
        }
    }
}
