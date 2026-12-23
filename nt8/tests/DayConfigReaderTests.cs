using System;
using System.IO;
using System.Text;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class DayConfigReaderTests
    {
        private static readonly DateTime Session = new DateTime(2027, 1, 12);

        private const string ValidJson =
            "{\"date_et\":\"2027-01-12\",\"mode\":\"TRADE\",\"instrument\":\"MES 03-27\",\"news_block_windows\":[\"09:58-10:05\"]," +
            "\"daily_loss_usd\":50,\"weekly_loss_usd\":100,\"equity_floor_usd\":350,\"version\":\"1.2.0\"}";

        private static DayConfigResult Parse(string json)
        {
            return DayConfigReader.Parse(json, Session);
        }

        private static string With(string field, string rawValue)
        {
            // Reemplaza el valor de un campo en ValidJson (los valores no contienen ',' salvo el arreglo, que va al final de su par).
            int k = ValidJson.IndexOf("\"" + field + "\":", StringComparison.Ordinal);
            int start = k + field.Length + 3;
            int end = field == "news_block_windows" ? ValidJson.IndexOf(']', start) + 1 : ValidJson.IndexOfAny(new[] { ',', '}' }, start);
            return ValidJson.Substring(0, start) + rawValue + ValidJson.Substring(end);
        }

        private static void AssertInvalid(DayConfigResult r, string fragment)
        {
            Assert.Equal(DayConfigStatus.Invalid, r.Status);
            Assert.Null(r.Config);
            Assert.StartsWith("day_config: ", r.Error);
            Assert.Contains(fragment, r.Error);
            Assert.True(r.Error.Length <= 200);
        }

        [Fact]
        public void Valido_tipado()
        {
            DayConfigResult r = Parse(ValidJson);
            Assert.Equal(DayConfigStatus.Valid, r.Status);
            Assert.Null(r.Error);
            DayConfig c = r.Config;
            Assert.Equal(new DateTime(2027, 1, 12), c.DateEt);
            Assert.True(c.TradeMode);
            Assert.Equal("MES 03-27", c.Instrument);
            Assert.True(c.NewsBlock.IsBlocked(new TimeSpan(10, 0, 0)));
            Assert.False(c.NewsBlock.IsBlocked(new TimeSpan(10, 5, 0)));
            Assert.Equal(50, c.DailyLossUsd);
            Assert.Equal(100, c.WeeklyLossUsd);
            Assert.Equal(350, c.EquityFloorUsd);
            Assert.Equal("1.2.0", c.Version);
        }

        [Theory]
        [InlineData(50, 100, 350, 50, 100, 350)]    // iguales
        [InlineData(5000, 1000, 0.01, 50, 100, 350)] // config floja ⇒ manda el parámetro
        [InlineData(30, 80, 400, 30, 80, 400)]       // config más estricta ⇒ manda la config
        public void Day_config_solo_endurece_el_riesgo(double daily, double weekly, double floor, double effDaily, double effWeekly, double effFloor)
        {
            string json = With("equity_floor_usd", floor.ToString(System.Globalization.CultureInfo.InvariantCulture));
            json = json.Replace("\"daily_loss_usd\":50", "\"daily_loss_usd\":" + daily.ToString(System.Globalization.CultureInfo.InvariantCulture))
                       .Replace("\"weekly_loss_usd\":100", "\"weekly_loss_usd\":" + weekly.ToString(System.Globalization.CultureInfo.InvariantCulture));
            DayConfigResult r = Parse(json);
            Assert.Equal(DayConfigStatus.Valid, r.Status);
            Assert.Equal(effDaily, r.Config.EffectiveDailyLossUsd(50));
            Assert.Equal(effWeekly, r.Config.EffectiveWeeklyLossUsd(100));
            Assert.Equal(effFloor, r.Config.EffectiveEquityFloorUsd(350));
        }

        [Fact]
        public void Session_con_hora_compara_solo_fecha()
        {
            Assert.Equal(DayConfigStatus.Valid, DayConfigReader.Parse(ValidJson, new DateTime(2027, 1, 12, 9, 15, 0)).Status);
        }

        [Theory]
        [InlineData("trade_con_noticia.json", "2027-01-12", true)]
        [InlineData("no_trade_fomc.json", "2027-01-27", false)]
        public void Ejemplos_del_contrato_son_validos(string file, string date, bool trade)
        {
            DayConfigResult r = DayConfigReader.Load(RepoPaths.Example("day_config", file), DateTime.Parse(date));
            Assert.Equal(DayConfigStatus.Valid, r.Status);
            Assert.Equal(trade, r.Config.TradeMode);
        }

        [Fact]
        public void Lista_vacia_es_sin_bloqueos()
        {
            DayConfigResult r = Parse(With("news_block_windows", "[]"));
            Assert.Equal(DayConfigStatus.Valid, r.Status);
            Assert.Empty(r.Config.NewsBlock.Windows);
        }

        [Fact]
        public void Date_et_futuro_es_invalido()
        {
            AssertInvalid(DayConfigReader.Parse(ValidJson, new DateTime(2027, 1, 11)), "posterior al día de sesión");
        }

        [Fact]
        public void Date_et_anterior_cuenta_como_ausente_y_no_expone_valores()
        {
            DayConfigResult r = DayConfigReader.Parse(ValidJson, new DateTime(2027, 1, 13));
            Assert.Equal(DayConfigStatus.Stale, r.Status);
            Assert.Null(r.Config);
        }

        [Fact]
        public void Date_et_anterior_con_otro_error_es_invalido()
        {
            AssertInvalid(DayConfigReader.Parse(With("daily_loss_usd", "0"), new DateTime(2027, 1, 13)), "daily_loss_usd");
        }

        [Theory]
        [InlineData("\"2.0.0\"", "major")]
        [InlineData("\"0.9.0\"", "major")]
        [InlineData("\"1.2\"", "semver")]
        [InlineData("1", "semver")]
        public void Version(string raw, string fragment)
        {
            AssertInvalid(Parse(With("version", raw)), fragment);
        }

        [Fact]
        public void Version_minor_mas_nueva_se_acepta()
        {
            Assert.Equal(DayConfigStatus.Valid, Parse(With("version", "\"1.9.3\"")).Status);
        }

        [Theory]
        [InlineData("date_et", "\"2027-02-30\"", "date_et")]
        [InlineData("date_et", "\"2027-1-12\"", "date_et")]
        [InlineData("mode", "\"trade\"", "mode")]
        [InlineData("instrument", "\"MES 01-27\"", "instrument")]
        [InlineData("instrument", "null", "instrument")]
        [InlineData("news_block_windows", "\"09:58-10:05\"", "arreglo")]
        [InlineData("news_block_windows", "[\"9:58-10:05\"]", "formato")]
        [InlineData("news_block_windows", "[\"10:05-09:58\"]", "inicio >= fin")]
        [InlineData("news_block_windows", "[\"09:58-10:05\",\"10:00-10:10\"]", "solapadas")]
        [InlineData("news_block_windows", "[\"09:58-10:05\",\"09:58-10:05\"]", "repetidos")]
        [InlineData("news_block_windows", "[1]", "no es texto")]
        [InlineData("daily_loss_usd", "0", "daily_loss_usd")]
        [InlineData("daily_loss_usd", "-50", "daily_loss_usd")]
        [InlineData("daily_loss_usd", "\"50\"", "daily_loss_usd")]
        [InlineData("weekly_loss_usd", "true", "weekly_loss_usd")]
        [InlineData("equity_floor_usd", "null", "equity_floor_usd")]
        public void Campo_invalido(string field, string raw, string fragment)
        {
            AssertInvalid(Parse(With(field, raw)), fragment);
        }

        [Fact]
        public void Campo_extra_o_faltante()
        {
            AssertInvalid(Parse(ValidJson.Replace("}", ",\"extra\":1}")), "no permitido");
            AssertInvalid(Parse(ValidJson.Replace(",\"equity_floor_usd\":350", "")), "falta");
        }

        [Theory]
        [InlineData("")]
        [InlineData("[]")]
        [InlineData("{")]
        [InlineData("{\"date_et\":\"2027-01-12\",\"date_et\":\"2027-01-12\"}")]
        public void Json_invalido(string json)
        {
            Assert.Equal(DayConfigStatus.Invalid, Parse(json).Status);
        }

        [Fact]
        public void Parametro_NewsBlockWindows_con_digitos_unicode_no_lanza()
        {
            NewsBlock nb;
            string error;
            Assert.False(NewsBlock.TryParse("0\u0669:58-10:05", out nb, out error));
            Assert.False(NewsBlock.TryParse("09:58-10:05\n", out nb, out error));
        }

        [Fact]
        public void Archivo_inexistente_es_missing()
        {
            using (var dir = new TempDir())
            {
                DayConfigResult r = DayConfigReader.Load(dir.File("day_config.json"), Session);
                Assert.Equal(DayConfigStatus.Missing, r.Status);
                Assert.Null(r.Error);
            }
        }

        [Fact]
        public void Directorio_inexistente_es_invalido_no_missing()
        {
            using (var dir = new TempDir())
            {
                DayConfigResult r = DayConfigReader.Load(Path.Combine(dir.Path, "x", "day_config.json"), Session);
                AssertInvalid(r, "directorio");
                Assert.DoesNotContain(dir.Path, r.Error);
            }
        }

        [Theory]
        [InlineData("news_block_windows", "[\"0\u0669:58-10:05\"]")]       // dígito árabe-índico
        [InlineData("news_block_windows", "[\"\u0660\u0669:58-10:05\"]")]
        [InlineData("news_block_windows", "[\"09:58-10:05\\n\"]")]        // \n final
        [InlineData("instrument", "\"MES 03-27\\n\"")]
        [InlineData("version", "\"1.2.0\\n\"")]
        [InlineData("date_et", "\"2027-01-12\\n\"")]
        [InlineData("date_et", "\"\u0662027-01-12\"")]
        [InlineData("instrument", "\"MES 03-2\\ud800\"")]               // surrogate suelto
        public void Patrones_con_semantica_del_schema_sin_excepcion(string field, string raw)
        {
            Assert.Equal(DayConfigStatus.Invalid, Parse(With(field, raw)).Status);
        }

        [Fact]
        public void Archivo_valido_desde_disco()
        {
            using (var dir = new TempDir())
            {
                File.WriteAllBytes(dir.File("day_config.json"), new UTF8Encoding(false).GetBytes(ValidJson));
                Assert.Equal(DayConfigStatus.Valid, DayConfigReader.Load(dir.File("day_config.json"), Session).Status);
            }
        }

        [Fact]
        public void Archivo_con_bom_utf8_invalido_o_grande_es_invalido_sin_ruta()
        {
            using (var dir = new TempDir())
            {
                string p = dir.File("day_config.json");
                File.WriteAllBytes(p, new UTF8Encoding(true).GetPreamble());
                File.AppendAllText(p, ValidJson);
                DayConfigResult r = DayConfigReader.Load(p, Session);
                AssertInvalid(r, "BOM");
                Assert.DoesNotContain(dir.Path, r.Error);

                File.WriteAllBytes(p, new byte[] { 0x7B, 0xC3, 0x28, 0x7D });
                AssertInvalid(DayConfigReader.Load(p, Session), "UTF-8");

                File.WriteAllText(p, ValidJson + new string(' ', DayConfigReader.MaxBytes));
                AssertInvalid(DayConfigReader.Load(p, Session), "bytes");
            }
        }

        [Fact]
        public void Archivo_bloqueado_reintenta_y_luego_es_invalido()
        {
            using (var dir = new TempDir())
            {
                string p = dir.File("day_config.json");
                File.WriteAllText(p, ValidJson);
                // FileShare.None: en Windows la lectura falla con IOException (sharing violation).
                // En Linux/.NET el bloqueo es consultivo; ahí solo se verifica que no lance.
                using (new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    DayConfigResult r = DayConfigReader.Load(p, Session, 2, 1);
                    if (Path.DirectorySeparatorChar == '\\')
                        AssertInvalid(r, "en uso");
                    else
                        Assert.NotEqual(DayConfigStatus.Missing, r.Status);
                }
            }
        }

        [Fact]
        public void Ruta_vacia_es_invalida()
        {
            Assert.Equal(DayConfigStatus.Invalid, DayConfigReader.Load("", Session).Status);
            Assert.Equal(DayConfigStatus.Invalid, DayConfigReader.Load(null, Session).Status);
        }
    }
}
