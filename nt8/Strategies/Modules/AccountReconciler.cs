// Módulo puro (sin NinjaTrader.*). Spec: docs/02 §7.1, tabla "Al terminar los pasos 1 y 2".
// Sintaxis C# 7.3 (lo que compila NT8).
using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Qué hacer tras comparar el motor con la cuenta.</summary>
    public enum ReconcileAction
    {
        /// <summary>Planos y sin órdenes: seguir con las velas y rearmar.</summary>
        Rearm,
        /// <summary>Retomar el trade. El llamador evalúa RiskGuard antes.</summary>
        Resume,
        /// <summary>Sin precio válido: mantener el trade con su bracket y repetir la comprobación en cada ciclo.</summary>
        Hold,
        /// <summary>El stop o el target se ejecutó: registrar el trade y cancelar la orden sobrante. La cuenta queda comprobada
        /// recién cuando esa cancelación llega a un estado terminal; hasta entonces no se vuelve a evaluar.</summary>
        RegisterExit,
        /// <summary>Cierre seguro de lo que haya en la cuenta (cancelar, esperar, releer, cerrar) y LOCKED.</summary>
        CloseAndLock
    }

    public enum ProtectionKind { Stop, Target, Other }

    /// <summary>Orden activa en la cuenta para el instrumento.</summary>
    public struct ActiveOrder
    {
        public ProtectionKind Kind;
        public double Price;

        public ActiveOrder(ProtectionKind kind, double price)
        {
            Kind = kind;
            Price = price;
        }
    }

    /// <summary>Lo que el motor cree. Posición con signo (+ long, − short).</summary>
    public sealed class EngineView
    {
        public int Position;
        public double StopPx;
        public double TargetPx;
        /// <summary>Entrada enviada antes del corte y sin confirmar.</summary>
        public bool PendingEntry;
    }

    /// <summary>Lo que dice la cuenta real, consultada (no por eventos).</summary>
    public sealed class AccountView
    {
        public int Position;
        public IList<ActiveOrder> Orders = new List<ActiveOrder>();
        /// <summary>Se encontró la ejecución del stop o del target del trade del motor.</summary>
        public bool ExitFillFound;
        /// <summary>Último precio posterior al corte, o null si no hay uno válido.</summary>
        public double? Price;
    }

    public struct ReconcileResult
    {
        public ReconcileAction Action;
        /// <summary>Motivo del LOCKED; None si la acción no bloquea.</summary>
        public StateReason LockReason;
        public string Detail;
    }

    /// <summary>Compara el motor con la cuenta. Lo que no figura en la tabla cierra y bloquea.</summary>
    public static class AccountReconciler
    {
        /// <param name="canResume">
        /// false en vivo si el enlace de órdenes cayó durante el corte (docs/02 §7.1, prueba 9 del ADR 0011 pendiente).
        /// </param>
        public static ReconcileResult Evaluate(EngineView engine, AccountView account, bool canResume, double tickSize)
        {
            if (engine == null) throw new ArgumentNullException("engine");
            if (account == null) throw new ArgumentNullException("account");
            if (!(tickSize > 0)) throw new ArgumentOutOfRangeException("tickSize");
            // Consulta fallida ≠ sin órdenes: no hay evidencia, el llamador sigue verificando.
            if (account.Orders == null) throw new ArgumentException("Órdenes de la cuenta desconocidas.", "account");
            int orders = account.Orders.Count;

            if (engine.PendingEntry)
                return Lock(StateReason.Disconnected, "Entrada sin confirmar al volver del corte.");

            if (engine.Position == 0)
            {
                if (account.Position != 0)
                    return Lock(StateReason.OrderRejected, "Cuenta con posición " + account.Position + " y motor plano.");
                if (orders > 0)
                    return Lock(StateReason.OrderRejected, "Órdenes activas en la cuenta con el motor plano.");
                return Do(ReconcileAction.Rearm);
            }

            if (account.Position == 0)
            {
                // A lo sumo queda la otra pata del bracket (con OCO local puede seguir viva).
                bool leftoverOk = orders == 0 || (orders == 1 && account.Orders[0].Kind != ProtectionKind.Other);
                if (account.ExitFillFound && leftoverOk) return Do(ReconcileAction.RegisterExit);
                if (account.ExitFillFound)
                    return Lock(StateReason.Disconnected, "Cuenta plana con órdenes que no son del bracket.");
                return Lock(StateReason.Disconnected, "Cuenta plana sin ejecución de salida identificada.");
            }
            if (account.Position != engine.Position)
                return Lock(StateReason.OrderRejected,
                            "Cuenta con posición " + account.Position + ", motor " + engine.Position + ".");

            if (!HasExactBracket(engine, account, tickSize))
                return Lock(StateReason.Disconnected, "Stop o target ausente, duplicado o con otro precio.");
            if (!canResume)
                return Lock(StateReason.Disconnected, "Corte de órdenes con posición: en vivo no se retoma.");
            if (!IsValidPrice(account.Price)) return Do(ReconcileAction.Hold);

            double px = account.Price.Value;
            bool inside = engine.Position > 0
                ? px > engine.StopPx && px < engine.TargetPx
                : px < engine.StopPx && px > engine.TargetPx;
            return inside ? Do(ReconcileAction.Resume)
                          : Lock(StateReason.Disconnected, "Precio fuera del bracket al volver del corte.");
        }

        private static bool HasExactBracket(EngineView e, AccountView a, double tick)
        {
            if (a.Orders.Count != 2) return false;
            bool stop = false, target = false;
            foreach (ActiveOrder o in a.Orders)
            {
                if (o.Kind == ProtectionKind.Stop && Same(o.Price, e.StopPx, tick)) stop = true;
                else if (o.Kind == ProtectionKind.Target && Same(o.Price, e.TargetPx, tick)) target = true;
            }
            return stop && target;
        }

        private static bool Same(double a, double b, double tick)
        {
            return Math.Abs(a - b) < tick / 2; // NaN ⇒ false
        }

        private static bool IsValidPrice(double? p)
        {
            return p.HasValue && !double.IsNaN(p.Value) && !double.IsInfinity(p.Value) && p.Value > 0;
        }

        private static ReconcileResult Do(ReconcileAction a)
        {
            return new ReconcileResult { Action = a, LockReason = StateReason.None };
        }

        private static ReconcileResult Lock(StateReason r, string detail)
        {
            return new ReconcileResult { Action = ReconcileAction.CloseAndLock, LockReason = r, Detail = detail };
        }
    }
}
