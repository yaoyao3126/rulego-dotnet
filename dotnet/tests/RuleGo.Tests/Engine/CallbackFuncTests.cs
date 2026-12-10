namespace RuleGo.Tests.Engine;

/// <summary>Callbacks set through rule context options read back by name; an unknown name reads null (test_rule_context_test.go).</summary>
public class CallbackFuncTests
{
    [Fact]
    public async Task SetCallbacks_ReadBackByName()
    {
        Action<IRuleContext, RuleChainRunSnapshot> chain = (_, _) => { };
        Action<IRuleContext, RuleNodeRunLog> node = (_, _) => { };
        OnDebugFunc debug = (_, _, _, _, _, _) => { };
        var got = new Dictionary<string, object?>();
        var id = T.Id();
        var engine = T.New(id, T.Chain(id, [T.Js("s")], []));
        try
        {
            await T.Run(engine, T.Msg("TEST", "{}"), Options.OnRuleChainCompleted(chain), Options.OnNodeCompleted(node), Options.OnNodeDebug(debug), c =>
            {
                foreach (var name in new[] { Keys.CallbackOnRuleChainCompleted, Keys.CallbackOnNodeCompleted, Keys.CallbackDebug, "f" }) got[name] = c.GetCallbackFunc(name);
            });
        }
        finally { T.Del(id); }
        Assert.Same(chain, got[Keys.CallbackOnRuleChainCompleted]);
        Assert.Same(node, got[Keys.CallbackOnNodeCompleted]);
        Assert.Same(debug, got[Keys.CallbackDebug]);
        Assert.Null(got["f"]);
    }
}
