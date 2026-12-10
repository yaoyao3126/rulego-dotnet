namespace RuleGo.Aspects;

/// <summary>Emits user-defined log lines before/after nodes and at chain end, optionally to a handler chain.</summary>
public sealed class BusinessLogAspect : IBeforeAspect, IAfterAspect, IEndAspect, IOnChainBeforeInitAspect, IOnNodeBeforeInitAspect
{
    public const string MetaScope = "scope", MetaChainId = "chainId", MetaNodeId = "nodeId", MetaNodeName = "nodeName", MetaMsgId = "msgId", MetaPhase = "phase",
        MetaRelation = "relationType", MetaError = "error", MetaTs = "ts", MetaEventFlag = "_logEvent", MetaRenderError = "renderError";

    private sealed record NodeLog(string Name, Template? Before, string BeforeRaw, Template? After, string AfterRaw);
    private sealed record State(string HandlerId, bool ChainEnd, System.Collections.Immutable.ImmutableDictionary<string, NodeLog> Nodes);

    private State? _state;

    public int Order => 950;
    public IAspect New() => new BusinessLogAspect();

    public void OnChainBeforeInit(Config config, RuleChain def)
    {
        var c = def.Info.Configuration;
        var events = c?.GetValueOrDefault(Keys.LogEvents) as System.Collections.IEnumerable;
        _state = new((c?.GetValueOrDefault(Keys.LogHandler) as string)?.Trim() ?? "",
            events is not null and not string && events.Cast<object?>().Any(e => e is Keys.LogEventChainEnd),
            System.Collections.Immutable.ImmutableDictionary<string, NodeLog>.Empty);
    }

    public void OnNodeBeforeInit(Config config, RuleNode def)
    {
        if (def.LogConfig is not { } lc || (lc.Before.Length == 0 && lc.After.Length == 0)) return;
        Template? Compile(string t)
        {
            if (t.Length == 0) return null;
            try { return Template.Create(t); }
            catch (RuleGoException e) { config.Logger?.Warn("business log template compile failed, skipped: " + e.Message); return null; }
        }
        var log = new NodeLog(def.Name, Compile(lc.Before), lc.Before, Compile(lc.After), lc.After);
        if (log.Before is null && log.After is null) return;
        var s = _state ?? new("", false, System.Collections.Immutable.ImmutableDictionary<string, NodeLog>.Empty);
        _state = s with { Nodes = s.Nodes.SetItem(def.Id, log) };
    }

    public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) =>
        _state is { } s && (s.ChainEnd || (ctx?.Self is not null && s.Nodes.ContainsKey(ctx.GetSelfId())));

    private static bool IsLogEvent(RuleMsg msg) => msg.Metadata.GetValue(MetaEventFlag).Length > 0;

    public RuleMsg Before(IRuleContext ctx, RuleMsg msg, string relationType)
    {
        if (_state is { } s && s.Nodes.TryGetValue(ctx.GetSelfId(), out var l) && l.Before is not null && !IsLogEvent(msg))
        {
            var (content, renderErr) = Render(l.Before, l.BeforeRaw, ctx, msg);
            Emit(ctx, s, msg, "node", ctx.GetSelfId(), l.Name, "in", content, renderErr, "", null);
        }
        return msg;
    }

    public RuleMsg After(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType)
    {
        if (_state is { } s && s.Nodes.TryGetValue(ctx.GetSelfId(), out var l) && l.After is not null && !IsLogEvent(msg))
        {
            var (content, renderErr) = Render(l.After, l.AfterRaw, ctx, msg);
            Emit(ctx, s, msg, "node", ctx.GetSelfId(), l.Name, "out", content, renderErr, relationType, err);
        }
        return msg;
    }

    public RuleMsg End(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType)
    {
        if (_state is { ChainEnd: true } s && !IsLogEvent(msg)) Emit(ctx, s, msg, "chain", "", "", "end", msg.GetData(), "", relationType, err);
        return msg;
    }

    private static (string, string) Render(Template tpl, string raw, IRuleContext ctx, RuleMsg msg)
    {
        var env = ctx.GetEnv(msg, true);
        // Global properties often hold credentials; never let them reach a log line.
        if (env.GetValueOrDefault(Keys.Global) is Dictionary<string, string> { Count: > 0 } g) env[Keys.Global] = g.ToDictionary(p => p.Key, _ => "***");
        try { return (Str.ToString(tpl.Execute(env)), ""); }
        catch (Exception e) when (e is RuleGoException or InvalidCastException) { return (raw, e.Message); }
    }

    private static void Emit(IRuleContext ctx, State s, RuleMsg src, string scope, string nodeId, string nodeName, string phase, string content, string renderErr, string relation, Exception? err)
    {
        var chainId = ctx.RuleChain?.GetNodeId().Id ?? "";
        var md = new Metadata { [MetaScope] = scope, [MetaChainId] = chainId };
        SetIfAny(md, MetaNodeId, nodeId);
        SetIfAny(md, MetaNodeName, nodeName);
        md[MetaMsgId] = src.Id;
        md[MetaPhase] = phase;
        SetIfAny(md, MetaRelation, relation);
        if (err is not null) md[MetaError] = err.Message;
        md[MetaTs] = ((DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100).ToString(CultureInfo.InvariantCulture);
        md[MetaEventFlag] = "1";
        SetIfAny(md, MetaRenderError, renderErr);
        var evt = ctx.NewMsg(Keys.MsgTypeLog, md, content);
        ctx.OnDebug(chainId, FlowTypes.Log, nodeId, evt, relation, err);
        Forward(ctx, s, evt);
    }

    private static void SetIfAny(Metadata md, string key, string value)
    {
        if (value.Length > 0) md[key] = value;
    }

    /// <summary>With a handler chain configured, the event is also sent to it, off the caller's thread.</summary>
    private static void Forward(IRuleContext ctx, State s, RuleMsg evt)
    {
        if (s.HandlerId.Length == 0 || ctx.RuleChain is not IChainCtx chain) return;
        var pool = chain.GetRuleEnginePool();
        ctx.SubmitTask(() =>
        {
            if (pool.Get(s.HandlerId) is { } e) e.OnMsg(evt);
            else ctx.Config.Logger?.Warn($"business log handler chain {s.HandlerId} not found, event dropped");
            return Task.CompletedTask;
        });
    }
}
