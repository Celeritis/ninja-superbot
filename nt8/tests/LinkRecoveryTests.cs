using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    /// <summary>Recuperación ante cortes de punta a punta: motor + enlace + cuenta simulada (docs/02 §7.1).</summary>
    public class LinkRecoveryTests
    {
        private static readonly DateTime Day = new DateTime(2027, 1, 12); // martes

        private static DateTime Et(int h, int m, int s = 0) { return Day.AddHours(h).AddMinutes(m).AddSeconds(s); }

        private sealed class ReadyState : IDayStateSource
        {
            public void Restart() { }
            public DayStateResult Poll(DateTime d)
            {
                return new DayStateResult(DayStateStatus.Valid,
                    new DayState { DateEt = d, Complete = true, Sim = new DayStateRun(), Live = new DayStateRun() }, null);
            }
        }

        /// <summary>
        /// Mundo simulado segundo a segundo: mercado que siempre existe, enlace que se corta y cuenta con bracket. La
        /// Strategy se imita con el mismo orden de llamadas que OrbVwapMes.
        /// </summary>
        private sealed class World : IRecoveryHost
        {
            public readonly FakeBus Bus = new FakeBus();
            public readonly List<string> Logs = new List<string>();
            public readonly List<string> Sent = new List<string>();
            public readonly OrbEngine E;
            public readonly LinkRecovery R;
            public DateTime Now;
            public double Px = 5000;
            public Func<DateTime, double> Price;
            public LinkState Orders = LinkState.Connected, Prices = LinkState.Connected;
            public bool Mute;                 // Connected pero sin velas ni ticks
            public bool FeedAnswers = true;   // el proveedor devuelve las velas pedidas
            public bool AutoFill = true;      // la entrada se llena al enviarla
            public int Position, StrategyPosition;
            public readonly List<ActiveOrder> Working = new List<ActiveOrder>();

            public bool Settled = true;
            public bool CancelWorks = true;
            public ExitFill Fill;
            public EngineCommand Entry;
            public int BarRequests;
            private readonly SortedDictionary<DateTime, EtBar> _market = new SortedDictionary<DateTime, EtBar>();
            private EtBar _forming;
            private bool _hasForming;


            public World(RunMode mode = RunMode.Sim)
            {
                var s = new EngineSettings { RequireDayState = true, RunMode = mode };
                DayConfigResult cfg = DayConfigReader.Parse("{\"date_et\":\"2027-01-12\",\"mode\":\"TRADE\"," +
                    "\"instrument\":\"MES 03-27\",\"news_block_windows\":[],\"daily_loss_usd\":50,\"weekly_loss_usd\":100," +
                    "\"equity_floor_usd\":350,\"version\":\"1.3.0\"}", Day);
                E = new OrbEngine(s, Bus, d => cfg, new ReadyState(), m => Logs.Add(m)) { EmitRows = false, AllowEntries = false };
                Hist(Day.AddDays(-1).AddHours(10), 5100, 4900);
                Hist(Day.AddDays(-1).AddHours(18).AddMinutes(1), 5090, 4950);
                Hist(Et(9, 0), 5001, 4999);
                Now = Et(9, 28);
                E.OnRealtime(Now, false);
                R = new LinkRecovery(E, this, s.Params, mode, () => Utc(Now));
                Price = t => t <= Et(9, 45) ? 5000.5 + 8 * Math.Max(0, (t - Et(9, 30)).TotalSeconds) / 900 : 5008;
            }

            private void Hist(DateTime et, double h, double l) { E.OnBar1m(et, Utc(et), 5000, h, l, 5000, 100, 500); }

            public static DateTime Utc(DateTime et) { return SessionFilter.EtToUtc(et); }

            public bool Up { get { return Orders == LinkState.Connected && Prices == LinkState.Connected; } }
            public double Equity { get { return Up ? 500 : double.NaN; } }

            /// <summary>Avanza hasta la hora dada, de a un segundo. Con <paramref name="frozen"/> el proceso no corre.</summary>
            public void To(DateTime et, bool frozen = false)
            {
                while (Now < et)
                {
                    Now = Now.AddSeconds(1);
                    Px = Math.Round(Price(Now) * 4) / 4;
                    bool closed = Market();
                    if (frozen) continue;
                    bool feed = Up && !Mute;
                    if (feed)
                    {
                        R.BeforeMarketEvent(Utc(Now));
                        if (closed) LiveBar(_market[Now]);
                        R.BeforeMarketEvent(Utc(Now));
                        R.OnTickReceived(Utc(Now), Px);
                        if (StrategyPosition != 0) Apply(E.OnTick(Px, Now, Equity));
                    }
                    Clock();
                }
            }

            public void Clock()
            {
                R.Observe(Utc(Now));
                Apply(E.OnClock(Now, Utc(Now), Equity));
                Apply(R.Step(Utc(Now), Equity, false));
            }

            private bool Market()
            {
                DateTime close = Now.Second == 0 ? Now : Now.AddSeconds(60 - Now.Second);
                if (!_hasForming || _forming.CloseEt != close)
                {
                    _forming = new EtBar(close, Px, Px, Px, Px, 0);
                    _hasForming = true;
                }
                _forming.High = Math.Max(_forming.High, Px);
                _forming.Low = Math.Min(_forming.Low, Px);
                _forming.Close = Px;
                _forming.Volume++;
                if (Now.Second != 0) return false;
                _market[Now] = _forming;
                return true;
            }

            public void LateBar(DateTime closeEt)
            {
                R.BeforeMarketEvent(Utc(Now));
                LiveBar(_market[closeEt]);
            }

            private void LiveBar(EtBar b)
            {
                R.OnBarReceived(Utc(Now));
                Apply(E.OnBar1m(b.CloseEt, Utc(b.CloseEt), b.Open, b.High, b.Low, b.Close, b.Volume, Equity));
                if (b.CloseEt.Minute % 5 != 0) return;
                EtBar five;
                if (!BarRecovery.TryBuild5m(_market.Values, b.CloseEt, out five)) return;
                Apply(E.OnBar5m(five.CloseEt, Utc(five.CloseEt), five.Open, five.High, five.Low, five.Close));
            }

            public void Apply(List<EngineCommand> cmds)
            {
                foreach (EngineCommand c in cmds)
                {
                    Sent.Add(c.Kind + (c.Kind == EngineCommandKind.Exit ? ":" + c.Reason : ""));
                    Assert.Equal(LinkState.Connected, Orders); // nunca una orden con el enlace de órdenes caído
                    if (c.Kind == EngineCommandKind.Enter)
                    {
                        Entry = c;
                        if (AutoFill) FillEntry();
                    }
                    else if (c.Kind == EngineCommandKind.MoveStop)
                    {
                        Working[0] = new ActiveOrder(ProtectionKind.Stop, c.StopPx);
                    }
                    else if (c.Kind == EngineCommandKind.Exit)
                    {
                        Flat();
                        Apply(E.OnExitFilled(Px, Now, Utc(Now), 0.94, ExitSource.Engine));
                    }
                }
            }

            public void FillEntry()
            {
                int sign = Entry.Side == Direction.Long ? 1 : -1;
                Position = StrategyPosition = sign;
                Working.Add(new ActiveOrder(ProtectionKind.Stop, Px - sign * Entry.StopTicks * 0.25));
                Working.Add(new ActiveOrder(ProtectionKind.Target, Px + sign * Entry.TargetTicks * 0.25));
                Apply(E.OnEntryFilled(Entry.TradeUuid, Entry.Side, Px, Now, Utc(Now), 0.94));
            }

            private void Flat()
            {
                Position = StrategyPosition = 0;
                Working.Clear();
            }

            /// <summary>El stop o el target se ejecuta en el bróker sin que llegue el evento.</summary>
            public void BrokerFill(ExitSource source, bool leaveOther)
            {
                double px = source == ExitSource.StopLoss ? E.StopPx : E.TargetPx;
                Fill = new ExitFill { ExecutionId = "x1", Price = px, TimeUtc = Utc(Now), CommissionUsd = 0.94, Source = source };
                Position = 0;
                Working.RemoveAt(source == ExitSource.StopLoss ? 0 : 1);
                if (!leaveOther) Working.Clear();
            }

            /// <summary>Hasta armado, con el OR 5000,5–5008,5.</summary>
            public World Armed()
            {
                To(Et(9, 46));
                Assert.Equal(LinkPhase.Ok, R.Phase);
                Assert.Equal(BotState.Armed, E.State);
                return this;
            }

            /// <summary>Long a las 09:50 en 5010: stop 5006, target 5017.</summary>
            public World InTrade()
            {
                Armed();
                Price = t => 5010;
                To(Et(9, 50, 30));
                Assert.Equal(BotState.InPosition, E.State);
                return this;
            }

            // -------- IRecoveryHost
            public void RefreshLink() { }
            public LinkState OrdersLink { get { return Orders; } }
            public LinkState PricesLink { get { return Prices; } }
            public AccountReading ReadAccount(Guid? uuid)
            {
                return new AccountReading
                {
                    Position = Position, StrategyPosition = StrategyPosition, Orders = Working.ToList(),
                    Settled = Settled
                };
            }
            public ExitFill FindExitFill(Guid uuid) { return Fill; }
            public void OnExitFillUsed(string id) { Fill = null; StrategyPosition = 0; }
            public bool IsTradingMinute(DateTime closeEt)
            {
                TimeSpan t = closeEt.TimeOfDay;
                return t <= new TimeSpan(17, 0, 0) || t > new TimeSpan(18, 0, 0);
            }
            public void CancelOrders()
            {
                Assert.Equal(LinkState.Connected, Orders);
                Sent.Add("Cancel");
                if (CancelWorks) Working.Clear();
            }
            public void ClosePosition(int position, bool managed)
            {
                Assert.Equal(LinkState.Connected, Orders);
                Assert.Equal(Position, position);
                Sent.Add("Close:" + position + (managed ? ":own" : ":account"));
                bool trade = E.Position == position;
                Position = 0;
                if (managed) StrategyPosition = 0;
                if (trade)
                    Fill = new ExitFill { ExecutionId = "c1", Price = Px, TimeUtc = Utc(Now), CommissionUsd = 0.94, Source = ExitSource.Engine };
            }
            public void RequestBars(DateTime fromEt, DateTime requestUtc)
            {
                BarRequests++;
                if (!FeedAnswers) { R.OnBars(requestUtc, null, "sin datos"); return; }
                var bars = _market.Values.Where(b => b.CloseEt > fromEt).ToList();
                if (_hasForming && Now.Second != 0) bars.Add(_forming); // el proveedor incluye la vela en formación
                R.OnBars(requestUtc, bars, null);
            }
            public void Log(string m) { Logs.Add(m); }
        }

        // ------------------------------------------------------------------ sin posición

        [Fact]
        public void Arranque_en_corte_verifica_y_opera_normal()
        {
            var w = new World();
            Assert.Equal(LinkPhase.Cut, w.R.Phase);
            Assert.True((w.E.Impediments & EntryImpediments.Link) != 0);
            w.InTrade();
            Assert.Equal(0, w.R.Guard.CutsToday);
            Assert.True(w.Bus.Signals.Single().Taken);
        }

        [Theory]
        [InlineData(20)]
        [InlineData(180)]
        public void Corte_sin_posicion_recupera_y_opera_la_senal_siguiente(int seconds)
        {
            var w = new World().Armed();
            w.Orders = w.Prices = LinkState.Down;
            w.To(w.Now.AddSeconds(seconds));
            Assert.Equal(LinkPhase.Cut, w.R.Phase);
            w.Orders = w.Prices = LinkState.Connected;
            w.To(Et(9, 54));
            Assert.Equal(LinkPhase.Ok, w.R.Phase);
            Assert.Equal(BotState.Armed, w.E.State);
            w.Price = t => 5010;
            w.To(Et(9, 55, 5));
            Assert.Equal(BotState.InPosition, w.E.State);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Corte_durante_el_OR_recalcula_igual_que_sin_corte(bool frozen)
        {
            var clean = new World().Armed();
            var w = new World();
            w.To(Et(9, 36, 20));
            if (!frozen) w.Orders = w.Prices = LinkState.Down;
            w.To(Et(9, 46, 10), frozen); // las tres velas del OR quedan afectadas
            w.Orders = w.Prices = LinkState.Connected;
            w.To(Et(9, 49));
            clean.To(Et(9, 49));
            Assert.Equal(LinkPhase.Ok, w.R.Phase);
            Assert.Equal(BotState.Armed, w.E.State);
            Assert.Equal(clean.E.OpeningRange.High, w.E.OpeningRange.High);
            Assert.Equal(clean.E.OpeningRange.Low, w.E.OpeningRange.Low);
            w.Price = clean.Price = t => 5010;
            w.To(Et(9, 50, 1));
            clean.To(Et(9, 50, 1));
            Assert.Equal(clean.Bus.Signals.Single().Filters.Vwap, w.Bus.Signals.Single().Filters.Vwap);
            Assert.Equal(clean.Bus.Signals.Single().Filters.VwapSlope, w.Bus.Signals.Single().Filters.VwapSlope);
        }

        [Fact]
        public void Tras_una_pausa_las_velas_que_llegan_antes_del_reloj_no_cierran_el_OR()
        {
            var w = new World();
            w.To(Et(9, 41, 20));
            w.To(Et(9, 46, 10), true);
            w.LateBar(Et(9, 45)); // sin 09:42–09:44: con ella sola el OR quedaría incompleto
            Assert.Equal(CutCause.Frozen, w.R.Guard.Cause);
            Assert.NotEqual(BotState.Done, w.E.State);
            w.To(Et(9, 49));
            Assert.Equal(BotState.Armed, w.E.State);
        }

        [Fact]
        public void Senal_durante_el_corte_no_se_persigue_ni_se_registra()
        {
            var w = new World().Armed();
            w.To(Et(9, 48));
            w.Prices = LinkState.Down;
            w.Price = t => 5010;
            w.To(Et(9, 50, 10));
            w.Prices = LinkState.Connected;
            w.To(Et(9, 54, 50));
            Assert.Equal(LinkPhase.Ok, w.R.Phase);
            Assert.Null(w.Entry);
            Assert.Empty(w.Bus.Signals);
        }

        [Fact]
        public void Feed_mudo_corta_y_vuelve()
        {
            var w = new World().Armed();
            w.Mute = true;
            w.To(Et(9, 48, 30));
            Assert.Equal(CutCause.MuteFeed, w.R.Guard.Cause);
            Assert.False(w.E.LinkOk);
            w.Mute = false;
            w.To(Et(9, 51));
            Assert.Equal(LinkPhase.Ok, w.R.Phase);
        }

        [Fact]
        public void Velas_corregidas_se_reenvian_sin_repetir_minutos()
        {
            var w = new World().Armed();
            w.Orders = w.Prices = LinkState.Down;
            w.To(Et(9, 49, 10));
            w.Orders = w.Prices = LinkState.Connected;
            w.To(Et(9, 53, 30));
            DateTime[] sent = w.Bus.Bars.Select(b => b.StartUtc).Where(t => t >= World.Utc(Et(9, 46))).ToArray();
            Assert.Equal(sent.Distinct().Count(), sent.Length);
            Assert.Equal(7, sent.Length); // inicios 09:46 … 09:52
        }

        [Fact]
        public void Velas_sin_recuperar_a_LastEntry_termina_el_dia_sin_bloquear()
        {
            var w = new World().Armed();
            w.FeedAnswers = false;
            w.Prices = LinkState.Down;
            w.To(Et(9, 47));
            w.Prices = LinkState.Connected;
            w.To(Et(10, 59, 59));
            Assert.Equal(BotState.Armed, w.E.State);
            w.To(Et(11, 0, 1));
            Assert.Equal(BotState.Done, w.E.State);
            Assert.Equal(StateReason.WindowClosed, w.E.Reason);
            Assert.Equal("Velas del corte sin recuperar", w.E.Detail);
        }

        [Fact]
        public void Tercer_corte_en_la_ventana_bloquea()
        {
            var w = new World().Armed();
            for (int i = 0; i < 3; i++)
            {
                Assert.NotEqual(BotState.Locked, w.E.State);
                w.Prices = LinkState.Down;
                w.To(w.Now.AddSeconds(5));
                w.Prices = LinkState.Connected;
                w.To(w.Now.AddSeconds(100));
            }
            Assert.Equal(BotState.Locked, w.E.State);
            Assert.Equal(StateReason.Disconnected, w.E.Reason);
        }

        [Fact]
        public void Filtro_que_falla_con_velas_corregidas_termina_el_dia()
        {
            var w = new World().Armed();
            // El mercado real tuvo un pico que el feed en vivo no mostró dentro del corte de las 09:46.
            w.Prices = LinkState.Down;
            w.To(Et(9, 46, 30));
            w.Prices = LinkState.Connected;
            w.E.OnBarsRecovered(new[] { new EtBar(Et(9, 45), 5008, 5030, 5007, 5008, 100) }, Et(9, 44), Et(9, 46));
            Assert.Equal(BotState.Done, w.E.State);
            Assert.Equal(StateReason.FilterFail, w.E.Reason);
        }

        [Fact]
        public void Planos_con_ordenes_activas_cancela_y_bloquea()
        {
            var w = new World().Armed();
            w.Orders = LinkState.Down;
            w.Working.Add(new ActiveOrder(ProtectionKind.Other, 0));
            w.To(w.Now.AddSeconds(10));
            w.Orders = LinkState.Connected;
            w.To(w.Now.AddSeconds(30));
            Assert.Equal(StateReason.OrderRejected, w.E.Reason);
            Assert.Contains("Cancel", w.Sent);
            Assert.Empty(w.Working);
        }

        [Fact]
        public void Posicion_interna_de_NT8_distinta_no_rearma()
        {
            var w = new World().Armed();
            w.Orders = LinkState.Down;
            w.StrategyPosition = 1;
            w.To(w.Now.AddSeconds(10));
            w.Orders = LinkState.Connected;
            w.To(Et(10, 5));
            Assert.NotEqual(LinkPhase.Ok, w.R.Phase);
            Assert.Equal(BotState.Armed, w.E.State);
        }

        // ------------------------------------------------------------------ con posición

        [Fact]
        public void Corte_total_con_posicion_retoma_en_sim()
        {
            var w = new World().InTrade();
            w.Orders = w.Prices = LinkState.Down;
            w.To(w.Now.AddSeconds(90));
            Assert.Equal(TradeLink.Held, w.E.TradeLink);
            w.Orders = w.Prices = LinkState.Connected;
            w.To(w.Now.AddSeconds(20));
            Assert.Equal(TradeLink.Live, w.E.TradeLink); // no espera a las velas
            Assert.Equal(BotState.InPosition, w.E.State);
            w.Price = t => 5014.25;                      // +1R ⇒ break-even
            w.To(w.Now.AddSeconds(2));
            Assert.Contains("MoveStop", w.Sent);
            Assert.DoesNotContain("Cancel", w.Sent);
        }

        [Fact]
        public void En_vivo_la_caida_de_ordenes_cierra_y_bloquea()
        {
            var w = new World(RunMode.Live).InTrade();
            w.Orders = w.Prices = LinkState.Down;
            w.To(w.Now.AddSeconds(5));
            w.Orders = w.Prices = LinkState.Connected;
            w.To(w.Now.AddSeconds(40));
            Assert.Equal(new[] { "Enter", "Cancel", "Close:1:own" }, w.Sent);
            Assert.Equal(StateReason.Disconnected, w.E.Reason);
            Assert.Equal(0, w.E.Position);
            Assert.Equal(ExitReason.RiskFlatten, w.Bus.Trades.Single().ExitReason);
        }

        [Fact]
        public void En_vivo_un_corte_solo_de_datos_mantiene_el_trade()
        {
            var w = new World(RunMode.Live).InTrade();
            w.Prices = LinkState.Down;
            w.To(w.Now.AddSeconds(120));
            Assert.Equal(TradeLink.ClockOnly, w.E.TradeLink);
            w.Prices = LinkState.Connected;
            w.To(w.Now.AddSeconds(5));
            Assert.Equal(TradeLink.Live, w.E.TradeLink);
            Assert.Equal(new[] { "Enter" }, w.Sent);
        }

        [Fact]
        public void Sin_precio_el_time_stop_sale_por_reloj()
        {
            var w = new World().InTrade();
            w.Prices = LinkState.Down;
            w.To(Et(10, 49, 50));
            Assert.Equal(BotState.InPosition, w.E.State);
            w.To(Et(10, 51));
            Assert.Contains("Exit:TimeStop", w.Sent);
        }

        [Fact]
        public void Salida_pedida_con_ordenes_caidas_espera_la_comprobacion()
        {
            var w = new World().InTrade();
            w.Orders = LinkState.Down;
            w.To(w.Now.AddSeconds(5));
            w.Apply(w.E.OnControl(ControlCommand.Lock));
            w.To(w.Now.AddSeconds(5));
            Assert.Equal(new[] { "Enter" }, w.Sent);
            w.Orders = LinkState.Connected;
            w.To(w.Now.AddSeconds(14));
            Assert.Equal(new[] { "Enter" }, w.Sent);
            w.To(w.Now.AddSeconds(4));
            Assert.Equal("Exit:Manual", w.Sent.Last());
            Assert.Equal(StateReason.ManualLock, w.E.Reason);
        }

        [Fact]
        public void Riesgo_superado_al_volver_cierra_con_su_motivo()
        {
            var w = new World().InTrade();
            w.Apply(w.E.OnTick(5010, w.Now, 500));
            w.Orders = w.Prices = LinkState.Down;
            w.To(w.Now.AddSeconds(5));
            var cmds = w.E.OnTradeResumed(5009, w.Now, 340); // piso de equity 350
            Assert.Equal(StateReason.EquityFloor, w.E.Reason);
            Assert.Equal(EngineCommandKind.Exit, cmds.Single().Kind);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Stop_ejecutado_durante_el_corte_registra_y_sigue(bool leftover)
        {
            var w = new World().InTrade();
            w.Orders = w.Prices = LinkState.Down;
            w.Price = t => 5005;
            w.To(w.Now.AddSeconds(5));
            w.BrokerFill(ExitSource.StopLoss, leftover);
            w.To(w.Now.AddSeconds(30));
            w.Orders = w.Prices = LinkState.Connected;
            w.To(Et(9, 54));
            Assert.Equal(ExitReason.Stop, w.Bus.Trades.Single().ExitReason);
            Assert.Equal(BotState.Armed, w.E.State);
            Assert.Equal(LinkPhase.Ok, w.R.Phase);
            Assert.Equal(leftover ? 1 : 0, w.Sent.Count(x => x == "Cancel"));
        }

        [Fact]
        public void Cuenta_plana_sin_ejecucion_cuenta_menos_1R_y_bloquea()
        {
            var w = new World().InTrade();
            w.Orders = LinkState.Down;
            w.To(w.Now.AddSeconds(5));
            w.BrokerFill(ExitSource.StopLoss, false);
            w.Fill = null;
            w.Orders = LinkState.Connected;
            w.To(w.Now.AddSeconds(40));
            Assert.Equal(StateReason.Disconnected, w.E.Reason);
            Assert.Equal(0, w.E.Position);
            Assert.Empty(w.Bus.Trades);
            Assert.True(w.E.RealizedTodayUsd < -15);
        }

        [Fact]
        public void Posicion_inversa_cierra_solo_lo_que_hay_en_la_cuenta()
        {
            var w = new World().InTrade();
            w.Orders = LinkState.Down;
            w.To(w.Now.AddSeconds(5));
            w.Position = -1;
            w.Working.Clear();
            w.Orders = LinkState.Connected;
            w.To(w.Now.AddSeconds(40));
            Assert.Equal(StateReason.OrderRejected, w.E.Reason);
            Assert.Equal("Close:-1:account", w.Sent.Last());
            Assert.Equal(0, w.Position);
        }

        [Fact]
        public void Entrada_sin_confirmar_cancela_y_bloquea()
        {
            var w = new World().Armed();
            w.AutoFill = false;
            w.Price = t => 5010;
            w.To(Et(9, 50));
            Assert.True(w.E.HasPendingEntry);
            w.Working.Add(new ActiveOrder(ProtectionKind.Other, 0));
            w.Orders = LinkState.Down;
            w.To(w.Now.AddSeconds(5));
            w.Orders = LinkState.Connected;
            w.To(w.Now.AddSeconds(30));
            Assert.Equal(StateReason.Disconnected, w.E.Reason);
            Assert.False(w.E.HasPendingEntry);
            Assert.Empty(w.Working);
        }

        [Fact]
        public void Entrada_que_se_llena_despues_del_bloqueo_se_cierra()
        {
            var w = new World(RunMode.Live).InTrade();
            w.Orders = LinkState.Down;
            w.To(w.Now.AddSeconds(5));
            w.Orders = LinkState.Connected;
            w.To(Et(9, 54));
            Assert.Equal(LinkPhase.Ok, w.R.Phase);
            w.Position = 1;
            w.To(w.Now.AddSeconds(10));
            Assert.Equal(0, w.Position);
            Assert.Equal("Close:1:account", w.Sent.Last());
            Assert.Equal(BotState.Locked, w.E.State);
        }

        [Fact]
        public void Plazo_vencido_con_enlace_intermitente_bloquea_sin_enviar_ordenes()
        {
            var w = new World().InTrade();
            w.Orders = LinkState.Down;
            w.To(w.Now.AddSeconds(5));
            for (int i = 0; i < 5; i++) // nunca 15 s estable
            {
                w.Orders = LinkState.Connected;
                w.To(w.Now.AddSeconds(8));
                w.Orders = LinkState.Down;
                w.To(w.Now.AddSeconds(4));
            }
            w.To(w.Now.AddSeconds(2));
            Assert.Equal(StateReason.Disconnected, w.E.Reason); // vence aunque no haya enlace
            Assert.Equal(new[] { "Enter" }, w.Sent);
            w.Orders = LinkState.Connected;
            w.To(w.Now.AddSeconds(8)); // el cierre no espera los 15 s
            Assert.Equal(0, w.Position);
        }

        [Fact]
        public void Verificacion_en_curso_a_las_1550_cierra_directo_sin_bloquear()
        {
            var w = new World();
            w.Armed();
            w.To(Et(10, 0));
            w.Price = t => 5010;
            w.To(Et(10, 5, 5));
            w.Orders = w.Prices = LinkState.Down;
            w.To(Et(15, 49, 58));
            w.Orders = w.Prices = LinkState.Connected;
            w.To(Et(15, 50, 10));
            Assert.Equal(0, w.Position);
            Assert.Equal(ExitReason.FlatEod, w.Bus.Trades.Single().ExitReason);
            Assert.Equal(BotState.Done, w.E.State);
        }

        [Fact]
        public void Cancelacion_que_no_termina_agota_el_presupuesto_y_pide_ATI()
        {
            var w = new World(RunMode.Live).InTrade();
            w.CancelWorks = false;
            w.Orders = LinkState.Down;
            w.To(w.Now.AddSeconds(5));
            w.Orders = LinkState.Connected;
            w.To(w.Now.AddSeconds(90));
            Assert.Contains("ATI", w.E.Detail);
            Assert.DoesNotContain(w.Sent, x => x.StartsWith("Close"));
            int sent = w.Sent.Count;
            w.To(w.Now.AddSeconds(60));
            Assert.Equal(sent, w.Sent.Count);
            // Alguien cierra por ATI: el motor queda plano y el bloqueo sigue.
            w.Position = w.StrategyPosition = 0;
            w.Working.Clear();
            w.To(w.Now.AddSeconds(10));
            Assert.Equal(0, w.E.Position);
            Assert.Equal(BotState.Locked, w.E.State);
        }

        [Fact]
        public void Una_lectura_a_medio_actualizar_no_bloquea()
        {
            var w = new World().InTrade();
            w.Prices = LinkState.Down;
            w.To(w.Now.AddSeconds(3));
            w.Position = 0; // un solo ciclo
            w.To(w.Now.AddSeconds(1));
            w.Position = 1;
            w.To(w.Now.AddSeconds(5));
            Assert.Equal(BotState.InPosition, w.E.State);
        }

        [Fact]
        public void Equity_desconocido_durante_el_corte_no_bloquea()
        {
            var w = new World().InTrade();
            w.Prices = LinkState.Down;
            w.To(w.Now.AddSeconds(30));
            Assert.Equal(BotState.InPosition, w.E.State);
            Assert.Equal(StateReason.None, w.E.Reason);
        }

        [Fact]
        public void Vela_recuperada_cuenta_para_MAE_y_MFE()
        {
            var w = new World().InTrade();
            w.Orders = w.Prices = LinkState.Down;
            w.Price = t => t < Et(9, 52, 30) ? 5013 : 5010;
            w.To(Et(9, 53, 10));
            w.Orders = w.Prices = LinkState.Connected;
            w.To(Et(9, 55, 30));
            Assert.Equal(LinkPhase.Ok, w.R.Phase);
            w.Apply(w.E.OnControl(ControlCommand.Lock));
            Assert.Equal(3, w.Bus.Trades.Single().Mfe);
        }
    }
}
