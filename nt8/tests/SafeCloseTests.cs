using System;
using System.Collections.Generic;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class SafeCloseTests
    {
        private static readonly DateTime T0 = new DateTime(2027, 1, 12, 15, 0, 0, DateTimeKind.Utc);

        private static AccountSnapshot A(int pos, int orders = 0, int closes = 0, bool connected = true)
        {
            return new AccountSnapshot { Position = pos, ActiveOrders = orders, ActiveCloseOrders = closes, OrdersConnected = connected };
        }

        [Fact]
        public void Cancela_espera_estado_terminal_y_cierra_lo_que_queda()
        {
            var c = new SafeClose();
            Assert.Equal(SafeCloseActionKind.CancelOrders, c.Step(T0, A(1, 2)).Kind);
            Assert.Equal(SafeCloseActionKind.None, c.Step(T0.AddSeconds(0.5), A(1, 1)).Kind);
            // El stop se llenó durante la cancelación y la posición quedó invertida: se cierra lo que se lee ahora.
            Assert.Equal(SafeCloseActionKind.None, c.Step(T0.AddSeconds(1), A(1)).Kind);  // lectura vieja de la cuenta
            Assert.Equal(SafeCloseActionKind.None, c.Step(T0.AddSeconds(2), A(-1)).Kind);
            SafeCloseAction a = c.Step(T0.AddSeconds(3), A(-1));
            Assert.Equal(SafeCloseActionKind.ClosePosition, a.Kind);
            Assert.Equal(-1, a.Position);
            Assert.Equal(SafeCloseActionKind.Done, StepTwice(c, 4, A(0)));
            Assert.True(c.Finished);
        }

        private static SafeCloseActionKind StepTwice(SafeClose c, int s, AccountSnapshot a)
        {
            Assert.Equal(SafeCloseActionKind.None, c.Step(T0.AddSeconds(s), a).Kind);
            return c.Step(T0.AddSeconds(s + 1), a).Kind;
        }

        [Fact]
        public void No_envia_un_segundo_cierre_con_uno_en_curso()
        {
            var c = new SafeClose();
            Assert.Equal(SafeCloseActionKind.ClosePosition, StepTwice(c, 0, A(1)));
            for (int s = 2; s < 48; s++)
                Assert.Equal(SafeCloseActionKind.None, c.Step(T0.AddSeconds(s), A(1, 0, 1)).Kind);
            Assert.Equal(SafeCloseActionKind.Exhausted, c.Step(T0.AddSeconds(48), A(1, 0, 1)).Kind);
            Assert.Equal(SafeCloseActionKind.None, c.Step(T0.AddSeconds(49), A(1)).Kind);
        }

        [Fact]
        public void Presupuesto_de_48_s_compartido_y_en_pausa_sin_enlace()
        {
            var c = new SafeClose();
            var at = new List<int>();
            int exhausted = -1;
            for (int s = 0; s <= 200 && exhausted < 0; s++)
            {
                bool link = s < 4 || s >= 104; // 100 s sin enlace
                SafeCloseActionKind k = c.Step(T0.AddSeconds(s), A(1, 0, 0, link)).Kind;
                if (!link) Assert.Equal(SafeCloseActionKind.None, k);
                if (k == SafeCloseActionKind.ClosePosition) at.Add(s);
                if (k == SafeCloseActionKind.Exhausted) exhausted = s;
            }
            Assert.Equal(new[] { 1, 3, 105, 110, 120 }, at.ToArray());
            Assert.Equal(148, exhausted);
        }
    }

    public class StartupPositionTests
    {
        private static readonly DateTime T0 = new DateTime(2027, 1, 12, 15, 0, 0, DateTimeKind.Utc);

        private static AccountSnapshot A(int pos, int orders = 0, int closes = 0, bool connected = true)
        {
            return new AccountSnapshot { Position = pos, ActiveOrders = orders, ActiveCloseOrders = closes, OrdersConnected = connected };
        }

        private static StartupEventKind Run(StartupPosition s, int from, int to, AccountSnapshot a)
        {
            StartupEventKind last = StartupEventKind.None;
            for (int i = from; i <= to; i++)
            {
                StartupEventKind k = s.Step(T0.AddSeconds(i), a).Kind;
                if (k != StartupEventKind.None) last = k;
            }
            return last;
        }

        [Fact]
        public void Cuenta_plana_se_confirma_a_los_5_s_conectada()
        {
            var s = new StartupPosition(false);
            Assert.Equal(StartupEventKind.None, Run(s, 0, 20, A(0, connected: false)));
            Assert.Equal(StartupEventKind.None, Run(s, 21, 25, A(0)));
            Assert.True(s.Active);
            Assert.Equal(StartupEventKind.AccountFlat, Run(s, 26, 26, A(0)));
            Assert.False(s.Active);
        }

        [Fact]
        public void Posicion_vista_antes_de_tiempo_real_se_informa_aunque_ya_este_cerrada()
        {
            var s = new StartupPosition(true);
            Assert.Equal(StartupEventKind.PositionFound, s.Step(T0, A(0)).Kind);
            Assert.Equal(StartupEventKind.AccountFlat, Run(s, 1, 7, A(0)));
        }

        [Fact]
        public void Posicion_que_aparece_al_conectar_la_cuenta()
        {
            var s = new StartupPosition(false);
            Assert.Equal(StartupEventKind.None, Run(s, 0, 3, A(0)));
            Assert.Equal(StartupEventKind.PositionFound, s.Step(T0.AddSeconds(4), A(-1)).Kind);
        }

        [Fact]
        public void Solo_actua_a_los_30_s_conectada_y_cancela_antes_de_cerrar()
        {
            var s = new StartupPosition(false);
            Assert.Equal(StartupEventKind.PositionFound, s.Step(T0, A(1, 1)).Kind);
            Assert.Equal(StartupEventKind.None, Run(s, 1, 29, A(1, 1)));
            Assert.Equal(StartupEventKind.None, Run(s, 30, 90, A(1, 1, connected: false)));
            StartupEventKind first = StartupEventKind.None;
            int at = 91;
            while (first == StartupEventKind.None && at < 100) first = s.Step(T0.AddSeconds(at++), A(1, 1)).Kind;
            Assert.Equal(StartupEventKind.CancelOrders, first);
            Assert.Equal(StartupEventKind.ClosePosition, Run(s, at, at + 3, A(1)));
        }

        [Fact]
        public void Reintentos_agotados_piden_ATI_y_un_cierre_externo_la_resuelve()
        {
            var s = new StartupPosition(false);
            s.Step(T0, A(1));
            Assert.Equal(StartupEventKind.None, Run(s, 1, 29, A(1)));
            Assert.Equal(StartupEventKind.None, s.Step(T0.AddSeconds(30), A(1)).Kind);
            StartupEvent close = s.Step(T0.AddSeconds(31), A(1));
            Assert.Equal(StartupEventKind.ClosePosition, close.Kind);
            Assert.Equal(1, close.Position);
            Assert.Equal(StartupEventKind.CloseFailed, Run(s, 32, 78, A(1)));
            Assert.Equal(StartupEventKind.None, Run(s, 79, 200, A(1)));
            Assert.True(s.Active);
            Assert.Equal(StartupEventKind.AccountFlat, Run(s, 201, 206, A(0)));
        }

        [Fact]
        public void Cuenta_plana_con_ordenes_activas_no_habilita_y_las_cancela()
        {
            var s = new StartupPosition(false);
            Assert.Equal(StartupEventKind.None, Run(s, 0, 29, A(0, 1)));
            Assert.True(s.Active);
            Assert.Equal(StartupEventKind.OrdersFound, s.Step(T0.AddSeconds(30), A(0, 1)).Kind);
            Assert.Equal(StartupEventKind.CancelOrders, s.Step(T0.AddSeconds(31), A(0, 1)).Kind);
            Assert.Equal(StartupEventKind.AccountFlat, Run(s, 32, 40, A(0)));
        }

        [Fact]
        public void Orden_que_se_llena_antes_de_verse_en_la_posicion_no_apaga_la_regla()
        {
            var s = new StartupPosition(false);
            Assert.Equal(StartupEventKind.None, Run(s, 0, 10, A(0, 1)));
            Assert.Equal(StartupEventKind.None, s.Step(T0.AddSeconds(11), A(0)).Kind); // orden terminal, posición vieja
            Assert.True(s.Active);
            Assert.Equal(StartupEventKind.PositionFound, s.Step(T0.AddSeconds(12), A(1)).Kind);
        }

        [Fact]
        public void Los_segundos_planos_previos_a_la_posicion_no_cuentan()
        {
            var s = new StartupPosition(false);
            Run(s, 0, 4, A(0));
            Assert.Equal(StartupEventKind.PositionFound, s.Step(T0.AddSeconds(5), A(-1)).Kind);
            Assert.Equal(StartupEventKind.None, Run(s, 6, 10, A(0)));
            Assert.True(s.Active);
            Assert.Equal(StartupEventKind.AccountFlat, s.Step(T0.AddSeconds(11), A(0)).Kind);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Orden_que_aparece_tras_el_cierre_se_cancela_y_si_sigue_viva_pide_ATI(bool dies)
        {
            var s = new StartupPosition(false);
            s.Step(T0, A(1));
            Assert.Equal(StartupEventKind.ClosePosition, Run(s, 1, 31, A(1)));
            Run(s, 32, 33, A(0));
            Assert.Equal(StartupEventKind.CancelOrders, s.Step(T0.AddSeconds(34), A(0, 1)).Kind);
            Assert.Equal(StartupEventKind.None, Run(s, 35, 43, A(0, 1)));
            Assert.Equal(dies ? StartupEventKind.AccountFlat : StartupEventKind.CloseFailed, Run(s, 44, 49, A(0, dies ? 0 : 1)));
        }

        [Fact]
        public void Orden_que_sigue_activa_al_quedar_plana_mantiene_la_regla()
        {
            var s = new StartupPosition(false);
            s.Step(T0, A(1, 2));
            Run(s, 1, 30, A(1, 2));
            Run(s, 31, 45, A(0, 1));                         // el stop se llenó y el target sigue vivo
            Assert.True(s.Active);
            Assert.Equal(StartupEventKind.AccountFlat, Run(s, 46, 55, A(0)));
        }

        [Fact]
        public void Posicion_que_reaparece_tras_un_cierre_completo_no_se_cierra_a_ciegas()
        {
            var s = new StartupPosition(false);
            s.Step(T0, A(1));
            Assert.Equal(StartupEventKind.ClosePosition, Run(s, 1, 31, A(1)));
            Run(s, 32, 33, A(0));
            Assert.Equal(StartupEventKind.CloseFailed, s.Step(T0.AddSeconds(34), A(1)).Kind);
        }
    }
}
