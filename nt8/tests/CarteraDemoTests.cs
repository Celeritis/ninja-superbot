using System;
using System.Collections.Generic;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class CarteraDemoTests
    {
        private static readonly DateTime T0 = new DateTime(2027, 1, 4, 15, 0, 0, DateTimeKind.Utc);

        private static Dictionary<string, double> Values(double a, double b, double c)
        {
            return new Dictionary<string, double> { { "SimCartera1", a }, { "SimCartera2", b }, { "SimCartera3", c } };
        }

        [Fact]
        public void Mide_la_caida_de_las_tres_cuentas_juntas_desde_el_maximo()
        {
            var g = new PortfolioGuard();
            Assert.True(g.Update(T0, Values(100000, 50000, 100000)));
            Assert.Equal(0, g.Result);
            g.Update(T0.AddMinutes(1), Values(110000, 50000, 100000));
            g.Update(T0.AddMinutes(2), Values(110000, 50000, 100000));
            g.Update(T0.AddMinutes(3), Values(105000, 52000, 98000));
            Assert.Equal(5000, g.Result);
            Assert.Equal(10000, g.Peak);
            Assert.Equal(0.02, g.Drop, 10);
            Assert.Equal(PortfolioStatus.Active, g.Status);
        }

        [Fact]
        public void Pausa_al_18_por_ciento_solo_si_se_confirma_y_no_se_levanta_sola()
        {
            var g = new PortfolioGuard();
            g.Update(T0, Values(100000, 100000, 100000));
            g.Update(T0.AddMinutes(1), Values(55000, 100000, 100000)); // 45.000 = 18%
            Assert.Equal(PortfolioStatus.Active, g.Status);
            g.Update(T0.AddMinutes(2), Values(100000, 100000, 100000)); // era un dato suelto
            g.Update(T0.AddMinutes(3), Values(55000, 100000, 100000));
            Assert.Equal(PortfolioStatus.Active, g.Status);
            g.Update(T0.AddMinutes(4), Values(55000, 100000, 100000));
            Assert.Equal(PortfolioStatus.Paused, g.Status);
            g.Update(T0.AddMinutes(5), Values(120000, 100000, 100000));
            g.Update(T0.AddMinutes(9), Values(120000, 100000, 100000));
            Assert.Equal(PortfolioStatus.Paused, g.Status);
        }

        [Fact]
        public void Descarta_al_23_por_ciento_aunque_ya_estuviera_en_pausa()
        {
            var g = new PortfolioGuard();
            g.Update(T0, Values(100000, 100000, 100000));
            g.Update(T0.AddMinutes(1), Values(55000, 100000, 100000));
            g.Update(T0.AddMinutes(2), Values(55000, 100000, 100000));
            g.Update(T0.AddMinutes(3), Values(42500, 100000, 100000)); // 57.500 = 23%
            Assert.Equal(PortfolioStatus.Paused, g.Status); // también exige dos lecturas
            g.Update(T0.AddMinutes(4), Values(42500, 100000, 100000));
            Assert.Equal(PortfolioStatus.Discarded, g.Status);
        }

        [Fact]
        public void Un_valor_faltante_o_invalido_no_cambia_nada()
        {
            var g = new PortfolioGuard();
            g.Update(T0, Values(100000, 100000, 100000));
            Assert.False(g.Update(T0.AddMinutes(1), Values(0, 100000, 100000)));
            Assert.False(g.Update(T0.AddMinutes(1), Values(double.NaN, 100000, 100000)));
            Assert.False(g.Update(T0.AddMinutes(1), new Dictionary<string, double> { { "SimCartera1", 1000 } }));
            Assert.Equal(0, g.Drop);
        }

        [Fact]
        public void Un_precio_suelto_equivocado_no_sube_el_maximo()
        {
            var g = new PortfolioGuard();
            g.Update(T0, Values(100000, 100000, 100000));
            g.Update(T0.AddMinutes(1), Values(100000, 300000, 100000));
            for (int i = 2; i < 6; i++) g.Update(T0.AddMinutes(i), Values(100000, 100000, 100000));
            Assert.Equal(0, g.Peak);
            Assert.Equal(PortfolioStatus.Active, g.Status);
        }

        [Fact]
        public void Dos_lecturas_en_el_mismo_momento_o_con_la_hora_hacia_atras_no_confirman()
        {
            var g = new PortfolioGuard();
            g.Update(T0, Values(100000, 100000, 100000));
            g.Update(T0.AddMinutes(10), Values(40000, 100000, 100000));
            g.Update(T0.AddMinutes(10).AddSeconds(1), Values(40000, 100000, 100000));
            g.Update(T0.AddMinutes(5), Values(40000, 100000, 100000));
            Assert.Equal(PortfolioStatus.Active, g.Status);
        }

        [Fact]
        public void El_estado_sobrevive_a_un_reinicio()
        {
            var g = new PortfolioGuard();
            g.Update(T0, Values(100000, 100000.25, 100000));
            g.Update(T0.AddMinutes(1), Values(130000, 100000.25, 100000));
            g.Update(T0.AddMinutes(2), Values(130000, 100000.25, 100000));
            g.LastDaily = new DateTime(2027, 1, 4);
            PortfolioGuard b = PortfolioGuard.Parse(g.Serialize().Replace("\n", "\r\n"));
            Assert.Equal(30000, b.Peak);
            Assert.Equal(g.LastDaily, b.LastDaily);
            b.Update(T0.AddMinutes(3), Values(85000, 100000.25, 100000));
            Assert.Equal(PortfolioStatus.Active, b.Status);
            b.Update(T0.AddMinutes(4), Values(85000, 100000.25, 100000));
            Assert.Equal(PortfolioStatus.Paused, b.Status);
            Assert.Equal(PortfolioStatus.Paused, PortfolioGuard.Parse(b.Serialize()).Status);
        }

        [Fact]
        public void Un_archivo_danado_no_se_acepta()
        {
            var g = new PortfolioGuard();
            g.Update(T0, Values(100000, 100000, 100000));
            string ok = g.Serialize();
            Assert.NotNull(PortfolioGuard.Parse(ok));
            Assert.Null(PortfolioGuard.Parse(null));
            Assert.Null(PortfolioGuard.Parse(""));
            Assert.Null(PortfolioGuard.Parse(ok.Substring(0, ok.Length / 2)));
            Assert.Null(PortfolioGuard.Parse(ok.Replace("fin\n", "")));
            Assert.Null(PortfolioGuard.Parse(ok.Replace("estado=Active", "estado=Otro")));
            Assert.Null(PortfolioGuard.Parse(ok.Replace("maximo=0", "maximo=x")));
            Assert.Null(PortfolioGuard.Parse(ok.Replace("maximo=0", "maximo=-5")));
            Assert.Null(PortfolioGuard.Parse(new PortfolioGuard().Serialize())); // sin cuentas
        }

        [Fact]
        public void El_cambio_de_contrato_usa_el_dia_de_NT8_y_sale_la_vispera_a_las_16()
        {
            var rolls = new Dictionary<DateTime, DateTime>
            {
                { new DateTime(2026, 12, 1), new DateTime(2026, 9, 10) },
                { new DateTime(2027, 6, 1), new DateTime(2027, 6, 10) },
                { new DateTime(2027, 3, 1), new DateTime(2026, 12, 10) }
            };
            Assert.Equal(new DateTime(2026, 12, 10), ContractRoll.RollDay(new DateTime(2026, 12, 18), rolls));
            Assert.Equal(new DateTime(2027, 6, 10), ContractRoll.RollDay(new DateTime(2027, 3, 1), rolls));

            var day = new DateTime(2027, 3, 11); // jueves
            Assert.False(ContractRoll.IsDue(new DateTime(2027, 3, 10, 15, 59, 0), day));
            Assert.True(ContractRoll.IsDue(new DateTime(2027, 3, 10, 16, 0, 0), day));
            Assert.True(ContractRoll.IsDue(new DateTime(2027, 4, 1), day));

            var monday = new DateTime(2027, 3, 15); // sale el viernes, no el domingo con el mercado cerrado
            Assert.False(ContractRoll.IsDue(new DateTime(2027, 3, 12, 15, 59, 0), monday));
            Assert.True(ContractRoll.IsDue(new DateTime(2027, 3, 12, 16, 0, 0), monday));
        }

        [Fact]
        public void El_contrato_empieza_el_dia_en_que_termina_el_anterior()
        {
            var rolls = new Dictionary<DateTime, DateTime>
            {
                { new DateTime(2027, 3, 1), new DateTime(2026, 12, 10) },
                { new DateTime(2027, 6, 1), new DateTime(2027, 3, 11) }
            };
            Assert.Equal(new DateTime(2026, 12, 10), ContractRoll.StartDay(new DateTime(2027, 3, 19), rolls));
            Assert.Equal(new DateTime(2027, 3, 11), ContractRoll.StartDay(new DateTime(2027, 6, 1), rolls));
        }

        [Fact]
        public void Sin_el_contrato_siguiente_usa_8_dias_antes_del_tercer_viernes()
        {
            var none = new Dictionary<DateTime, DateTime>();
            Assert.Equal(new DateTime(2027, 3, 11), ContractRoll.RollDay(new DateTime(2027, 3, 1), none));
            // Falta junio y solo está septiembre: no sirve.
            var gap = new Dictionary<DateTime, DateTime> { { new DateTime(2027, 9, 1), new DateTime(2027, 9, 9) } };
            Assert.Equal(new DateTime(2027, 3, 11), ContractRoll.RollDay(new DateTime(2027, 3, 1), gap));
        }

        [Theory]
        [InlineData("2027-01-08 17:00", "2027-01-10 18:01", false)] // fin de semana
        [InlineData("2026-04-02 17:00", "2026-04-05 18:01", false)] // Viernes Santo
        [InlineData("2026-01-16 17:00", "2026-01-18 18:01", false)] // feriado del lunes: abre el domingo igual
        [InlineData("2025-12-24 13:15", "2025-12-25 18:01", false)] // Navidad entre semana: 28,8 horas
        [InlineData("2023-04-04 17:00", "2023-04-14 18:01", true)]  // hueco real en los datos de NT8
        [InlineData("2027-01-08 17:00", "2027-01-12 18:01", true)]  // falta el lunes entero
        [InlineData("2027-01-05 17:00", "2027-01-06 23:30", true)]  // falta una rueda entre semana
        [InlineData("2025-11-28 13:15", "2027-01-03 18:01", true)]  // historia vieja hasta hoy
        public void Detecta_ruedas_faltantes_en_la_historia(string previous, string next, bool gap)
        {
            System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
            Assert.Equal(gap, HistoryCheck.IsGap(DateTime.Parse(previous, ci), DateTime.Parse(next, ci)));
        }
    }
}
