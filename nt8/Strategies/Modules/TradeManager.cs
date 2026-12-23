using System;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Acción de gestión intra-trade que pide <see cref="TradeManager"/>.</summary>
    public enum ManageAction { None, MoveStopToBreakeven, ExitTimeStop }

    /// <summary>Origen de la ejecución de salida, informado por la Strategy.</summary>
    public enum ExitSource
    {
        /// <summary>Orden de stop del bracket (inicial o movida a break-even).</summary>
        StopLoss,
        /// <summary>Orden de target del bracket.</summary>
        ProfitTarget,
        /// <summary>Salida a mercado pedida por el motor (time stop, flat, riesgo, LOCK).</summary>
        Engine,
        /// <summary>Cierre de sesión de NT8 (IsExitOnSessionCloseStrategy).</summary>
        SessionClose,
        /// <summary>Cualquier otra (manual en NT8, FLATTEN por ATI).</summary>
        External
    }

    /// <summary>
    /// Gestión de una posición abierta (docs/02 §6), evaluada sobre cada tick (decisión 1 del diseño F1a):
    /// break-even a +BEatR·R ⇒ stop a entrada ± 1 tick; time stop: transcurridos TimeStopMin minutos desde la
    /// entrada, si el PnL actual es &lt; 0,5R ⇒ salir (decisión 2). Lleva MAE/MFE en puntos.
    /// </summary>
    public sealed class TradeManager
    {
        /// <summary>Umbral del time stop en R (docs/02 §6, "sin +0,5R").</summary>
        public const double TimeStopMinR = 0.5;

        private readonly OrbParams _p;
        private readonly int _sign;
        private bool _beDone;
        private bool _timeStopDone;

        public TradeManager(Guid tradeUuid, Guid signalId, Direction side, double signalClose, double entryPx,
                            DateTime entryEt, DateTime entryUtc, int stopTicks, int targetTicks, OrbParams p)
        {
            if (p == null) throw new ArgumentNullException("p");
            if (stopTicks <= 0) throw new ArgumentOutOfRangeException("stopTicks");
            if (entryUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("entryUtc debe ser Kind Utc.", "entryUtc");
            _p = p;
            _sign = side == Direction.Long ? 1 : -1;
            TradeUuid = tradeUuid;
            SignalId = signalId;
            Side = side;
            SignalClose = signalClose;
            EntryPx = entryPx;
            EntryEt = entryEt;
            EntryUtc = entryUtc;
            StopTicks = stopTicks;
            TargetTicks = targetTicks;
            StopPts = stopTicks * p.TickSize;
            InitialStopPx = entryPx - _sign * StopPts;
            StopPx = InitialStopPx;
            TargetPx = entryPx + _sign * targetTicks * p.TickSize;
            LastPrice = entryPx;
        }

        public Guid TradeUuid { get; private set; }
        public Guid SignalId { get; private set; }
        public Direction Side { get; private set; }
        public double SignalClose { get; private set; }
        public double EntryPx { get; private set; }
        public DateTime EntryEt { get; private set; }
        public DateTime EntryUtc { get; private set; }
        public int StopTicks { get; private set; }
        public int TargetTicks { get; private set; }
        /// <summary>R en puntos (stop inicial).</summary>
        public double StopPts { get; private set; }
        public double InitialStopPx { get; private set; }
        /// <summary>Stop vigente (inicial o break-even).</summary>
        public double StopPx { get; private set; }
        public double TargetPx { get; private set; }
        public bool BreakevenMoved { get { return _beDone; } }
        public double Mae { get; private set; }
        public double Mfe { get; private set; }
        public double LastPrice { get; private set; }

        /// <summary>PnL en puntos a <paramref name="price"/> (positivo = a favor).</summary>
        public double PnlPts(double price)
        {
            return (price - EntryPx) * _sign;
        }

        /// <summary>PnL no realizado en USD (1 contrato, sin comisiones) al último precio.</summary>
        public double UnrealizedUsd { get { return PnlPts(LastPrice) * _p.PointValue; } }

        /// <summary>Actualiza MAE/MFE y último precio sin evaluar reglas (p. ej. con el precio de salida).</summary>
        public void Observe(double price)
        {
            LastPrice = price;
            double pnl = PnlPts(price);
            if (pnl > Mfe) Mfe = pnl;
            if (-pnl > Mae) Mae = -pnl;
        }

        /// <summary>MAE/MFE con el rango de una vela recuperada tras un corte; no cambia el último precio.</summary>
        public void ObserveRange(double high, double low)
        {
            double best = _sign > 0 ? PnlPts(high) : PnlPts(low);
            double worst = _sign > 0 ? PnlPts(low) : PnlPts(high);
            if (best > Mfe) Mfe = best;
            if (-worst > Mae) Mae = -worst;
        }

        /// <summary>El movimiento a break-even no se envió: el stop real sigue siendo el inicial y se vuelve a intentar.</summary>
        public void UndoBreakeven()
        {
            _beDone = false;
            StopPx = InitialStopPx;
        }

        /// <summary>Pasó TimeStopMin desde la entrada. Sin precio, el PnL es desconocido y se sale (docs/02 §7.1).</summary>
        public bool TimeStopReached(DateTime etTime)
        {
            return (etTime - EntryEt).TotalMinutes >= _p.TimeStopMin;
        }

        /// <summary>
        /// Procesa un precio (tick) con su hora ET. Actualiza MAE/MFE y devuelve como mucho una acción.
        /// El time stop tiene prioridad sobre el break-even en el mismo tick.
        /// </summary>
        public ManageAction OnPrice(double price, DateTime etTime)
        {
            Observe(price);
            double pnl = PnlPts(price);

            if (!_timeStopDone && TimeStopReached(etTime) && pnl < TimeStopMinR * StopPts)
            {
                _timeStopDone = true;
                return ManageAction.ExitTimeStop;
            }
            if (!_beDone && pnl >= _p.BeAtR * StopPts)
            {
                _beDone = true;
                StopPx = EntryPx + _sign * _p.TickSize;
                return ManageAction.MoveStopToBreakeven;
            }
            return ManageAction.None;
        }

        /// <summary>
        /// Motivo de salida: stop ⇒ BREAKEVEN si ya se movió, si no STOP; target ⇒ TARGET; salida del motor ⇒ el motivo
        /// que pidió; cierre de sesión ⇒ FLAT_EOD; externa ⇒ MANUAL.
        /// </summary>
        public ExitReason ClassifyExit(ExitSource source, ExitReason? engineReason)
        {
            switch (source)
            {
                case ExitSource.StopLoss: return _beDone ? ExitReason.Breakeven : ExitReason.Stop;
                case ExitSource.ProfitTarget: return ExitReason.Target;
                case ExitSource.Engine: return engineReason ?? ExitReason.Manual;
                case ExitSource.SessionClose: return ExitReason.FlatEod;
                default: return ExitReason.Manual;
            }
        }

        /// <summary>
        /// Slippage total en ticks (positivo = en contra): entrada contra el cierre de la vela de señal y salida contra el
        /// precio de referencia (stop/target vigente, o el último precio cuando la salida la pidió el motor).
        /// </summary>
        public int SlippageTicks(double exitPx, double exitReferencePx)
        {
            double entrySlip = (EntryPx - SignalClose) * _sign;       // pagar más caro en long es en contra
            double exitSlip = (exitReferencePx - exitPx) * _sign;     // vender más barato en long es en contra
            return (int)Math.Round((entrySlip + exitSlip) / _p.TickSize, MidpointRounding.AwayFromZero);
        }
    }
}
