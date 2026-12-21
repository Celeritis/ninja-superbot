using System;
using System.IO;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class ControlReaderTests
    {
        private const string Lock =
            "{\"cmd\":\"LOCK\",\"issued_ts\":\"2027-01-12T15:12:04.250Z\",\"nonce\":\"3f6c2a1e-8b4d-4c7a-9e21-5d0b7a6f4c13\"}";

        [Fact]
        public void Nuevo_y_luego_ya_visto()
        {
            var reader = new ControlReader();
            ControlResult r = reader.Accept(Lock);
            Assert.Equal(ControlStatus.New, r.Status);
            Assert.Equal(ControlCommand.Lock, r.Command);
            Assert.Equal(new DateTime(2027, 1, 12, 15, 12, 4, 250, DateTimeKind.Utc), r.IssuedUtc);
            Assert.Equal(DateTimeKind.Utc, r.IssuedUtc.Value.Kind);
            Assert.Equal(new Guid("3f6c2a1e-8b4d-4c7a-9e21-5d0b7a6f4c13"), r.Nonce);

            Assert.Equal(ControlStatus.AlreadySeen, reader.Accept(Lock).Status);
            // Otra instancia (reinicio de la estrategia) lo vuelve a entregar.
            Assert.Equal(ControlStatus.New, new ControlReader().Accept(Lock).Status);
        }

        [Theory]
        [InlineData("lock.json", ControlCommand.Lock)]
        [InlineData("resume.json", ControlCommand.Resume)]
        public void Ejemplos_del_contrato(string file, ControlCommand cmd)
        {
            ControlResult r = new ControlReader().Poll(RepoPaths.Example("control", file));
            Assert.Equal(ControlStatus.New, r.Status);
            Assert.Equal(cmd, r.Command);
        }

        [Fact]
        public void Sin_archivo()
        {
            using (var dir = new TempDir())
            {
                Assert.Equal(ControlStatus.NoFile, new ControlReader().Poll(dir.File("control.json")).Status);
            }
        }

        [Fact]
        public void Archivo_en_disco()
        {
            using (var dir = new TempDir())
            {
                File.WriteAllText(dir.File("control.json"), Lock);
                var reader = new ControlReader();
                Assert.Equal(ControlStatus.New, reader.Poll(dir.File("control.json")).Status);
                Assert.Equal(ControlStatus.AlreadySeen, reader.Poll(dir.File("control.json")).Status);
            }
        }

        [Theory]
        [InlineData("{\"cmd\":\"FLATTEN\",\"issued_ts\":\"2027-01-12T15:12:04Z\",\"nonce\":\"3f6c2a1e-8b4d-4c7a-9e21-5d0b7a6f4c13\"}")]
        [InlineData("{\"cmd\":\"LOCK\",\"issued_ts\":\"2027-01-12T15:12:04-03:00\",\"nonce\":\"3f6c2a1e-8b4d-4c7a-9e21-5d0b7a6f4c13\"}")]
        [InlineData("{\"cmd\":\"LOCK\",\"issued_ts\":\"2027-01-12T15:12:04Z\",\"nonce\":\"3F6C2A1E-8B4D-4C7A-9E21-5D0B7A6F4C13\"}")]
        [InlineData("{\"cmd\":\"LOCK\",\"issued_ts\":\"2027-01-12T15:12:04Z\",\"nonce\":\"3f6c2a1e-8b4d-1c7a-9e21-5d0b7a6f4c13\"}")]
        [InlineData("{\"cmd\":\"LOCK\",\"issued_ts\":\"2027-01-12T15:12:04Z\"}")]
        [InlineData("{\"cmd\":\"LOCK\",\"issued_ts\":\"2027-01-12T15:12:04Z\",\"nonce\":\"3f6c2a1e-8b4d-4c7a-9e21-5d0b7a6f4c13\",\"x\":1}")]
        [InlineData("not json")]
        public void Invalido(string json)
        {
            ControlResult r = new ControlReader().Accept(json);
            Assert.Equal(ControlStatus.Invalid, r.Status);
            Assert.Null(r.Command);
            Assert.StartsWith("control: ", r.Error);
        }

        [Fact]
        public void Nonce_reutilizado_con_otro_cmd_es_invalido()
        {
            var reader = new ControlReader();
            Assert.Equal(ControlStatus.New, reader.Accept(Lock).Status);
            Assert.Equal(ControlStatus.Invalid, reader.Accept(Lock.Replace("LOCK", "RESUME")).Status);
            Assert.Equal(ControlStatus.AlreadySeen, reader.Accept(Lock).Status);
        }

        [Theory]
        [InlineData(StateReason.ManualLock, true)]
        [InlineData(StateReason.DailyLoss, false)]
        [InlineData(StateReason.WeeklyLoss, false)]
        [InlineData(StateReason.EquityFloor, false)]
        [InlineData(StateReason.OrderRejected, false)]
        [InlineData(StateReason.Disconnected, false)]
        [InlineData(StateReason.None, false)]
        public void Resume_solo_levanta_manual_lock(StateReason current, bool can)
        {
            Assert.Equal(can, ControlReader.CanResume(current));
        }

        [Fact]
        public void Directorio_inexistente_es_invalido()
        {
            using (var dir = new TempDir())
            {
                Assert.Equal(ControlStatus.Invalid, new ControlReader().Poll(Path.Combine(dir.Path, "x", "control.json")).Status);
            }
        }

        [Fact]
        public void ToApply_lock_fail_safe_con_invalido()
        {
            var reader = new ControlReader();
            Assert.Equal(ControlCommand.Lock, reader.Accept("{}").ToApply);
            Assert.Equal(ControlCommand.Lock, reader.Accept(Lock).ToApply);
            Assert.Null(reader.Accept(Lock).ToApply); // AlreadySeen
            using (var dir = new TempDir())
            {
                Assert.Null(reader.Poll(dir.File("control.json")).ToApply); // NoFile
            }
        }

        [Fact]
        public void Invalido_no_consume_el_nonce()
        {
            var reader = new ControlReader();
            Assert.Equal(ControlStatus.Invalid, reader.Accept(Lock.Replace("LOCK", "NOPE")).Status);
            Assert.Equal(ControlStatus.New, reader.Accept(Lock).Status);
        }
    }
}
