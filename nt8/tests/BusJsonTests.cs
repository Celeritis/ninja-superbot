using System.Collections.Generic;
using Xunit;

namespace NinjaTrader.NinjaScript.Strategies.SuperBot.Tests
{
    public class BusJsonTests
    {
        private static object Ok(string json)
        {
            object v;
            string error;
            Assert.True(BusJson.TryParse(json, out v, out error), error);
            return v;
        }

        private static void Bad(string json)
        {
            object v;
            string error;
            Assert.False(BusJson.TryParse(json, out v, out error));
            Assert.NotNull(error);
        }

        [Fact]
        public void Tipos_basicos()
        {
            var o = (Dictionary<string, object>)Ok(" {\"a\":[1,-2.5e1,true,false,null,\"x\\u00e9\\n\\\"\"],\"b\":{}} ");
            var a = (List<object>)o["a"];
            Assert.True(((BusJson.Number)a[0]).IsInteger);
            Assert.Equal(-25.0, ((BusJson.Number)a[1]).Value);
            Assert.False(((BusJson.Number)a[1]).IsInteger);
            Assert.Equal(true, a[2]);
            Assert.Equal(false, a[3]);
            Assert.Null(a[4]);
            Assert.Equal("xé\n\"", a[5]);
            Assert.Empty((Dictionary<string, object>)o["b"]);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\uFEFF{}")]
        [InlineData("{} x")]
        [InlineData("{\"a\":1,}")]
        [InlineData("[1,]")]
        [InlineData("{'a':1}")]
        [InlineData("{\"a\":01}")]
        [InlineData("{\"a\":1.}")]
        [InlineData("{\"a\":.5}")]
        [InlineData("{\"a\":+1}")]
        [InlineData("{\"a\":NaN}")]
        [InlineData("{\"a\":Infinity}")]
        [InlineData("{\"a\":1e999}")]
        [InlineData("{\"a\":tru}")]
        [InlineData("{\"a\":\"\t\"}")]
        [InlineData("{\"a\":\"\\x\"}")]
        [InlineData("{\"a\":1 /* c */}")]
        [InlineData("{\"a\":1,\"a\":2}")]
        [InlineData("{\"a\":\"\\u12\"}")]
        public void Rechaza(string json)
        {
            Bad(json);
        }

        [Fact]
        public void Rechaza_anidamiento_excesivo()
        {
            Bad(new string('[', BusJson.MaxDepth + 2) + new string(']', BusJson.MaxDepth + 2));
            Ok(new string('[', BusJson.MaxDepth) + new string(']', BusJson.MaxDepth));
        }
    }
}
