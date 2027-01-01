#region Using declarations
using System;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>Parte 2 de la cartera: salida del rango normal del día en MNQ. La regla está en <see cref="NoiseAreaEngine"/>.</summary>
    public class CarteraRuidoDia : CarteraBase
    {
        private const string LongEntry = "P2L";
        private const string ShortEntry = "P2C";

        private NoiseAreaEngine _engine;
        private int _sent;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
                SetCommonDefaults("CarteraRuidoDia", "Cartera, parte 2: movimiento del día fuera del rango normal (MNQ).", 4);
            base.OnStateChange();
        }

        protected override int Part { get { return 2; } }

        protected override int HistoryDays { get { return 60; } }

        protected override int DemoContracts(string masterName)
        {
            return 4;
        }

        protected override bool InStep { get { return _sent == Direction; } }

        private int Direction
        {
            get { return Position.MarketPosition == MarketPosition.Flat ? 0 : Position.MarketPosition == MarketPosition.Long ? 1 : -1; }
        }

        protected override void CloseAll()
        {
            if (Position.MarketPosition == MarketPosition.Long) ExitLong(LongEntry);
            else if (Position.MarketPosition == MarketPosition.Short) ExitShort(ShortEntry);
        }

        protected override void OnRejected()
        {
            _sent = Direction;
        }

        protected override void CreateEngine()
        {
            _engine = new NoiseAreaEngine();
            _sent = 0;
        }

        protected override bool IsExpectedInstrument(string masterName)
        {
            return masterName == "MNQ";
        }

        protected override void OnMinute(DateTime endUtc)
        {
            int wanted = _engine.OnMinute(SessionFilter.UtcToEt(endUtc), Open[0], Close[0]);
            if (wanted == _sent) return;
            // Una entrada contraria cierra la posición anterior (órdenes gestionadas de NT8).
            if (wanted > 0) EnterLong(Contratos, LongEntry);
            else if (wanted < 0) EnterShort(Contratos, ShortEntry);
            else if (_sent > 0) ExitLong(LongEntry);
            else ExitShort(ShortEntry);
            _sent = wanted;
        }
    }
}
