#region Using declarations
using System;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Parte 1 de la cartera: ruptura en MNQ tras una caída. La regla está en <see cref="BreakoutEngine"/>.</summary>
    public class CarteraRuptura : CarteraBase
    {
        private const string Entry = "P1";

        private BreakoutEngine _engine;
        private BreakoutOrder _sent;
        private Order _working;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
                SetCommonDefaults("CarteraRuptura", "Cartera, parte 1: ruptura del máximo de 25 horas tras una caída (MNQ).", 7);
            base.OnStateChange();
        }

        protected override int Part { get { return 1; } }

        protected override int HistoryDays { get { return 180; } }

        protected override int DemoContracts(string masterName)
        {
            return 7;
        }

        protected override bool NeedsStop { get { return true; } }

        protected override bool InStep
        {
            get { return !_sent.Active || Position.MarketPosition != MarketPosition.Flat; } // la orden vigente la mira la base
        }

        protected override void CreateEngine()
        {
            _engine = new BreakoutEngine();
            _sent = new BreakoutOrder();
            _working = null;
        }

        protected override bool IsExpectedInstrument(string masterName)
        {
            return masterName == "MNQ";
        }

        protected override void OnMinute(DateTime endUtc)
        {
            bool inPosition = Position.MarketPosition != MarketPosition.Flat;
            BreakoutOrder order = _engine.OnMinute(endUtc, Open[0], High[0], Low[0], Close[0], inPosition);
            if (!order.Active)
            {
                if ((_sent.Active || State == State.Realtime) && !inPosition && _working != null) CancelOrder(_working);
                _sent = order;
                return;
            }
            if (order.Equals(_sent)) return;

            // Distancias en ticks: NT8 las aplica desde el precio real de entrada.
            SetStopLoss(Entry, CalculationMode.Ticks, Math.Round(order.StopDistance / TickSize), false);
            SetProfitTarget(Entry, CalculationMode.Ticks, Math.Round(order.TargetDistance / TickSize));
            double level = Instrument.MasterInstrument.RoundToTickSize(order.Level);
            if (Close[0] >= level)
            {
                if (_working != null)
                {
                    CancelOrder(_working);
                    if (State == State.Realtime) return; // espera la cancelación: la compra sale al minuto siguiente
                }
                EnterLong(Contratos, Entry);
            }
            else EnterLongStopMarket(0, true, Contratos, level, Entry);
            _sent = order;
        }

        protected override Order PendingEntry { get { return _working; } }

        protected override void OnRealtimeStart()
        {
            if (_working != null && _working.IsBacktestOrder) _working = GetRealtimeOrder(_working);
            if (_working == null) _sent = new BreakoutOrder(); // se vuelve a enviar
        }

        protected override void CloseAll()
        {
            if (_working != null) CancelOrder(_working);
            if (Position.MarketPosition == MarketPosition.Long) ExitLong(Entry);
        }

        /// <summary>La orden sigue vigente para el motor: se vuelve a enviar en el minuto siguiente.</summary>
        protected override void OnRejected()
        {
            _working = null;
            _sent = new BreakoutOrder();
        }

        protected override void OnOrderChange(Order order, OrderState orderState)
        {
            if (order.Name != Entry) return;
            if (orderState == OrderState.Filled)
            {
                _working = null;
                _sent = new BreakoutOrder();
                _engine.OnFilled();
            }
            else
            {
                _working = Order.IsTerminalState(orderState) ? null : order;
            }
        }
    }
}
