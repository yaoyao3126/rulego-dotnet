namespace RuleGo.Tests.Utils;

/// <summary>Binding Go has no counterpart for: .NET enums, from their number or their name in any case.</summary>
public class GoJsonBinderTests
{
    public sealed class Holder
    {
        public LogLevel Level { get; set; } = LogLevel.Info;
    }

    [Theory]
    [InlineData("""{"level":2}""", LogLevel.Error)]
    [InlineData("""{"level":"warn"}""", LogLevel.Warn)]
    [InlineData("""{"level":"Debug"}""", LogLevel.Debug)]
    [InlineData("""{}""", LogLevel.Info)]
    public void Enum_BindsNumberOrName(string json, LogLevel expected) => Assert.Equal(expected, GoJson.Deserialize<Holder>(json).Level);

    [Fact]
    public void Enum_FromBool_IsAMismatch() =>
        Assert.Equal("json: cannot unmarshal bool into Go struct field Holder.level of type LogLevel",
            Assert.Throws<RuleGoException>(() => GoJson.Deserialize<Holder>("""{"level":true}""")).Message);
}
