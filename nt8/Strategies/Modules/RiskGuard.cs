using System;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Límites de RiskGuard en USD (magnitudes positivas, docs/02 §7).</summary>
    public sealed class RiskLimits
    {
        public RiskLimits(double dailyLossUsd, double weeklyLossUsd, double equityFloorUsd)
        {
            if (!(dailyLossUsd > 0) || !(weeklyLossUsd > 0) || !(equityFloorUsd > 0))
                throw new ArgumentOutOfRangeException("dailyLossUsd", "Los límites de RiskGuard deben ser > 0.");
            DailyLossUsd = dailyLossUsd;
            WeeklyLossUsd = weeklyLossUsd;
            EquityFloorUsd = equityFloorUsd;
        }

        public double DailyLossUsd { get; private set; }
        public double WeeklyLossUsd { get; private set; }
        public double EquityFloorUsd { get; private set; }

        /// <summary>
        /// Límites efectivos: con <c>day_config</c> válido, solo puede endurecer (mínimo de pérdidas, máximo del piso;
        /// docs/02 v0.4 §7, ADR 0008). Sin config, los parámetros.
        /// </summary>
        public static RiskLimits Effective(RiskLimits parameters, DayConfig config)
        {
            if (config == null) return parameters;
            return new RiskLimits(
                config.EffectiveDailyLossUsd(parameters.DailyLossUsd),
                config.EffectiveWeeklyLossUsd(parameters.WeeklyLossUsd),
                config.EffectiveEquityFloorUsd(parameters.EquityFloorUsd));
        }
    }

    /// <summary>
    /// Evalúa los límites de docs/02 §7 sobre PnL neto realizado + no realizado. Devuelve el motivo de bloqueo más
    /// grave que se cumple (EQUITY_FLOOR &gt; WEEKLY_LOSS &gt; DAILY_LOSS) o <see cref="StateReason.None"/>.
    /// Pérdida diaria/semanal: bloquea al llegar al límite (PnL ≤ −límite). Piso: bloquea con equity &lt; piso.
    /// </summary>
    public static class RiskGuard
    {
        /// <param name="dailyPnlUsd">PnL neto del día de sesión, realizado + no realizado.</param>
        /// <param name="weekRealizedBeforeTodayUsd">PnL neto realizado de la semana (desde el lunes ET) antes de hoy.</param>
        /// <param name="equityUsd">
        /// Equity de la cuenta (efectivo + no realizado). Desconocido (<see cref="IsEquityKnown"/>) ⇒ el piso no se evalúa:
        /// EQUITY_FLOOR persiste hasta un <c>risk ack</c> y no debe salir de una lectura vacía (docs/02 §7).
        /// </param>
        public static StateReason Check(RiskLimits limits, double dailyPnlUsd, double weekRealizedBeforeTodayUsd,
                                        double equityUsd)
        {
            if (limits == null) throw new ArgumentNullException("limits");
            // PnL no finito: no se puede verificar el riesgo ⇒ bloquear el día (fail-closed).
            if (double.IsNaN(dailyPnlUsd) || double.IsInfinity(dailyPnlUsd) ||
                double.IsNaN(weekRealizedBeforeTodayUsd) || double.IsInfinity(weekRealizedBeforeTodayUsd))
                return StateReason.DailyLoss;

            if (IsEquityKnown(equityUsd) && equityUsd < limits.EquityFloorUsd) return StateReason.EquityFloor;
            if (weekRealizedBeforeTodayUsd + dailyPnlUsd <= -limits.WeeklyLossUsd) return StateReason.WeeklyLoss;
            if (dailyPnlUsd <= -limits.DailyLossUsd) return StateReason.DailyLoss;
            return StateReason.None;
        }

        /// <summary>
        /// Presupuesto antes de entrar (docs/02 §7.2): lo que resta del límite diario, del semanal y hasta el piso, el menor
        /// de los tres. Con equity desconocido cuentan solo los dos primeros: el llamador espera una lectura válida.
        /// </summary>
        /// <param name="realizedTodayUsd">PnL neto realizado de hoy.</param>
        /// <param name="limitName">Cuál de los tres límites lo fija.</param>
        public static double Budget(RiskLimits limits, double realizedTodayUsd, double weekRealizedBeforeTodayUsd,
                                    double equityUsd, out string limitName)
        {
            if (limits == null) throw new ArgumentNullException("limits");
            double budget = limits.DailyLossUsd + realizedTodayUsd;
            limitName = "límite diario";
            double week = limits.WeeklyLossUsd + weekRealizedBeforeTodayUsd + realizedTodayUsd;
            if (!(week >= budget)) // un valor no finito queda como presupuesto y no admite ninguna entrada
            {
                budget = week;
                limitName = "límite semanal";
            }
            double floor = equityUsd - limits.EquityFloorUsd;
            if (IsEquityKnown(equityUsd) && floor < budget)
            {
                budget = floor;
                limitName = "piso de equity";
            }
            return budget;
        }

        /// <summary>
        /// Capital inicial de un backtest. Con el piso de vivo, la cuenta de USD 500 de docs/02 §7. Un piso más bajo solo se usa
        /// para medir el edge sin límites en USD (docs/02 §7.2): ahí 500 volvería a limitar al acumular pérdidas.
        /// </summary>
        public static double BacktestCapital(double equityFloorUsd)
        {
            return equityFloorUsd < ParamCheck.MinEquityFloorUsd ? 1000000.0 : 500.0;
        }

        /// <summary>Un equity no finito o ≤ 0 es una lectura desconocida (p. ej. antes de conectar la cuenta).</summary>
        public static bool IsEquityKnown(double equityUsd)
        {
            return equityUsd > 0 && !double.IsInfinity(equityUsd);
        }

        /// <summary>Lunes ET de la semana de <paramref name="sessionDateEt"/> (inicio del acumulado semanal).</summary>
        public static DateTime WeekStart(DateTime sessionDateEt)
        {
            DateTime d = sessionDateEt.Date;
            int offset = ((int)d.DayOfWeek + 6) % 7; // lunes = 0 … domingo = 6
            return d.AddDays(-offset);
        }
    }

    /// <summary>Estado de un enlace (órdenes o datos) para <see cref="ConnectionGate"/>.</summary>
    public enum LinkState { Connected, Connecting, Down }

    /// <summary>
    /// Decide si un cambio de conexión es una desconexión (docs/02 §7 ⇒ flatten + LOCKED). Al activar la estrategia,
    /// NT8 informa "Connecting" antes del primer "Connected" aunque no haya corte: eso no bloquea. Después de la
    /// primera conexión, o ante un enlace caído en cualquier momento, todo estado distinto de conectado bloquea.
    /// </summary>
    public sealed class ConnectionGate
    {
        private volatile bool _everConnected;

        /// <summary>Hay datos en tiempo real: la conexión ya existía aunque no haya llegado el evento Connected.</summary>
        /// <returns>true solo la primera vez.</returns>
        public bool MarkConnected()
        {
            bool first = !_everConnected;
            _everConnected = true;
            return first;
        }

        /// <returns>true si corresponde flatten + LOCKED/DISCONNECTED.</returns>
        public bool ShouldLock(LinkState orders, LinkState prices)
        {
            if (orders == LinkState.Connected && prices == LinkState.Connected)
            {
                _everConnected = true;
                return false;
            }
            return _everConnected || orders == LinkState.Down || prices == LinkState.Down;
        }
    }
}
