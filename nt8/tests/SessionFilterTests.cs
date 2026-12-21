using System;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class SessionFilterTests
    {
        // Valores de docs/02 §9: ORMinutes=15, LastEntryET=11:00, FlatET=15:50.
        private static SessionFilter Spec()
        {
            return new SessionFilter(15, new TimeSpan(11, 0, 0), new TimeSpan(15, 50, 0));
        }

        // ART: UTC-3 fijo, sin DST desde 2009. Zona custom para no depender del alias del SO.
        private static readonly TimeZoneInfo Art =
            TimeZoneInfo.CreateCustomTimeZone("ART", TimeSpan.FromHours(-3), "ART", "ART");

        private static DateTime Utc(int y, int mo, int d, int h, int mi)
        {
            return new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc);
        }

        private static DateTime Et(int y, int mo, int d, int h, int mi)
        {
            return new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Unspecified);
        }

        // ---------- Conversión a ET ----------

        [Fact]
        public void Zona_ET_es_Eastern_con_DST()
        {
            Assert.Equal("Eastern Standard Time", SessionFilter.EasternTimeZoneId);
            Assert.True(SessionFilter.Eastern.SupportsDaylightSavingTime);
        }

        [Fact]
        public void UtcToEt_invierno_UTC_menos_5()
        {
            Assert.Equal(Et(2027, 1, 14, 9, 30), SessionFilter.UtcToEt(Utc(2027, 1, 14, 14, 30)));
        }

        [Fact]
        public void UtcToEt_verano_UTC_menos_4()
        {
            Assert.Equal(Et(2027, 7, 14, 9, 30), SessionFilter.UtcToEt(Utc(2027, 7, 14, 13, 30)));
        }

        [Fact]
        public void UtcToEt_devuelve_Kind_Unspecified()
        {
            Assert.Equal(DateTimeKind.Unspecified, SessionFilter.UtcToEt(Utc(2027, 1, 14, 14, 30)).Kind);
        }

        [Fact]
        public void UtcToEt_rechaza_Kind_Local_y_Unspecified()
        {
            Assert.Throws<ArgumentException>(() => SessionFilter.UtcToEt(new DateTime(2027, 1, 14, 14, 30, 0, DateTimeKind.Local)));
            Assert.Throws<ArgumentException>(() => SessionFilter.UtcToEt(new DateTime(2027, 1, 14, 14, 30, 0, DateTimeKind.Unspecified)));
        }

        [Fact]
        public void EtToUtc_ida_y_vuelta()
        {
            DateTime utc = Utc(2027, 3, 15, 13, 30);
            DateTime et = SessionFilter.UtcToEt(utc);
            Assert.Equal(Et(2027, 3, 15, 9, 30), et);
            Assert.Equal(utc, SessionFilter.EtToUtc(et));
            Assert.Equal(DateTimeKind.Utc, SessionFilter.EtToUtc(et).Kind);
        }

        // NT8 entrega Time[0] en la zona configurada en NT8 (p. ej. ART, UTC-3 sin DST).
        [Fact]
        public void ToEt_desde_ART_invierno_y_verano_EEUU()
        {
            TimeZoneInfo art = Art;
            // Invierno EE. UU.: 11:30 ART = 09:30 ET (docs/01, horarios de referencia).
            Assert.Equal(Et(2027, 1, 14, 9, 30), SessionFilter.ToEt(new DateTime(2027, 1, 14, 11, 30, 0), art));
            // Verano EE. UU.: 10:30 ART = 09:30 ET.
            Assert.Equal(Et(2027, 7, 14, 9, 30), SessionFilter.ToEt(new DateTime(2027, 7, 14, 10, 30, 0), art));
        }

        [Fact]
        public void ToEt_con_Kind_Utc_toma_el_instante_UTC()
        {
            TimeZoneInfo art = Art;
            Assert.Equal(Et(2027, 1, 14, 9, 30), SessionFilter.ToEt(Utc(2027, 1, 14, 14, 30), art));
        }

        [Fact]
        public void ToEt_zona_nula_falla()
        {
            Assert.Throws<ArgumentNullException>(() => SessionFilter.ToEt(Et(2027, 1, 14, 9, 30), null));
        }

        // ---------- Cambio de horario de verano ----------
        // 2027: DST empieza dom 14-mar 02:00 ET y termina dom 7-nov 02:00 ET.

        [Fact]
        public void DST_primavera_apertura_RTH_pasa_de_1430Z_a_1330Z()
        {
            Assert.Equal(Et(2027, 3, 12, 9, 30), SessionFilter.UtcToEt(Utc(2027, 3, 12, 14, 30))); // vie EST
            Assert.Equal(Et(2027, 3, 15, 9, 30), SessionFilter.UtcToEt(Utc(2027, 3, 15, 13, 30))); // lun EDT
            Assert.Equal(Et(2027, 3, 15, 10, 30), SessionFilter.UtcToEt(Utc(2027, 3, 15, 14, 30)));
        }

        [Fact]
        public void DST_otono_apertura_RTH_pasa_de_1330Z_a_1430Z()
        {
            Assert.Equal(Et(2027, 11, 5, 9, 30), SessionFilter.UtcToEt(Utc(2027, 11, 5, 13, 30))); // vie EDT
            Assert.Equal(Et(2027, 11, 8, 9, 30), SessionFilter.UtcToEt(Utc(2027, 11, 8, 14, 30))); // lun EST
        }

        [Fact]
        public void DST_primavera_salto_02_a_03_ET()
        {
            Assert.Equal(Et(2027, 3, 14, 1, 59), SessionFilter.UtcToEt(Utc(2027, 3, 14, 6, 59)));
            Assert.Equal(Et(2027, 3, 14, 3, 0), SessionFilter.UtcToEt(Utc(2027, 3, 14, 7, 0)));
            // 02:30 ET no existe ese día.
            Assert.Throws<ArgumentException>(() => SessionFilter.EtToUtc(Et(2027, 3, 14, 2, 30)));
        }

        [Fact]
        public void DST_otono_hora_repetida_01_ET()
        {
            // 01:30 ET ocurre dos veces: 05:30Z (EDT) y 06:30Z (EST).
            Assert.Equal(Et(2027, 11, 7, 1, 30), SessionFilter.UtcToEt(Utc(2027, 11, 7, 5, 30)));
            Assert.Equal(Et(2027, 11, 7, 1, 30), SessionFilter.UtcToEt(Utc(2027, 11, 7, 6, 30)));
        }

        // Semanas en que EE. UU. ya cambió y ART no: la diferencia ART–ET pasa de 2 h a 1 h.
        [Fact]
        public void DST_desde_ART_el_lunes_posterior_al_cambio()
        {
            TimeZoneInfo art = Art;
            Assert.Equal(Et(2027, 3, 12, 9, 30), SessionFilter.ToEt(new DateTime(2027, 3, 12, 11, 30, 0), art));
            Assert.Equal(Et(2027, 3, 15, 9, 30), SessionFilter.ToEt(new DateTime(2027, 3, 15, 10, 30, 0), art));
            Assert.Equal(Et(2027, 11, 5, 9, 30), SessionFilter.ToEt(new DateTime(2027, 11, 5, 10, 30, 0), art));
            Assert.Equal(Et(2027, 11, 8, 9, 30), SessionFilter.ToEt(new DateTime(2027, 11, 8, 11, 30, 0), art));
        }

        // ---------- Ventanas de sesión ----------

        [Theory]
        [InlineData(9, 30, false)] // cierre 9:30 = vela pre-RTH
        [InlineData(9, 35, true)]
        [InlineData(9, 40, true)]
        [InlineData(9, 45, true)]  // última vela del OR
        [InlineData(9, 50, false)]
        public void Velas_del_OR_por_hora_de_cierre(int h, int m, bool inOr)
        {
            Assert.Equal(inOr, Spec().IsOpeningRangeBar(new TimeSpan(h, m, 0)));
        }

        [Theory]
        [InlineData(9, 40, false)]
        [InlineData(9, 45, true)]
        [InlineData(10, 0, true)]  // la ventana de sesión no evalúa noticias
        [InlineData(11, 0, true)]  // LastEntryET incluido (docs/02 §10)
        [InlineData(11, 5, false)]
        public void Ventana_de_entrada_por_hora_de_cierre(int h, int m, bool inWindow)
        {
            Assert.Equal(inWindow, Spec().IsInEntryWindow(new TimeSpan(h, m, 0)));
        }

        [Theory]
        [InlineData(15, 49, false)]
        [InlineData(15, 50, true)]
        [InlineData(16, 0, true)]
        public void Flat_forzado(int h, int m, bool flat)
        {
            Assert.Equal(flat, Spec().IsFlatTime(new TimeSpan(h, m, 0)));
        }

        [Fact]
        public void OrEnd_deriva_de_ORMinutes()
        {
            Assert.Equal(new TimeSpan(9, 45, 0), Spec().OrEndEt);
        }

        [Fact]
        public void Parametros_invalidos_fallan()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SessionFilter(7, new TimeSpan(11, 0, 0), new TimeSpan(15, 50, 0)));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SessionFilter(0, new TimeSpan(11, 0, 0), new TimeSpan(15, 50, 0)));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SessionFilter(15, new TimeSpan(9, 40, 0), new TimeSpan(15, 50, 0)));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SessionFilter(15, new TimeSpan(11, 0, 0), new TimeSpan(11, 0, 0)));
        }

        // Integración SessionFilter + NewsBlock con hora de vela UTC (docs/02 §5, ejemplo 09:58-10:05).
        [Theory]
        [InlineData(2027, 1, 14, 15, 0, false)] // invierno, ejecución 10:00 ET ⇒ rechazada
        [InlineData(2027, 1, 14, 15, 5, true)]  // invierno, ejecución 10:05 ET ⇒ permitida
        [InlineData(2027, 7, 14, 14, 0, false)] // verano, ejecución 10:00 ET ⇒ rechazada
        [InlineData(2027, 7, 14, 14, 5, true)]  // verano, ejecución 10:05 ET ⇒ permitida
        [InlineData(2027, 7, 14, 15, 0, true)]  // verano, 15:00Z = 11:00 ET ⇒ permitida
        public void Entrada_permitida_combina_sesion_y_noticias(int y, int mo, int d, int h, int mi, bool allowed)
        {
            SessionFilter sf = Spec();
            NewsBlock nb = NewsBlock.Parse("09:58-10:05");
            TimeSpan et = SessionFilter.UtcToEt(Utc(y, mo, d, h, mi)).TimeOfDay;
            Assert.Equal(allowed, sf.IsInEntryWindow(et) && !nb.IsBlocked(et));
        }
    }
}
