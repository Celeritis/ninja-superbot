using System;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class BusRowsTests
    {
        internal static readonly Guid SignalId = new Guid("7e1a9c3b-5d2f-4a60-b8e4-1c9d0f7a2b35");
        internal static readonly Guid TradeId = new Guid("c2b7f5d4-1e3a-4b9c-8d27-6a0f9e3b5c71");

        internal static DateTime Utc(int y, int mo, int d, int h, int mi, int s = 0, int ms = 0)
        {
            return new DateTime(y, mo, d, h, mi, s, ms, DateTimeKind.Utc);
        }

        internal static SignalFilters Filters()
        {
            SignalFilters f;
            string error;
            Assert.True(SignalFilters.TryCreate(6021.0, 6019.5, 6009.5, 6015.42, 0.84, 1.6, 5, false, out f, out error), error);
            return f;
        }

        // ---------- bars_1m ----------

        [Fact]
        public void Bar_ts_es_inicio_de_vela_cierre_menos_un_minuto()
        {
            BarRow row;
            string error;
            // NT8 sella la vela 14:30–14:31 UTC con 14:31 (cierre).
            Assert.True(BarRow.TryCreate("MES 03-27", Utc(2027, 1, 12, 14, 31), 6012.25, 6015.5, 6011.0, 6014.75, 4821, out row, out error), error);
            Assert.Equal(Utc(2027, 1, 12, 14, 30), row.StartUtc);
            Assert.Equal("MES 03-27,2027-01-12T14:30:00Z,6012.25,6015.5,6011,6014.75,4821", row.ToCsv());
        }

        [Fact]
        public void Bar_rechaza_kind_no_utc_y_minuto_no_exacto()
        {
            BarRow row;
            string error;
            Assert.False(BarRow.TryCreate("MES 03-27", new DateTime(2027, 1, 12, 9, 31, 0, DateTimeKind.Unspecified), 1, 1, 1, 1, 0, out row, out error));
            Assert.False(BarRow.TryCreate("MES 03-27", Utc(2027, 1, 12, 14, 31, 5), 1, 1, 1, 1, 0, out row, out error));
            Assert.Null(row);
        }

        [Theory]
        [InlineData("MES 03-27", 10.0, 10.25, 9.75, 10.0, 0L, true)]
        [InlineData("MES 01-27", 10.0, 10.25, 9.75, 10.0, 0L, false)]  // no trimestral
        [InlineData("ES 03-27", 10.0, 10.25, 9.75, 10.0, 0L, false)]
        [InlineData("MES 03-27", 10.1, 10.25, 9.75, 10.0, 0L, false)]  // no múltiplo de tick
        [InlineData("MES 03-27", 10.0, 9.75, 9.5, 10.0, 0L, false)]    // h < max(o,c)
        [InlineData("MES 03-27", 10.0, 10.25, 10.25, 10.0, 0L, false)] // l > min(o,c)
        [InlineData("MES 03-27", 10.0, 10.25, 9.75, 10.0, -1L, false)]
        [InlineData("MES 03-27", 0.0, 10.25, 0.0, 10.0, 0L, false)]    // precio no positivo
        [InlineData("MES 03-27\n", 10.0, 10.25, 9.75, 10.0, 0L, false)] // \n final
        [InlineData("MES 03-2\u0667", 10.0, 10.25, 9.75, 10.0, 0L, false)] // dígito Unicode
        public void Bar_validacion(string instrument, double o, double h, double l, double c, long v, bool ok)
        {
            BarRow row;
            string error;
            Assert.Equal(ok, BarRow.TryCreate(instrument, Utc(2027, 1, 12, 14, 31), o, h, l, c, v, out row, out error));
            Assert.Equal(ok, error == null);
        }

        // ---------- signals ----------

        [Fact]
        public void Signal_tomada_csv_con_filters_json_entre_comillas()
        {
            SignalRow row;
            string error;
            Assert.True(SignalRow.TryCreate(SignalId, Utc(2027, 1, 12, 14, 50), Direction.Long, true, null, Filters(),
                                            RunMode.Sim, "0.1.0", out row, out error), error);
            Assert.Equal(
                "7e1a9c3b-5d2f-4a60-b8e4-1c9d0f7a2b35,2027-01-12T14:50:00Z,LONG,true,," +
                "\"{\"\"close\"\":6021,\"\"orh\"\":6019.5,\"\"orl\"\":6009.5,\"\"vwap\"\":6015.42,\"\"vwap_slope\"\":0.84," +
                "\"\"room_r\"\":1.6,\"\"stop_pts\"\":5,\"\"in_news_block\"\":false}\",sim,0.1.0",
                row.ToCsv());
        }

        [Fact]
        public void Signal_rechazada_lleva_reject_reason()
        {
            SignalRow row;
            string error;
            Assert.True(SignalRow.TryCreate(SignalId, Utc(2027, 1, 12, 15, 0), Direction.Short, false, RejectReason.NewsBlock,
                                            Filters(), RunMode.Live, "1.0.0", out row, out error), error);
            Assert.Contains(",SHORT,false,NEWS_BLOCK,", row.ToCsv());
        }

        [Fact]
        public void Signal_taken_y_reject_son_excluyentes()
        {
            SignalRow row;
            string error;
            Assert.False(SignalRow.TryCreate(SignalId, Utc(2027, 1, 12, 14, 50), Direction.Long, true, RejectReason.Room,
                                             Filters(), RunMode.Sim, "0.1.0", out row, out error));
            Assert.False(SignalRow.TryCreate(SignalId, Utc(2027, 1, 12, 14, 50), Direction.Long, false, null,
                                             Filters(), RunMode.Sim, "0.1.0", out row, out error));
        }

        [Fact]
        public void Signal_ts_debe_ser_cierre_5m()
        {
            SignalRow row;
            string error;
            Assert.False(SignalRow.TryCreate(SignalId, Utc(2027, 1, 12, 14, 51), Direction.Long, true, null,
                                             Filters(), RunMode.Sim, "0.1.0", out row, out error));
        }

        [Fact]
        public void Signal_rechaza_uuid_no_v4_y_semver_invalido()
        {
            SignalRow row;
            string error;
            var v1 = new Guid("7e1a9c3b-5d2f-1a60-b8e4-1c9d0f7a2b35");
            Assert.False(SignalRow.TryCreate(v1, Utc(2027, 1, 12, 14, 50), Direction.Long, true, null,
                                             Filters(), RunMode.Sim, "0.1.0", out row, out error));
            Assert.False(SignalRow.TryCreate(SignalId, Utc(2027, 1, 12, 14, 50), Direction.Long, true, null,
                                             Filters(), RunMode.Sim, "v0.1", out row, out error));
            Assert.False(SignalRow.TryCreate(SignalId, Utc(2027, 1, 12, 14, 50), Direction.Long, true, null,
                                             Filters(), RunMode.Sim, "0.1.0\n", out row, out error));
            Assert.False(SignalRow.TryCreate(SignalId, Utc(2027, 1, 12, 14, 50), Direction.Long, true, null,
                                             null, RunMode.Sim, "0.1.0", out row, out error));
        }

        [Fact]
        public void Guid_NewGuid_es_v4()
        {
            for (int i = 0; i < 100; i++)
                Assert.True(BusFormat.IsUuidV4(Guid.NewGuid()));
        }

        [Fact]
        public void Filters_validacion()
        {
            SignalFilters f;
            string error;
            Assert.False(SignalFilters.TryCreate(6021.1, 6019.5, 6009.5, 1, 0, 1, 5, false, out f, out error));
            Assert.False(SignalFilters.TryCreate(6021.0, 6019.5, 6009.5, double.NaN, 0, 1, 5, false, out f, out error));
            Assert.False(SignalFilters.TryCreate(6021.0, 6019.5, 6009.5, 1, 0, 1, 0, false, out f, out error));
        }

        // ---------- trades ----------

        private static bool Trade(out TradeRow row, double? target = 6030.25, double rPts = 5, double mae = 1.75,
                                  double fees = 1.24, DateTime? exit = null)
        {
            string error;
            return TradeRow.TryCreate(TradeId, SignalId, Direction.Long, Utc(2027, 1, 12, 14, 50, 0, 120), 6021.25,
                                      exit ?? Utc(2027, 1, 12, 15, 14, 37, 480), 6030.25, 6016.25, target, rPts, mae, 9, 1,
                                      fees, ExitReason.Target, RunMode.Sim, "0.1.0", out row, out error);
        }

        [Fact]
        public void Trade_csv_igual_al_ejemplo_del_contrato()
        {
            TradeRow row;
            Assert.True(Trade(out row));
            Assert.Equal(
                "c2b7f5d4-1e3a-4b9c-8d27-6a0f9e3b5c71,7e1a9c3b-5d2f-4a60-b8e4-1c9d0f7a2b35,LONG," +
                "2027-01-12T14:50:00.120Z,6021.25,2027-01-12T15:14:37.480Z,6030.25,6016.25,6030.25,5,1.75,9,1,1.24,TARGET,sim,0.1.0",
                row.ToCsv());
        }

        [Fact]
        public void Trade_target_null_es_campo_vacio()
        {
            TradeRow row;
            Assert.True(Trade(out row, target: null));
            Assert.Contains(",6016.25,,5,", row.ToCsv());
        }

        [Fact]
        public void Trade_rechaza_mas_de_dos_decimales_y_negativos()
        {
            TradeRow row;
            Assert.False(Trade(out row, fees: 1.245));
            Assert.False(Trade(out row, mae: -0.25));
            Assert.False(Trade(out row, rPts: 0));
            Assert.False(Trade(out row, rPts: 5.001));
        }

        [Fact]
        public void Trade_rechaza_salida_anterior_a_entrada()
        {
            TradeRow row;
            Assert.False(Trade(out row, exit: Utc(2027, 1, 12, 14, 49)));
        }

        // ---------- heartbeat ----------

        [Fact]
        public void Heartbeat_done_config_invalid_json()
        {
            Heartbeat hb;
            string error;
            Assert.True(Heartbeat.TryCreate(Utc(2027, 1, 14, 14, 20, 10), BotState.Done, 0, null, 0, true, "0.1.0",
                                            StateReason.ConfigInvalid, "news_block_windows \"x\"", out hb, out error), error);
            Assert.Equal(
                "{\"ts\":\"2027-01-14T14:20:10.000Z\",\"state\":\"DONE\",\"position\":0,\"avg_px\":null,\"daily_pnl\":0," +
                "\"connected\":true,\"strategy_version\":\"0.1.0\",\"state_reason\":\"CONFIG_INVALID\"," +
                "\"state_detail\":\"news_block_windows \\\"x\\\"\"}",
                hb.ToJson());
        }

        [Fact]
        public void Heartbeat_en_posicion()
        {
            Heartbeat hb;
            string error;
            Assert.True(Heartbeat.TryCreate(Utc(2027, 1, 14, 15, 0), BotState.InPosition, -1, 6010.25, -12.5, true, "0.1.0",
                                            StateReason.None, null, out hb, out error), error);
            Assert.Contains("\"position\":-1,\"avg_px\":6010.25,\"daily_pnl\":-12.5", hb.ToJson());
            Assert.EndsWith("\"state_reason\":null,\"state_detail\":null}", hb.ToJson());
        }

        [Theory]
        [InlineData(BotState.Done, StateReason.None, true)]
        [InlineData(BotState.Done, StateReason.DailyLoss, true)]
        [InlineData(BotState.Locked, StateReason.Winner, true)]
        [InlineData(BotState.Locked, StateReason.None, true)]
        [InlineData(BotState.Armed, StateReason.ManualLock, true)]
        [InlineData(BotState.Done, StateReason.MaxTrades, false)]
        [InlineData(BotState.Locked, StateReason.ManualLock, false)]
        [InlineData(BotState.Armed, StateReason.None, false)]
        public void Heartbeat_reglas_de_state_reason(BotState state, StateReason reason, bool rejected)
        {
            Heartbeat hb;
            string error;
            bool ok = Heartbeat.TryCreate(Utc(2027, 1, 14, 15, 0), state, 0, null, 0, true, "0.1.0", reason, null, out hb, out error);
            Assert.Equal(!rejected, ok);
        }

        [Fact]
        public void Heartbeat_avg_px_y_position_coherentes()
        {
            Heartbeat hb;
            string error;
            Assert.False(Heartbeat.TryCreate(Utc(2027, 1, 14, 15, 0), BotState.Armed, 0, 6010.25, 0, true, "0.1.0", StateReason.None, null, out hb, out error));
            Assert.False(Heartbeat.TryCreate(Utc(2027, 1, 14, 15, 0), BotState.InPosition, 1, null, 0, true, "0.1.0", StateReason.None, null, out hb, out error));
        }

        [Fact]
        public void Heartbeat_detalle_sin_motivo_se_rechaza_vacio_es_null_y_largo_se_recorta()
        {
            Heartbeat hb;
            string error;
            Assert.False(Heartbeat.TryCreate(Utc(2027, 1, 14, 15, 0), BotState.Armed, 0, null, 0, true, "0.1.0", StateReason.None, "x", out hb, out error));
            Assert.True(Heartbeat.TryCreate(Utc(2027, 1, 14, 15, 0), BotState.Armed, 0, null, 0, true, "0.1.0", StateReason.None, "", out hb, out error));
            Assert.Null(hb.StateDetail);
            Assert.True(Heartbeat.TryCreate(Utc(2027, 1, 14, 15, 0), BotState.Locked, 0, null, 0, false, "0.1.0", StateReason.Disconnected,
                                            new string('a', 199) + "\U0001F600", out hb, out error));
            Assert.Equal(199, hb.StateDetail.Length); // no parte el par sustituto
            Assert.True(Heartbeat.TryCreate(Utc(2027, 1, 14, 15, 0), BotState.Done, 0, null, 0, true, "0.1.0", StateReason.ConfigInvalid,
                                            "a\ud800b\udc00c\U0001F600", out hb, out error));
            Assert.Equal("a?b?c\U0001F600", hb.StateDetail);
        }
    }
}
