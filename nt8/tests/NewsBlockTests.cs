using System;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class NewsBlockTests
    {
        private static TimeSpan T(int h, int m, int s = 0)
        {
            return new TimeSpan(h, m, s);
        }

        // docs/02 §5: con 09:58-10:05, ejecución 10:00 se rechaza y 10:05 se permite.
        [Fact]
        public void Spec_ejemplo_ejecucion_1000_bloqueada_1005_permitida()
        {
            NewsBlock nb = NewsBlock.Parse("09:58-10:05");
            Assert.True(nb.IsBlocked(T(10, 0)));
            Assert.False(nb.IsBlocked(T(10, 5)));
        }

        [Theory]
        [InlineData(9, 57, 59, false)]
        [InlineData(9, 58, 0, true)]   // inicio incluido
        [InlineData(10, 4, 59, true)]
        [InlineData(10, 5, 0, false)]  // fin excluido
        [InlineData(9, 55, 0, false)]
        [InlineData(10, 10, 0, false)]
        public void Ventana_semiabierta(int h, int m, int s, bool blocked)
        {
            Assert.Equal(blocked, NewsBlock.Parse("09:58-10:05").IsBlocked(T(h, m, s)));
        }

        [Fact]
        public void IsBlocked_DateTime_usa_hora_del_dia_ET()
        {
            NewsBlock nb = NewsBlock.Parse("09:58-10:05");
            Assert.True(nb.IsBlocked(new DateTime(2027, 1, 14, 10, 0, 0)));
            Assert.False(nb.IsBlocked(new DateTime(2027, 1, 14, 10, 5, 0)));
        }

        [Fact]
        public void IsBlocked_DateTime_rechaza_Utc_y_Local()
        {
            NewsBlock nb = NewsBlock.Parse("09:58-10:05");
            Assert.Throws<ArgumentException>(() => nb.IsBlocked(new DateTime(2027, 1, 14, 15, 0, 0, DateTimeKind.Utc)));
            Assert.Throws<ArgumentException>(() => nb.IsBlocked(new DateTime(2027, 1, 14, 10, 0, 0, DateTimeKind.Local)));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Vacio_sin_bloqueos(string spec)
        {
            NewsBlock nb = NewsBlock.Parse(spec);
            Assert.Empty(nb.Windows);
            Assert.False(nb.IsBlocked(T(10, 0)));
        }

        [Fact]
        public void Varias_ventanas_se_ordenan_y_evaluan()
        {
            NewsBlock nb = NewsBlock.Parse("10:28-10:35;09:58-10:05");
            Assert.Equal(2, nb.Windows.Count);
            Assert.Equal(T(9, 58), nb.Windows[0].Start);
            Assert.Equal("09:58-10:05;10:28-10:35", nb.ToString());
            Assert.True(nb.IsBlocked(T(10, 0)));
            Assert.False(nb.IsBlocked(T(10, 15)));
            Assert.True(nb.IsBlocked(T(10, 30)));
            Assert.False(nb.IsBlocked(T(10, 35)));
        }

        [Fact]
        public void Ventanas_contiguas_son_validas()
        {
            NewsBlock nb = NewsBlock.Parse("09:58-10:05;10:05-10:10");
            Assert.True(nb.IsBlocked(T(10, 5)));
            Assert.False(nb.IsBlocked(T(10, 10)));
        }

        [Fact]
        public void FromList_day_config()
        {
            NewsBlock nb = NewsBlock.FromList(new[] { "09:58-10:05" });
            Assert.True(nb.IsBlocked(T(10, 0)));
            Assert.False(nb.IsBlocked(T(10, 5)));
            Assert.Empty(NewsBlock.FromList(new string[0]).Windows);
            Assert.Empty(NewsBlock.FromList(null).Windows);
        }

        [Theory]
        [InlineData("9:58-10:05")]          // sin cero a la izquierda
        [InlineData("09:58 - 10:05")]       // espacios internos
        [InlineData(" 09:58-10:05")]        // espacios: el schema no los admite
        [InlineData("09:58-10:05; 10:28-10:35")]
        [InlineData("09:58-24:00")]         // 24 no es hora válida
        [InlineData("09:60-10:05")]
        [InlineData("09:58")]
        [InlineData("09:58-10:05;")]        // elemento vacío
        [InlineData("09:58-10:05,10:28-10:35")] // separador incorrecto
        [InlineData("10:05-09:58")]         // inicio > fin
        [InlineData("10:00-10:00")]         // inicio == fin
        [InlineData("09:58-10:05;10:00-10:10")] // solapadas
        [InlineData("09:58-10:05;09:58-10:05")] // duplicadas
        public void Formato_invalido_falla(string spec)
        {
            NewsBlock nb;
            string error;
            Assert.False(NewsBlock.TryParse(spec, out nb, out error));
            Assert.Null(nb);
            Assert.False(string.IsNullOrEmpty(error));
            Assert.Throws<FormatException>(() => NewsBlock.Parse(spec));
        }

        [Fact]
        public void FromList_invalido_falla()
        {
            Assert.Throws<FormatException>(() => NewsBlock.FromList(new[] { "09:58-10:05", null }));
            Assert.Throws<FormatException>(() => NewsBlock.FromList(new[] { "09:58-10:05;10:28-10:35" }));
        }

        // Ejemplo del bus: bus_schema/examples/signals/rechazada_news_block.json (ts 15:00Z en enero = 10:00 ET).
        [Fact]
        public void Ejecucion_UTC_convertida_a_ET_invierno()
        {
            NewsBlock nb = NewsBlock.Parse("09:58-10:05");
            DateTime et = SessionFilter.UtcToEt(new DateTime(2027, 1, 14, 15, 0, 0, DateTimeKind.Utc));
            Assert.True(nb.IsBlocked(et));
        }

        // Con DST la misma hora ET es 14:00Z: el bloqueo sigue a la hora ET, no a la UTC.
        [Fact]
        public void Ejecucion_UTC_convertida_a_ET_verano()
        {
            NewsBlock nb = NewsBlock.Parse("09:58-10:05");
            Assert.True(nb.IsBlocked(SessionFilter.UtcToEt(new DateTime(2027, 7, 14, 14, 0, 0, DateTimeKind.Utc))));
            Assert.False(nb.IsBlocked(SessionFilter.UtcToEt(new DateTime(2027, 7, 14, 15, 0, 0, DateTimeKind.Utc))));
        }

        // Semana del cambio: viernes antes (EST) y lunes después (EDT) del 2027-03-14.
        [Fact]
        public void Bloqueo_estable_a_traves_del_cambio_de_horario()
        {
            NewsBlock nb = NewsBlock.Parse("09:58-10:05");
            Assert.True(nb.IsBlocked(SessionFilter.UtcToEt(new DateTime(2027, 3, 12, 15, 0, 0, DateTimeKind.Utc))));
            Assert.True(nb.IsBlocked(SessionFilter.UtcToEt(new DateTime(2027, 3, 15, 14, 0, 0, DateTimeKind.Utc))));
            Assert.False(nb.IsBlocked(SessionFilter.UtcToEt(new DateTime(2027, 3, 15, 15, 0, 0, DateTimeKind.Utc))));
        }
    }
}
