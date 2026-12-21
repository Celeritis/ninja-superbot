using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// VWAP propio anclado a 09:30 ET sobre velas de 1 min (docs/02 §4): Σ(TP·V)/ΣV con TP = (H+L+C)/3.
    /// Cuenta solo las velas 1m cuyo <b>cierre</b> ET cae en (09:30, 24:00) del día de sesión: la vela 09:29–09:30
    /// queda fuera. La pendiente es <c>VWAP[0] − VWAP[3 velas 5m]</c>: se toma una foto del VWAP al cierre de cada vela 5m.
    /// Sin look-ahead: el VWAP de un instante solo incluye velas 1m cerradas hasta ese instante.
    /// </summary>
    public sealed class VwapCalc
    {
        /// <summary>Ancla RTH: 09:30 ET.</summary>
        public static readonly TimeSpan AnchorEt = new TimeSpan(9, 30, 0);

        /// <summary>Velas 5m hacia atrás para la pendiente (docs/02 §4).</summary>
        public const int SlopeBars = 3;

        private readonly List<double> _snapshots = new List<double>();
        private DateTime _sessionDateEt = DateTime.MinValue;
        private double _sumPv;
        private double _sumV;
        private DateTime _lastCloseEt = DateTime.MinValue;

        /// <summary>Día de sesión ET en curso (fecha sin hora).</summary>
        public DateTime SessionDateEt { get { return _sessionDateEt; } }

        /// <summary>Hay al menos una vela con volumen desde el ancla.</summary>
        public bool HasValue { get { return _sumV > 0; } }

        /// <summary>VWAP actual. Sin valor ⇒ NaN.</summary>
        public double Value { get { return _sumV > 0 ? _sumPv / _sumV : double.NaN; } }

        /// <summary>Cierre ET de la última vela 1m incluida (MinValue si ninguna).</summary>
        public DateTime LastCloseEt { get { return _lastCloseEt; } }

        /// <summary>Reinicia el acumulado para un nuevo día de sesión ET.</summary>
        public void StartSession(DateTime sessionDateEt)
        {
            _sessionDateEt = sessionDateEt.Date;
            _sumPv = 0;
            _sumV = 0;
            _lastCloseEt = DateTime.MinValue;
            _snapshots.Clear();
        }

        /// <summary>
        /// Agrega una vela 1m cerrada. Devuelve true si entró al acumulado (cierre en el día de sesión y después de 09:30).
        /// Las velas fuera de orden o repetidas se ignoran.
        /// </summary>
        public bool AddBar1m(DateTime closeEt, double high, double low, double close, long volume)
        {
            if (closeEt.Date != _sessionDateEt) return false;
            if (closeEt.TimeOfDay <= AnchorEt) return false;
            if (closeEt <= _lastCloseEt) return false;
            if (volume < 0 || high < low) return false;

            double tp = (high + low + close) / 3.0;
            _sumPv += tp * volume;
            _sumV += volume;
            _lastCloseEt = closeEt;
            return true;
        }

        /// <summary>Foto del VWAP al cierre de una vela 5m (llamar una vez por vela 5m de la sesión, en orden).</summary>
        public void Snapshot5m()
        {
            _snapshots.Add(Value);
        }

        /// <summary>Cantidad de fotos 5m tomadas en la sesión.</summary>
        public int SnapshotCount { get { return _snapshots.Count; } }

        /// <summary>
        /// Pendiente <c>VWAP[0] − VWAP[3 velas 5m]</c> con la última foto. False si no hay 4 fotos con valor.
        /// </summary>
        public bool TryGetSlope(out double slope)
        {
            slope = double.NaN;
            int n = _snapshots.Count;
            if (n <= SlopeBars) return false;
            double now = _snapshots[n - 1];
            double then = _snapshots[n - 1 - SlopeBars];
            if (double.IsNaN(now) || double.IsNaN(then)) return false;
            slope = now - then;
            return true;
        }
    }
}
