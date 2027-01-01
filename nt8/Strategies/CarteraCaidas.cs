#region Using declarations
using System;
using System.ComponentModel.DataAnnotations;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies.SuperBot
{
    /// <summary>
    /// Parte 3 de la cartera: compra de caídas en un índice. La regla está en <see cref="DipEngine"/>. Se corre una vez
    /// por contrato: MNQ 3, MES 4 y MYM 6 con NewYork; MNK 5 con Tokyo.
    /// </summary>
    public class CarteraCaidas : CarteraBase
    {
        private const string Entry = "P3";

        private DipEngine _engine;
        private bool _sent;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                SetCommonDefaults("CarteraCaidas", "Cartera, parte 3: comprar caídas en índices en alza (MNQ, MES, MYM, MNK).", 3);
                Bolsa = CashMarket.NewYork;
            }
            base.OnStateChange();
        }

        protected override int Part { get { return 3; } }

        protected override int HistoryDays { get { return 400; } }

        protected override int DemoContracts(string masterName)
        {
            switch (masterName)
            {
                case "MNQ": return 3;
                case "MES": return 4;
                case "MYM": return 6;
                // MNK (5) queda afuera por ahora: los ajustes entre contratos que trae NT8 no coinciden con los de NKD y crean
                // saltos falsos en la historia (ADR 0017).
                default: return 0;
            }
        }

        protected override bool InStep { get { return _sent == (Position.MarketPosition == MarketPosition.Long); } }

        protected override void CloseAll()
        {
            if (Position.MarketPosition == MarketPosition.Long) ExitLong(Entry);
        }

        protected override void OnRejected()
        {
            _sent = Position.MarketPosition == MarketPosition.Long;
        }

        protected override void CreateEngine()
        {
            _engine = new DipEngine(Bolsa);
            _sent = false;
        }

        protected override bool IsExpectedInstrument(string masterName)
        {
            // NKD es el mismo índice con más historia: sirve para comparar señales antes de que existiera MNK (fines de 2024).
            if (Bolsa == CashMarket.Tokyo) return masterName == "MNK" || masterName == "NKD";
            return masterName == "MNQ" || masterName == "MES" || masterName == "MYM";
        }

        protected override string RunDetail()
        {
            return "bolsa " + Bolsa;
        }

        protected override void OnMinute(DateTime endUtc)
        {
            bool wanted = _engine.OnMinute(endUtc, High[0], Low[0], Close[0]);
            if (wanted == _sent) return;
            if (wanted) EnterLong(Contratos, Entry);
            else ExitLong(Entry);
            _sent = wanted;
        }

        [NinjaScriptProperty]
        [Display(Name = "Bolsa que define la rueda", GroupName = "Cartera", Order = 3)]
        public CashMarket Bolsa { get; set; }
    }
}
