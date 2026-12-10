namespace RuleGo.Components.Filter;

public sealed class ExprFilterNodeConfiguration
{
    [Field("Expression", "Boolean expression for filtering. Available: id, ts, data, msg, metadata, type, dataType. Example: msg.temperature > 50", Required = true)]
    public string Expr { get; set; } = "";
}

public sealed class ExprFilterNode : NodeBase, IDesc
{
    private ExprTemplate? _expr;
    public ExprFilterNodeConfiguration Config { get; } = new();
    public override string Type => "exprFilter";
    public override INode New() => new ExprFilterNode();
    public string Desc => "Filter messages using expr-lang expressions. Expression must return boolean. Routes to True/False. Variables: id, ts, data, msg, metadata, type, dataType";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (string.IsNullOrWhiteSpace(Config.Expr)) throw new RuleGoException("expr can not be empty");
        try { _expr = new(Config.Expr); } catch (RuleGoException e) { throw Errors.Wrap("failed to create expression template", e); }
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        object? r;
        try { r = _expr!.Execute(NodeUtils.GetEnv(ctx, msg)); }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        ctx.TellNext(msg, r is true ? RelationTypes.True : RelationTypes.False);
    }
}

public sealed class FieldFilterNodeConfiguration
{
    [Field("Check All Keys", "true=ALL fields must exist, false=ANY field exists is sufficient")] public bool CheckAllKeys { get; set; }
    [Field("Data Fields", "Comma-separated field names to check in message data (JSON only)")] public string DataNames { get; set; } = "";
    [Field("Metadata Fields", "Comma-separated field names to check in message metadata")] public string MetadataNames { get; set; } = "";
}

public sealed class FieldFilterNode : NodeBase, IDesc
{
    public FieldFilterNodeConfiguration Config { get; } = new();
    public string[] DataNamesList { get; private set; } = [];
    public string[] MetadataNamesList { get; private set; } = [];
    public override string Type => "fieldFilter";
    public override INode New() => new FieldFilterNode();
    public string Desc => "Filter messages by checking existence of specified fields in message data (JSON) and metadata. checkAllKeys controls AND/OR logic. Routes to True/False";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        const StringSplitOptions o = StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries;
        DataNamesList = Config.DataNames.Split(',', o);
        MetadataNamesList = Config.MetadataNames.Split(',', o);
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        var data = new Dict();
        if (msg.DataType == DataTypes.Json)
        {
            try { data = GoJson.Parse(msg.GetData()) as Dict ?? throw new RuleGoException("json: cannot unmarshal value into Go value of type map[string]interface {}"); }
            catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        }
        var ok = Config.CheckAllKeys
            ? MetadataNamesList.All(msg.Metadata.Has) && DataNamesList.All(data.ContainsKey)
            : MetadataNamesList.Any(msg.Metadata.Has) || DataNamesList.Any(data.ContainsKey);
        ctx.TellNext(msg, ok ? RelationTypes.True : RelationTypes.False);
    }
}

public sealed class GroupFilterNodeConfiguration
{
    [Field("All Matches", "true=AND logic (all must pass), false=OR logic (any passes)")] public bool AllMatches { get; set; }
    [Field("Node IDs", "Comma-separated filter node IDs or string array", Required = true)] public object? NodeIds { get; set; }
    [Field("Timeout", "Execution timeout in seconds, default 30")] public int Timeout { get; set; }
}

public sealed class GroupFilterNode : NodeBase, IDesc
{
    public GroupFilterNodeConfiguration Config { get; } = new() { Timeout = 30 };
    public List<string> NodeIdList { get; private set; } = [];
    public override string Type => "groupFilter";
    public override INode New() => new GroupFilterNode();
    public string Desc => "Group multiple filter nodes and evaluate collectively. allMatches=true requires all to pass (AND), false requires any to pass (OR). Routes to True/False";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.Timeout <= 0) Config.Timeout = 30;
        NodeIdList = NodeUtils.ToNodeIds(Config.NodeIds);
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        if (NodeIdList.Count == 0) { await ctx.TellFailure(msg, new RuleGoException("nodeIds is empty")); return; }
        var vote = new Vote(NodeIdList.Count, Config.AllMatches);
        using var timeout = ctx.Context.WithTimeout(TimeSpan.FromSeconds(Config.Timeout));
        foreach (var id in NodeIdList) _ = ctx.TellNode(timeout.Context, id, msg.Copy(), true, (_, _, _, relation) => vote.Record(relation), null);
        if (await DecideAsync(vote, timeout.Context.Token).ConfigureAwait(false) is { } passed) await ctx.TellNext(msg, passed ? RelationTypes.True : RelationTypes.False);
        else await ctx.TellFailure(msg, Errors.Wrap($"groupFilter timeout: {vote.Ended}/{NodeIdList.Count} nodes completed in {Config.Timeout}s", timeout.Context.Err!));
    }

    /// <summary>The verdict, or null on timeout; a verdict that raced the timeout still counts.</summary>
    private static async Task<bool?> DecideAsync(Vote vote, CancellationToken ct)
    {
        try { return await vote.Result.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (vote.Result.Task.IsCompletedSuccessfully) { return vote.Result.Task.Result; }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary>
    /// Counts the members' answers. One answer decides early (a False when all must match, a True when any may);
    /// otherwise the verdict comes when every member has answered.
    /// </summary>
    private sealed class Vote(int members, bool allMatches)
    {
        private int _ended, _passed;
        public TaskCompletionSource<bool> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Ended => Volatile.Read(ref _ended);

        public void Record(string relation)
        {
            var ok = relation == RelationTypes.True;
            if (ok) Interlocked.Increment(ref _passed);
            var n = Interlocked.Increment(ref _ended);
            if (ok != allMatches) Result.TrySetResult(ok);
            else if (n >= members) Result.TrySetResult(allMatches ? Volatile.Read(ref _passed) >= members : Volatile.Read(ref _passed) > 0);
        }
    }
}

public sealed class JsFilterNodeConfiguration
{
    [Field("Filter Script", "JavaScript expression that returns true to pass, false to reject. Available variables: msg (message body), metadata, msgType (message type)", Required = true)]
    public string JsScript { get; set; } = "";
}

public sealed class JsFilterNode : NodeBase, IDesc
{
    private JsEngine? _js;
    public JsFilterNodeConfiguration Config { get; } = new() { JsScript = "return msg.temperature > 50;" };
    public override string Type => "jsFilter";
    public override INode New() => new JsFilterNode();
    public string Desc => "Filter messages using a JavaScript expression. Returns true routes to True, false routes to False. Available variables: msg (message body), metadata, msgType, dataType";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        _js = JsEngine.Wrapped(ruleConfig, $"function Filter(msg, metadata, msgType, dataType) {{\n{Config.JsScript}\n}}", configuration);
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        object? r;
        try { r = _js!.Execute(ctx, "Filter", NodeUtils.GetDataByType(msg), msg.Metadata.Values(), msg.Type, msg.DataType); }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        ctx.TellNext(msg, r is true ? RelationTypes.True : RelationTypes.False);
    }
}

public sealed class JsSwitchNodeConfiguration
{
    [Field("Switch Script", "JavaScript script that returns an array of routing relation types. Example: return ['route1','route2'];", Required = true)]
    public string JsScript { get; set; } = "";
}

public sealed class JsSwitchNode : NodeBase, IDesc
{
    public static readonly RuleGoException ReturnFormatError = new("return the value is not an array");
    private JsEngine? _js;
    private string _default = RelationTypes.Default;
    public JsSwitchNodeConfiguration Config { get; } = new() { JsScript = "return ['msgType1','msgType2'];" };
    public override string Type => "jsSwitch";
    public override INode New() => new JsSwitchNode();
    public string Desc => "Use JavaScript to determine message routing paths. The script must return an array of relation type strings. Available variables: msg, metadata, msgType, dataType";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        _js = new(ruleConfig, $"function Switch(msg, metadata, msgType, dataType) {{ {Config.JsScript} }}", NodeUtils.GetVars(configuration));
        if (ruleConfig.Properties.GetValue(RelationTypes.DefaultRelationTypeKey) is { Length: > 0 } v) _default = v;
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        object? r;
        try { r = _js!.Execute(ctx, "Switch", NodeUtils.GetDataByType(msg), msg.Metadata.Values(), msg.Type, msg.DataType); }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        if (r is not List<object?> list) { ctx.TellFailure(msg, ReturnFormatError); return; }
        foreach (var rel in list) ctx.TellNextOrElse(msg, _default, Str.ToString(rel));
    }
}

public sealed class MsgTypeSwitchNode : NodeBase, IComponentDef
{
    private string _default = RelationTypes.Default;
    public override string Type => "msgTypeSwitch";
    public override INode New() => new MsgTypeSwitchNode();
    public override void Init(Config ruleConfig, Configuration configuration)
    {
        if (ruleConfig.Properties.GetValue(RelationTypes.DefaultRelationTypeKey) is { Length: > 0 } v) _default = v;
    }
    protected override void OnMsg(IRuleContext ctx, RuleMsg msg) => ctx.TellNextOrElse(msg, _default, msg.Type);
    public ComponentForm Def() => new() { Desc = "Route messages to connections matching their msgType. No configuration needed. Unmatched goes to Default", RelationTypes = [] };
}
