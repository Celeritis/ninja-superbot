// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §7 (posición al arrancar) y §7.1 (cierre seguro), ADR 0010/0011.
// Sintaxis C# 7.3 (lo que compila NT8).
using System;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Lectura de la cuenta en el instrumento, tomada de la cuenta y no de eventos.</summary>
    public struct AccountSnapshot
    {
        /// <summary>Enlace de órdenes conectado. Sin él, la posición y las órdenes pueden ser viejas y no se actúa.</summary>
        public bool OrdersConnected;
        /// <summary>Contratos con signo: &gt;0 long, &lt;0 short, 0 flat.</summary>
        public int Position;
        /// <summary>Órdenes del instrumento sin estado terminal, sin contar las de cierre de <see cref="SafeClose"/>.</summary>
        public int ActiveOrders;
        /// <summary>Órdenes de cierre propias sin estado terminal.</summary>
        public int ActiveCloseOrders;
    }

    public enum SafeCloseActionKind
    {
        None,
        /// <summary>Pedir la cancelación de las órdenes activas del instrumento que no son de cierre propio.</summary>
        CancelOrders,
        /// <summary>Cerrar a mercado <see cref="SafeCloseAction.Position"/> (lado y cantidad leídos en este paso).</summary>
        ClosePosition,
        /// <summary>Cuenta plana y sin órdenes activas.</summary>
        Done,
        /// <summary>Presupuesto agotado: no enviar más órdenes y pedir FLATTEN por ATI.</summary>
        Exhausted
    }

    public struct SafeCloseAction
    {
        public SafeCloseActionKind Kind;
        /// <summary>Posición a cerrar (con signo) con <see cref="SafeCloseActionKind.ClosePosition"/>.</summary>
        public int Position;

        internal static SafeCloseAction Of(SafeCloseActionKind kind, int position = 0)
        {
            return new SafeCloseAction { Kind = kind, Position = position };
        }
    }

    /// <summary>
    /// Cierre seguro: cancela, espera el estado terminal de cada orden, relee la posición y recién ahí cierra ese lado
    /// y cantidad. Cancelación y cierre comparten un presupuesto de 48 s (los intentos de
    /// <see cref="OrbEngine.ExitRetryDelaysSec"/>), que se pausa sin reiniciarse si cae el enlace de órdenes.
    /// No es thread-safe. Llamar a <see cref="Step"/> cada ~1 s.
    /// </summary>
    public sealed class SafeClose
    {
        /// <summary>Tope del presupuesto con el enlace conectado (docs/02 §7.1).</summary>
        public const double BudgetSec = 48;

        /// <summary>
        /// Lecturas seguidas iguales, sin órdenes activas, antes de cerrar: NT8 puede informar una orden llena antes de
        /// actualizar la posición de la cuenta, y cerrar sobre la lectura vieja abriría una inversa.
        /// </summary>
        public const int StableReads = 2;

        private DateTime _lastUtc = DateTime.MinValue;
        private double _elapsedSec;
        private int _attempt;
        private double _nextAtSec;
        private int _stableReads;
        private int _lastPosition;
        private bool _finished;

        /// <summary>Terminó (Done o Exhausted): los pasos siguientes devuelven None.</summary>
        public bool Finished { get { return _finished; } }

        public SafeCloseAction Step(DateTime nowUtc, AccountSnapshot a)
        {
            if (_finished) return SafeCloseAction.Of(SafeCloseActionKind.None);
            double delta = _lastUtc == DateTime.MinValue ? 0 : Math.Max(0, (nowUtc - _lastUtc).TotalSeconds);
            _lastUtc = nowUtc;
            if (!a.OrdersConnected)
            {
                _stableReads = 0;
                return SafeCloseAction.Of(SafeCloseActionKind.None);
            }
            _elapsedSec += delta;
            bool idle = a.ActiveOrders == 0 && a.ActiveCloseOrders == 0;
            _stableReads = !idle ? 0 : (_stableReads > 0 && a.Position == _lastPosition ? _stableReads + 1 : 1);
            _lastPosition = a.Position;

            if (a.Position == 0 && _stableReads >= StableReads)
            {
                _finished = true;
                return SafeCloseAction.Of(SafeCloseActionKind.Done);
            }
            if (_elapsedSec >= BudgetSec)
            {
                _finished = true;
                return SafeCloseAction.Of(SafeCloseActionKind.Exhausted);
            }
            if (_elapsedSec < _nextAtSec || _attempt >= OrbEngine.ExitRetryDelaysSec.Length)
                return SafeCloseAction.Of(SafeCloseActionKind.None);
            if (idle && (a.Position == 0 || _stableReads < StableReads)) return SafeCloseAction.Of(SafeCloseActionKind.None);

            _nextAtSec = _elapsedSec + OrbEngine.ExitRetryDelaysSec[_attempt];
            _attempt++;
            _stableReads = 0;
            if (a.ActiveOrders > 0) return SafeCloseAction.Of(SafeCloseActionKind.CancelOrders);
            // Un cierre propio en curso puede llenarse todavía: un segundo cierre abriría una inversa.
            if (a.ActiveCloseOrders > 0) return SafeCloseAction.Of(SafeCloseActionKind.None);
            return SafeCloseAction.Of(SafeCloseActionKind.ClosePosition, a.Position);
        }
    }

    public enum StartupEventKind
    {
        None,
        /// <summary>Había una posición en la cuenta al arrancar ⇒ LOCKED/ORDER_REJECTED.</summary>
        PositionFound,
        /// <summary>Cuenta plana con órdenes que siguen activas a los 30 s ⇒ LOCKED/ORDER_REJECTED y se cancelan.</summary>
        OrdersFound,
        /// <summary>La cuenta está plana y sin órdenes activas: se levanta el impedimento de entrada (el LOCKED, si hubo, sigue).</summary>
        AccountFlat,
        CancelOrders,
        ClosePosition,
        /// <summary>Reintentos agotados: state_detail pide FLATTEN por ATI.</summary>
        CloseFailed
    }

    public struct StartupEvent
    {
        public StartupEventKind Kind;
        public int Position;
    }

    /// <summary>
    /// Posición abierta al arrancar (docs/02 §7). Durante 30 s con el enlace de órdenes conectado solo actúa NT8
    /// (<c>WaitUntilFlatSynchronizeAccount</c>); si la cuenta no quedó plana, sigue <see cref="SafeClose"/>.
    /// Hasta confirmar la cuenta plana no se permiten entradas.
    /// </summary>
    public sealed class StartupPosition
    {
        /// <summary>Tiempo para que NT8 cierre la posición, con el enlace de órdenes conectado.</summary>
        public const double NtCloseSec = 30;

        /// <summary>La cuenta tiene que leerse plana durante este lapso: al conectar, la posición puede llegar tarde.</summary>
        public const double FlatConfirmSec = 5;

        /// <summary>Espera del estado terminal de una orden que aparece después del cierre.</summary>
        public const double LateCancelSec = 10;

        private DateTime _lastUtc = DateTime.MinValue;
        private bool _seen;
        private bool _reported;
        private double _waitSec;
        private double _flatSec = -1;
        private SafeClose _close;
        private bool _closedOnce;
        private double _lateOrderSec = -1;
        private bool _failed;

        /// <summary>La regla sigue vigente: la cuenta todavía no se confirmó plana.</summary>
        public bool Active { get; private set; }

        /// <param name="positionSeen">Ya se vio una posición antes de pasar a tiempo real, aunque NT8 la haya cerrado.</param>
        public StartupPosition(bool positionSeen)
        {
            _seen = positionSeen;
            Active = true;
        }

        public StartupEvent Step(DateTime nowUtc, AccountSnapshot a)
        {
            if (!Active) return Ev(StartupEventKind.None);
            double delta = _lastUtc == DateTime.MinValue ? 0 : Math.Max(0, (nowUtc - _lastUtc).TotalSeconds);
            _lastUtc = nowUtc;

            if (a.Position != 0)
            {
                _seen = true;
                _flatSec = -1; // también si este paso termina informando PositionFound
            }
            if (_seen && !_reported)
            {
                _reported = true;
                return Ev(StartupEventKind.PositionFound, a.Position);
            }
            if (!a.OrdersConnected)
            {
                _flatSec = -1;
                if (_close != null) _close.Step(nowUtc, a); // pausa su presupuesto
                return Ev(StartupEventKind.None);
            }

            if (a.Position == 0)
            {
                // Los 5 s cuentan sin órdenes: una que acaba de llenarse puede no figurar todavía en la posición.
                bool idle = a.ActiveOrders == 0 && a.ActiveCloseOrders == 0;
                _flatSec = !idle ? -1 : (_flatSec < 0 ? 0 : _flatSec + delta);
                if (_flatSec >= FlatConfirmSec)
                {
                    Active = false;
                    return Ev(StartupEventKind.AccountFlat);
                }
                if (_closedOnce && idle) return Ev(StartupEventKind.None);
                // Una orden huérfana puede llenarse y abrir una posición sin stop: si NT8 no la cancela, se cancela acá.
                if (_close == null && idle) return Ev(StartupEventKind.None);
            }
            else
            {
                _flatSec = -1;
            }
            if (_failed) return Ev(StartupEventKind.None);
            if (_closedOnce)
            {
                if (a.Position == 0)
                {
                    // Orden que apareció tras el cierre: se cancela una vez y se le da tiempo a quedar terminal.
                    if (_lateOrderSec < 0)
                    {
                        _lateOrderSec = 0;
                        return Ev(StartupEventKind.CancelOrders);
                    }
                    _lateOrderSec += delta;
                    if (_lateOrderSec < LateCancelSec) return Ev(StartupEventKind.None);
                }
                // Reapareció después de un cierre completo: algo externo la abre. No se insiste a ciegas.
                _failed = true;
                return Ev(StartupEventKind.CloseFailed, a.Position);
            }

            if (_close == null)
            {
                _waitSec += delta;
                if (_waitSec < NtCloseSec) return Ev(StartupEventKind.None);
                if (!_reported)
                {
                    _reported = true;
                    return Ev(StartupEventKind.OrdersFound);
                }
                _close = new SafeClose();
            }
            SafeCloseAction act = _close.Step(nowUtc, a);
            switch (act.Kind)
            {
                case SafeCloseActionKind.CancelOrders: return Ev(StartupEventKind.CancelOrders);
                case SafeCloseActionKind.ClosePosition:
                    return act.Position == 0 ? Ev(StartupEventKind.None) : Ev(StartupEventKind.ClosePosition, act.Position);
                case SafeCloseActionKind.Exhausted:
                    _failed = true;
                    return Ev(StartupEventKind.CloseFailed, a.Position);
                case SafeCloseActionKind.Done:
                    _closedOnce = true; // falta confirmar la cuenta plana durante FlatConfirmSec
                    return Ev(StartupEventKind.None);
                default: return Ev(StartupEventKind.None);
            }
        }

        private static StartupEvent Ev(StartupEventKind kind, int position = 0)
        {
            return new StartupEvent { Kind = kind, Position = position };
        }
    }
}
