namespace RuleGo.Components.Common;

public sealed class BreakNode : NodeBase, IComponentDef
{
    public const string MdKeyBreak = "_break", MdValueBreak = "1";
    public override string Type => "break";
    public override INode New() => new BreakNode();
    protected override void OnMsg(IRuleContext ctx, RuleMsg msg) { msg.Metadata.PutValue(MdKeyBreak, MdValueBreak); ctx.TellSuccess(msg); }
    public ComponentForm Def() => new() { Desc = "Break out of a for loop. Sets _break flag in metadata to signal the for node to stop iterating", RelationTypes = [RelationTypes.Success] };
}

public sealed class CommentNode : NodeBase, IComponentDef
{
    public override string Type => "comment";
    public override INode New() => new CommentNode();
    protected override void OnMsg(IRuleContext ctx, RuleMsg msg) => ctx.TellSuccess(msg);
    public ComponentForm Def() => new() { Desc = "Comment node for visual editor annotations. Passes messages through unchanged", RelationTypes = [RelationTypes.Success] };
}

public sealed class EndNode : NodeBase, IComponentDef
{
    public override string Type => Keys.NodeTypeEnd;
    public override INode New() => new EndNode();
    protected override void OnMsg(IRuleContext ctx, RuleMsg msg) => ctx.DoOnEnd(msg, ctx.GetErr(), ctx.GetRelationTypes() is [var r, ..] ? r : "");
    public ComponentForm Def() => new() { Desc = "End node that triggers the rule chain end callback. Replaces default branch ending behavior", RelationTypes = [] };
}

public sealed class ForkNode : NodeBase, IComponentDef
{
    public override string Type => "fork";
    public override INode New() => new ForkNode();
    protected override void OnMsg(IRuleContext ctx, RuleMsg msg) => ctx.TellSuccess(msg);
    public ComponentForm Def() => new() { Desc = "Parallel gateway that broadcasts message to all connected outbound relations. Use with join to collect results", RelationTypes = [RelationTypes.Success] };
}

/// <summary>Where a loop body runs: a node in this chain, or another chain.</summary>
internal static class LoopTarget
{
    public const string KeyLoopIndex = "_loopIndex", KeyLoopKey = "_loopKey", KeyLoopItem = "_loopItem";
    public const int DoNotProcess = 0, MergeValues = 1, ReplaceValues = 2, AsyncProcess = 3;

    public static RuleNodeId Parse(string target) => target.Split(':') switch
    {
        [var id] => new(id.Trim()),
        [var kind, var id] => new(id.Trim(), kind.Trim() == "chain" ? ComponentType.Chain : ComponentType.Node),
        _ => throw new RuleGoException("do variable should be nodeId or chain:chainId style"),
    };

    /// <summary>Runs the body once and waits for every branch. Returns the last message and all outputs.</summary>
    public static async Task<(RuleMsg? Last, List<string> Outputs)> RunAsync(IRuleContext ctx, Context loop, RuleNodeId target, RuleMsg msg, bool mergeMetadata)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new Lock();
        var outputs = new List<string>();
        RuleMsg? last = null;
        Exception? error = null;
        void OnEnd(IRuleContext? c, RuleMsg m, Exception? err, string relation)
        {
            lock (gate)
            {
                if (err is not null) { error = err; return; }
                last = m;
                if (mergeMetadata) m.Metadata.ForEach((k, v) => { msg.Metadata.PutValue(k, v); return true; });
                outputs.Add(m.GetData());
            }
        }
        if (target.Type == ComponentType.Chain)
        {
            if (ctx is Engine.DefaultRuleContext d && d.GetRuleChainPool().Get(target.Id) is null)
                throw Errors.Wrap($"ruleChain id={target.Id} not found", Errors.RuleChainNotFound);
            _ = ctx.TellFlow(target.Id, msg, Options.WithContext(loop), Options.OnEnd(OnEnd), Options.OnAllNodeCompleted(() => done.TrySetResult()));
        }
        else _ = ctx.TellNode(loop, target.Id, msg, false, OnEnd, () => done.TrySetResult());
        await done.Task.ConfigureAwait(false);
        if (error is not null) throw error;
        if (loop.Err is { } cancelled) throw cancelled;
        return (last, outputs);
    }

    public static IEnumerable<object?> ToList(string dataType, List<string> outputs) =>
        outputs.Select(o => dataType == DataTypes.Json && GoJson.TryParse(o, out var v) ? v : o);

    /// <summary>Merge mode's data: the outputs collected over all iterations as a JSON array, null when there were none.</summary>
    public static string Merged(List<object?> results) => GoJson.Serialize(results.Count == 0 ? null : results);

    public static bool TakeBreak(RuleMsg msg)
    {
        if (msg.Metadata.GetValue(BreakNode.MdKeyBreak) != BreakNode.MdValueBreak) return false;
        msg.Metadata.Delete(BreakNode.MdKeyBreak);
        return true;
    }
}

public sealed class ForNodeConfiguration
{
    [Field("Range", "Target to iterate: msg.items, metadata.list, 1..5, or expression. Empty=msg payload")] public string Range { get; set; } = "";
    [Field("Do", "Node ID or sub-chain to process each item. Format: {nodeId} or chain:{chainId}", Required = true)] public string Do { get; set; } = "";
    [Field("Mode", "0=ignore results, 1=merge into array, 2=replace msg each iteration, 3=async fire-and-forget")] public int Mode { get; set; }
}

public sealed class ForNode : NodeBase, IDesc
{
    private RuleNodeId _do;
    private ExprTemplate? _range;
    public ForNodeConfiguration Config { get; } = new() { Range = "1..3" };
    public override string Type => "for";
    public override INode New() => new ForNode();
    public string Desc => "Iterate over collections with range expression. do specifies processing node/chain. mode: 0=ignore, 1=merge, 2=replace, 3=async. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Config.Range = Config.Range.Trim();
        if (Config.Range.Length > 0)
        {
            try { _range = new(Config.Range); } catch (RuleGoException e) { throw Errors.Wrap("failed to create range template", e); }
        }
        Config.Do = Config.Do.Trim();
        if (Config.Do.Length == 0) throw new RuleGoException("do is empty");
        _do = LoopTarget.Parse(Config.Do);
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var input = msg.GetData();
        var results = new List<object?>();
        using var loop = ctx.Context.WithCancel();
        try
        {
            var (items, setsData) = Items(Source(ctx, msg, input));
            var index = 0;
            foreach (var (key, item) in items)
            {
                Expose(msg, index, key, item, setsData);
                msg = await StepAsync(ctx, loop.Context, msg, results).ConfigureAwait(false);
                if (LoopTarget.TakeBreak(msg)) break;
                index++;
            }
        }
        catch (Exception e) { await ctx.TellFailure(msg, e as RuleGoException ?? new RuleGoException(e.Message, e)); return; }
        Finish(msg, input, results);
        await ctx.TellSuccess(msg);
    }

    /// <summary>The range expression's value, else the message data as JSON, else the data as text.</summary>
    private object? Source(IRuleContext ctx, RuleMsg msg, string input)
    {
        if (_range is not null) return _range.Execute(NodeUtils.GetEnv(ctx, msg));
        return GoJson.TryParse(input, out var parsed) ? parsed : input;
    }

    /// <summary>Numeric ranges expose the item through metadata only; collections also become the message payload.</summary>
    private static (IEnumerable<(string? Key, object? Item)> Items, bool SetsData) Items(object? data) => data switch
    {
        long[] a => (a.Select(x => ((string?)null, (object?)x)), false),
        List<object?> l => (l.Select(x => ((string?)null, x)), true),
        Dict m => (m.Select(p => ((string?)p.Key, p.Value)), true),
        _ => throw new RuleGoException("must array slice or struct type"),
    };

    /// <summary>Index, key and item into metadata; the item as data too, except after the first in replace mode.</summary>
    private void Expose(RuleMsg msg, int index, string? key, object? item, bool setsData)
    {
        var text = Str.ToString(item);
        msg.Metadata.PutValue(LoopTarget.KeyLoopIndex, index.ToString(CultureInfo.InvariantCulture));
        if (key is not null) msg.Metadata.PutValue(LoopTarget.KeyLoopKey, key);
        if (setsData && (Config.Mode != LoopTarget.ReplaceValues || index == 0)) msg.SetData(text);
        msg.Metadata.PutValue(LoopTarget.KeyLoopItem, text);
    }

    /// <summary>One run of the do target in the configured mode; returns the message the loop continues with.</summary>
    private async ValueTask<RuleMsg> StepAsync(IRuleContext ctx, Context loop, RuleMsg msg, List<object?> results)
    {
        if (Config.Mode == LoopTarget.AsyncProcess)
        {
            StartAsync(ctx, msg.Copy());
            return msg;
        }
        var (last, outputs) = await LoopTarget.RunAsync(ctx, loop, _do, msg, true).ConfigureAwait(false);
        if (Config.Mode == LoopTarget.MergeValues) results.AddRange(LoopTarget.ToList(msg.DataType, outputs));
        return Config.Mode == LoopTarget.ReplaceValues && last is not null ? last : msg;
    }

    /// <summary>Async mode: start the do target on a copy without waiting; stop if the rule context was cancelled.</summary>
    private void StartAsync(IRuleContext ctx, RuleMsg copy)
    {
        if (_do.Type == ComponentType.Chain) _ = ctx.TellFlow(_do.Id, copy, Options.WithContext(ctx.Context));
        else _ = ctx.TellNode(ctx.Context, _do.Id, copy, false, null, null);
        if (ctx.Context.Err is { } cancelled) throw cancelled;
    }

    /// <summary>Ignore and async modes restore the input; merge mode sets the collected outputs, null when there were none.</summary>
    private void Finish(RuleMsg msg, string input, List<object?> results)
    {
        if (Config.Mode is LoopTarget.DoNotProcess or LoopTarget.AsyncProcess) msg.SetData(input);
        else if (Config.Mode == LoopTarget.MergeValues) msg.SetData(LoopTarget.Merged(results));
    }
}

public sealed class WhileNodeConfiguration
{
    [Field("Condition", "Expression checked each iteration. Loop continues while true; the referenced field must be updated by the do branch. Example: ${msg.count} < 10", Required = true)] public string Condition { get; set; } = "";
    [Field("Do", "Node ID or sub-chain per iteration. Format: {nodeId} or chain:{chainId}", Required = true)] public string Do { get; set; } = "";
    [Field("Mode", "0=ignore results, 1=merge into array, 2=replace msg")] public int Mode { get; set; }
}

public sealed class WhileNode : NodeBase, IDesc
{
    private RuleNodeId _do;
    private ExprTemplate? _condition;
    public WhileNodeConfiguration Config { get; } = new() { Mode = LoopTarget.ReplaceValues };
    public override string Type => "while";
    public override INode New() => new WhileNode();
    public string Desc => "While loop that repeatedly executes do node/chain while condition is true. condition uses el expression. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Config.Condition = Config.Condition.Trim();
        if (Config.Condition.Length == 0) throw new RuleGoException("condition is empty");
        try { _condition = new(Config.Condition); } catch (RuleGoException e) { throw Errors.Wrap("failed to create condition template", e); }
        Config.Do = Config.Do.Trim();
        if (Config.Do.Length == 0) throw new RuleGoException("do is empty");
        _do = LoopTarget.Parse(Config.Do);
    }

    private static bool Truthy(object? v) => v switch
    {
        bool b => b,
        string s => s.Equals("true", StringComparison.OrdinalIgnoreCase),
        _ => ExprRuntime.IsNumber(v) && ExprRuntime.ToFloat(v) != 0,
    };

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var original = msg.Copy();
        var results = new List<object?>();
        using var loop = ctx.Context.WithCancel();
        try
        {
            for (var index = 0; ; index++)
            {
                msg.Metadata.PutValue(LoopTarget.KeyLoopIndex, index.ToString(CultureInfo.InvariantCulture));
                if (!Truthy(_condition!.Execute(NodeUtils.GetEnv(ctx, msg)))) break;
                var (last, outputs) = await LoopTarget.RunAsync(ctx, loop.Context, _do, msg, false).ConfigureAwait(false);
                if (Config.Mode == LoopTarget.MergeValues) results.AddRange(LoopTarget.ToList(msg.DataType, outputs));
                msg = last ?? msg;
                if (LoopTarget.TakeBreak(msg)) break;
            }
        }
        catch (Exception e) { await ctx.TellFailure(msg, e as RuleGoException ?? new RuleGoException(e.Message, e)); return; }
        await ctx.TellSuccess(Finish(msg, original, results));
    }

    /// <summary>Ignore mode answers with the original message; merge mode sets the collected outputs.</summary>
    private RuleMsg Finish(RuleMsg msg, RuleMsg original, List<object?> results)
    {
        if (Config.Mode == LoopTarget.DoNotProcess) return original;
        if (Config.Mode == LoopTarget.MergeValues) msg.SetData(LoopTarget.Merged(results));
        return msg;
    }
}

public sealed class GroupActionNodeConfiguration
{
    [Field("Match Relation", "Relation type to match: Success, Failure, True, False, or custom. Default: Success")] public string MatchRelationType { get; set; } = "";
    [Field("Match Count", "Nodes that must match relation type. 0=all must match for Success")] public int MatchNum { get; set; }
    [Field("Node IDs", "Comma-separated node IDs or string array", Required = true)] public object? NodeIds { get; set; }
    [Field("Timeout", "Execution timeout in seconds, default 30")] public int Timeout { get; set; }
    [Field("Merge to Map", "true=merge all outputs into {nodeId: result} map")] public bool MergeToMap { get; set; }
}

public sealed class GroupActionNode : NodeBase, IDesc
{
    public GroupActionNodeConfiguration Config { get; } = new() { MatchRelationType = RelationTypes.Success, Timeout = 30 };
    public List<string> NodeIdList { get; private set; } = [];
    public override string Type => "groupAction";
    public override INode New() => new GroupActionNode();
    public string Desc => "Group multiple nodes and execute asynchronously. Route based on matchRelationType and matchNum conditions. Supports timeout and output merging. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.Timeout <= 0) Config.Timeout = 30;
        NodeIdList = NodeUtils.ToNodeIds(Config.NodeIds);
        Config.MatchRelationType = Config.MatchRelationType.Trim() is { Length: > 0 } m ? m : RelationTypes.Success;
        if (Config.MatchNum <= 0 || Config.MatchNum > NodeIdList.Count) Config.MatchNum = NodeIdList.Count;
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        if (NodeIdList.Count == 0) { await ctx.TellFailure(msg, new RuleGoException("nodeIds is empty")); return; }
        var group = new GroupRun(Config, NodeIdList.Count, msg.Copy());
        using var timeout = ctx.Context.WithTimeout(TimeSpan.FromSeconds(Config.Timeout));
        foreach (var (index, id) in NodeIdList.Index())
            _ = ctx.TellNode(timeout.Context, id, msg.Copy(), true, (c, m, err, relation) => group.End(index, c, m, err, relation), null);
        try { await group.Result.WaitAsync(timeout.Context.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!group.Result.IsCompletedSuccessfully)
        {
            await ctx.TellFailure(group.Wrapper, Errors.Wrap($"groupAction timeout: {group.Progress()}", timeout.Context.Err!));
            return;
        }
        catch (OperationCanceledException) { }
        await ctx.TellNext(group.Wrapper, group.Result.Result ? RelationTypes.Success : RelationTypes.Failure);
    }

    /// <summary>
    /// One group call: members end concurrently, so every count and slot is written under one lock. The group decides once,
    /// when enough members matched or all ended, and writes the merged outputs into the wrapper.
    /// </summary>
    private sealed class GroupRun(GroupActionNodeConfiguration config, int members, RuleMsg wrapper)
    {
        private readonly Lock _gate = new();
        private readonly WrapperMsg?[] _msgs = new WrapperMsg?[members];
        private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _ended, _matched;

        public RuleMsg Wrapper => wrapper;
        public Task<bool> Result => _result.Task;

        public string Progress()
        {
            lock (_gate) return $"{_ended}/{members} nodes completed, matched {_matched}/{config.MatchNum}";
        }

        public void End(int index, IRuleContext? c, RuleMsg m, Exception? err, string relation)
        {
            lock (_gate)
            {
                _msgs[index] = new(m, err?.Message ?? "", c?.GetSelfId() ?? "");
                if (relation == config.MatchRelationType) _matched++;
                _ended++;
                if (_result.Task.IsCompleted || (_matched < config.MatchNum && _ended < members)) return;
                Merge();
                _result.TrySetResult(_matched >= config.MatchNum);
            }
        }

        /// <summary>As in Go, the map form merges branch metadata; the list form strips it.</summary>
        private void Merge()
        {
            if (!config.MergeToMap)
            {
                wrapper.SetData(GoJson.Serialize(MergeUtils.WithoutMetadata(_msgs)));
                return;
            }
            MergeUtils.Metadata(_msgs, wrapper);
            wrapper.DataType = DataTypes.Json;
            wrapper.SetData(GoJson.Serialize(MergeUtils.ToMap(_msgs)));
        }
    }
}

public sealed class JoinNodeConfiguration
{
    [Field("Timeout", "Timeout waiting for all branches in seconds, default 30")] public int Timeout { get; set; }
    [Field("Merge to Map", "true=merge all branch outputs into {branchName: result} map, false=use last message")] public bool MergeToMap { get; set; }
}

public sealed class JoinNode : NodeBase, IDesc
{
    public JoinNodeConfiguration Config { get; } = new() { Timeout = 30 };
    public override string Type => "join";
    public override INode New() => new JoinNode();
    public string Desc => "Wait for all incoming branches to deliver results and merge them. Branches not connected to this node do not block it; conditionally skipped branches are released when their common ancestor completes. mergeToMap=true creates {branchName: result} map. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.Timeout <= 0) Config.Timeout = 30;
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var wrapper = msg.Copy();
        var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = ctx.Context.WithTimeout(TimeSpan.FromSeconds(Config.Timeout));
        var first = ctx.TellCollect(msg, list =>
        {
            if (timeout.Context.IsDone) return;
            wrapper.DataType = DataTypes.Json;
            var err = MergeUtils.Metadata(list, wrapper);
            wrapper.SetData(Config.MergeToMap ? GoJson.Serialize(MergeUtils.ToMap(list)) : GoJson.Serialize(MergeUtils.WithoutMetadata(list)));
            done.TrySetResult(err);
        });
        if (!first) return;
        Exception? error;
        try { error = await done.Task.WaitAsync(timeout.Context.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { error = timeout.Context.Err; }
        if (error is not null) await ctx.TellFailure(wrapper, error); else await ctx.TellSuccess(wrapper);
    }
}

public sealed class RefNodeConfiguration
{
    [Field("Target ID", "Target node ID. Format: {nodeId} or {chainId}:{nodeId}", Required = true, Component = """{"type":"RuleChainSelector","nodePicker":true,"allowSelf":true,"requireNode":true}""")]
    public string TargetId { get; set; } = "";
    [Field("Tell Chain", "true=execute entire chain from target, false=execute target node only")] public bool TellChain { get; set; }
}

public sealed class RefNode : NodeBase, IComponentDef
{
    private Template? _target;
    public RefNodeConfiguration Config { get; } = new();
    public override string Type => "ref";
    public override INode New() => new RefNode();

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.TargetId.Length == 0) throw new RuleGoException("targetId is empty");
        _target = Template.Create(Config.TargetId);
        if (!_target.HasVar) Parse(Config.TargetId);
    }

    private static (string Chain, string Node) Parse(string target) => target.Split(':', StringSplitOptions.TrimEntries) switch
    {
        [""] => throw new RuleGoException("nodeId is empty"),
        [var n] => ("", n),
        ["", _] or [_, ""] => throw new RuleGoException("chainId or nodeId is empty"),
        [var c, var n] => (c, n),
        _ => throw new RuleGoException("invalid targetId format, expected 'nodeId' or 'chainId:nodeId'"),
    };

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        string chain, node;
        try { (chain, node) = Parse((_target!.HasVar ? Str.ToString(_target.Execute(NodeUtils.GetEnvAndMetadata(ctx, msg))) : Config.TargetId).Trim()); }
        catch (RuleGoException e) { await ctx.TellFailure(msg, e); return; }
        await ctx.TellChainNode(ctx.Context, chain, node, msg, !Config.TellChain, (_, m, err, relation) =>
        {
            if (err is not null) ctx.TellFailure(msg, err); else ctx.TellNext(m, relation);
        }, null);
    }

    public ComponentForm Def() => new()
    {
        Desc = "Reference and execute a node from same or different rule chain. Format: {nodeId} or {chainId}:{nodeId}. targetId supports ${msg.x}/${metadata.x}/${global.x}/${vars.x} dynamic values. tellChain=true executes entire sub-chain",
        RelationTypes = [RelationTypes.Success, RelationTypes.Failure, RelationTypes.True, RelationTypes.False],
    };
}

public sealed class Case
{
    [JsonName("case"), Field("Condition", "Boolean expression, e.g. msg.temperature > 50. Variables: msg, metadata, type", Required = true)] public string Condition { get; set; } = "";
    [Field("Then", "Connection type name when matched, corresponds to connections type", Required = true)] public string Then { get; set; } = "";
}

public sealed class SwitchNodeConfiguration
{
    [Field("Cases", "Condition-expression pairs evaluated in order. First match determines route. then value is the connection type", Required = true)] public List<Case>? Cases { get; set; }
}

public class SwitchNode : NodeBase, IDesc, ICategory
{
    private protected List<(string Relation, ExprTemplate Template)> Programs = [];
    public SwitchNodeConfiguration Config { get; } = new()
    {
        Cases = [new() { Condition = "msg.temperature>=20 && msg.temperature<=50", Then = "Case1" }, new() { Condition = "msg.temperature>50", Then = "Case2" }],
    };
    public override string Type => "switch";
    public override INode New() => new SwitchNode();
    public string Category => "common";
    public virtual string Desc => "Exclusive conditional routing. Evaluates cases in order, first match determines route. then value is the connection type. Unmatched goes to Default";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Programs = [.. (Config.Cases ?? []).Select(c => (c.Then, new ExprTemplate(c.Condition)))];
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        var env = NodeUtils.GetEnv(ctx, msg);
        foreach (var (relation, template) in Programs)
        {
            try { if (template.Execute(env) is true) { ctx.TellNext(msg, relation); return; } }
            catch (RuleGoException e) { ctx.Config.Logger?.Debug($"switch node [{ctx.GetSelfId()}] case [{relation}] evaluation skipped: {e.Message}"); }
        }
        ctx.TellNext(msg, RelationTypes.Default);
    }
}

public sealed class InclusiveNode : SwitchNode
{
    public override string Type => "inclusive";
    public override INode New() => new InclusiveNode();
    public override string Desc => "Inclusive gateway that evaluates all cases and routes to ALL matching branches simultaneously. Unmatched goes to Default. Same config as switch node";

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        string[] matched;
        try
        {
            var env = NodeUtils.GetEnv(ctx, msg);
            matched = [.. Programs.Where(p => p.Template.Execute(env) is true).Select(p => p.Relation)];
        }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        ctx.TellNext(msg, matched.Length > 0 ? matched : [RelationTypes.Default]);
    }
}
