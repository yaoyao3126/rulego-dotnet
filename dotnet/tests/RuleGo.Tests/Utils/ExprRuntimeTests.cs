namespace RuleGo.Tests.Utils;

/// <summary>Expression behaviour Go cannot show: maps of other CLR types supplied by the caller.</summary>
public class ExprRuntimeTests
{
    [Fact]
    public void TypedMap_FieldIsItsValue_MissingIsNil()
    {
        var env = new Dict { ["x"] = new Dictionary<string, long> { ["a"] = 1 } };
        Assert.Equal(1L, ExprProgram.Compile("x.a").Run(env));
        Assert.Null(ExprProgram.Compile("x.b").Run(env));
        Assert.Null(ExprProgram.Compile("x[nil]").Run(env));
    }
}
