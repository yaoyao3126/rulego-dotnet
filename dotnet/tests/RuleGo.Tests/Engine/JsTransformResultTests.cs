namespace RuleGo.Tests.Engine;

/// <summary>
/// js_transform_node.go's handling of an array "msg": numbers become bytes, each an integer 0-255, checked in order;
/// the first non-number makes the whole array text instead.
/// </summary>
public class JsTransformResultTests
{
    private static async Task<(RuleMsg Msg, Exception? Err, string Relation)> Transform(string msgExpr)
    {
        var id = T.Id();
        var engine = T.New(id, T.Chain(id, [T.Js("s", $"return {{'msg':{msgExpr},'metadata':metadata,'msgType':msgType}};")], []));
        try { return await T.Run(engine, T.Msg("TEST", "{}")); }
        finally { T.Del(id); }
    }

    [Theory]
    [InlineData("[104,105]", "hi")]
    [InlineData("[]", "")]
    [InlineData("[0,255]", "\0ÿ")]
    public async Task NumericArray_IsBytes(string array, string latin1)
    {
        var (msg, err, _) = await Transform(array);
        Assert.Null(err);
        Assert.Equal(System.Text.Encoding.Latin1.GetBytes(latin1), msg.GetBytes());
    }

    [Theory]
    [InlineData("[1,256]", "byte array element at index 1 has invalid value 256: must be integer in range 0-255")]
    [InlineData("[1.5]", "byte array element at index 0 has invalid value 1.5: must be integer in range 0-255")]
    [InlineData("[-1,'a']", "byte array element at index 0 has invalid value -1: must be integer in range 0-255")]
    public async Task InvalidByte_BeforeAnyText_Fails(string array, string error)
    {
        var (_, err, relation) = await Transform(array);
        Assert.Equal(RelationTypes.Failure, relation);
        Assert.EndsWith(": " + error, err!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArrayWithText_IsJsonText()
    {
        var (msg, err, _) = await Transform("[1,'a',300]");
        Assert.Null(err);
        Assert.Equal("""[1,"a",300]""", msg.GetData());
    }
}
