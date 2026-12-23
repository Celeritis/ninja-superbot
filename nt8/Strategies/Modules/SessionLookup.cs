// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §7.1.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Consulta de horario de mercado en cualquier orden sobre un iterador que solo avanza: <c>SessionIterator</c> de NT8
    /// responde "fuera de sesión" a toda hora anterior a la sesión en la que quedó parado, aunque haya habido mercado.
    /// Al retroceder se lo reinicia (~0,1 ms); un recorrido ascendente no paga ese costo.
    /// </summary>
    public sealed class SessionLookup
    {
        private readonly Func<DateTime, bool> _isInSession;
        private readonly Action _reset;
        private DateTime _last = DateTime.MinValue;

        public SessionLookup(Func<DateTime, bool> isInSession, Action reset)
        {
            if (isInSession == null) throw new ArgumentNullException("isInSession");
            if (reset == null) throw new ArgumentNullException("reset");
            _isInSession = isInSession;
            _reset = reset;
        }

        public bool IsInSession(DateTime time)
        {
            if (time < _last) _reset();
            _last = time;
            return _isInSession(time);
        }
    }
}
