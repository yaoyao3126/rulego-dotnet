namespace RuleGo.Tests.Utils;

/// <summary>JavaScript results as goja exports them: integral numbers within 2^53 as int64, others as float64.</summary>
public class JsValueTests
{
    [Theory]
    [InlineData("1", 1L)]
    [InlineData("-7", -7L)]
    [InlineData("1.5", 1.5)]
    [InlineData("-0", -0.0)]
    [InlineData("9007199254740992", 9007199254740992.0)]
    public void Number_IsInt64WhenIntegral(string js, object expected)
    {
        var value = JsEngine.FromJs(new Jint.Engine().Evaluate(js));
        Assert.Equal(expected.GetType(), value!.GetType());
        Assert.Equal(expected, value);
    }
}
