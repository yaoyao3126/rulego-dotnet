namespace RuleGo.Tests;

/// <summary>Shared helpers for the ported Go tests.</summary>
internal static class T
{
    public const string ShareKey = "shareKey", ShareValue = "shareValue", AddShareKey = "addShareKey", AddShareValue = "addShareValue";

    public static string Rule(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testdata", "rule", file));
    public static string Data(string path) => Path.Combine(AppContext.BaseDirectory, "testdata", path);
    public static Config Config(Action<Config>? f = null) => RuleEngine.NewConfig(f);
    public static Config Pooled() => RuleEngine.NewConfig(c => c.Pool = new WorkerPool());
    public static string Id() => Str.RandomStr(10);
    public static IRuleEngine New(string id, string dsl, Config? config = null, params IAspect[] aspects) =>
        RuleEnginePool.Default.New(id, dsl, aspects.Length > 0 ? [Options.WithConfig(config ?? Config()), Options.WithAspects(aspects)] : [Options.WithConfig(config ?? Config())]);
    public static void Del(string id) => RuleEnginePool.Default.Del(id);
    public static Metadata Md(params (string K, string V)[] items) => Metadata.From(items.Select(i => KeyValuePair.Create(i.K, i.V)));
    public static RuleMsg Msg(string type, string data, Metadata? md = null, string dataType = DataTypes.Json) => RuleMsg.New(0, type, dataType, md, data);

    /// <summary>
    /// A client for tests that restart a server: it opens a connection for every request. One kept from before the restart can fail
    /// with "connection reset", since Linux may send the server's close late when memory is short.
    /// </summary>
    public static HttpClient Http() => new(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.Zero });

    public static async Task Until(Func<bool> cond, int ms = 5000, string what = "condition")
    {
        var end = Environment.TickCount64 + ms;
        while (!cond())
        {
            if (Environment.TickCount64 > end) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(2);
        }
    }

    public static async Task<(RuleMsg Msg, Exception? Err, string Relation)> Run(IRuleEngine e, RuleMsg msg, params RuleContextOption[] opts)
    {
        var tcs = new TaskCompletionSource<(RuleMsg, Exception?, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        e.OnMsg(msg, [.. opts, Options.OnEnd((_, m, err, r) => tcs.TrySetResult((m, err, r)))]);
        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public static string Js(string id, string? script = null) => GoJson.Serialize(new Dict
    {
        ["id"] = id, ["type"] = "jsTransform", ["name"] = id,
        ["configuration"] = new Dict { ["jsScript"] = script ?? $"msg='{id}'; return {{'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':dataType}};" },
    });

    public static string Chain(string id, IEnumerable<string> nodes, IEnumerable<(string From, string To, string Type)> conns, string info = "")
    {
        var connections = conns.Select(c => GoJson.Serialize(new Dict { ["fromId"] = c.From, ["toId"] = c.To, ["type"] = c.Type }));
        return "{\"ruleChain\":{\"id\":\"" + id + "\",\"name\":\"" + id + "\"" + info + "},\"metadata\":{\"nodes\":[" + string.Join(',', nodes) + "],\"connections\":[" + string.Join(',', connections) + "]}}";
    }

    public static IEnumerable<(string, string, string)> Success(params (string, string)[] c) => c.Select(x => (x.Item1, x.Item2, "Success"));
}

/// <summary>Reads a value from context into metadata, then upper-cases the payload.</summary>
internal sealed class UpperNode : NodeBase
{
    public override string Type => "test/upper";
    public override INode New() => new UpperNode();
    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        msg.SetData(msg.GetData().ToUpperInvariant());
        if (ctx.Context.Value(T.ShareKey) is { } v) msg.Metadata.PutValue(T.ShareKey, v.ToString()!);
        ctx.Context = ctx.Context.WithValue(T.AddShareKey, T.AddShareValue);
        ctx.TellSuccess(msg);
    }
}

internal sealed class TimeNode : NodeBase
{
    public override string Type => "test/time";
    public override INode New() => new TimeNode();
    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        msg.Metadata.PutValue("timestamp", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        if (ctx.Context.Value(T.ShareKey) is { } v) msg.Metadata.PutValue(T.ShareKey, v.ToString()!);
        if (ctx.Context.Value(T.AddShareKey) is { } a) msg.Metadata.PutValue(T.AddShareKey, a.ToString()!);
        ctx.TellSuccess(msg);
    }
}
