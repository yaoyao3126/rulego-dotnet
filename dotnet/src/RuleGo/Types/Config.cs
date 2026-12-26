namespace RuleGo.Types;

/// <summary>Engine configuration. A record: engines take a snapshot with <c>with {}</c>.</summary>
public sealed record Config
{
    public OnDebugFunc? OnDebug { get; set; }
    public OnEndFunc? OnEnd { get; set; }
    /// <summary>Trigger OnEnd on Failure even when the chain has an end node.</summary>
    public bool OnEndWithFailure { get; set; } = true;
    public Action<IRuleContext, RuleChainRunSnapshot>? OnRuleChainCompleted { get; set; }
    public string RunLogMode
    {
        get;
        set
        {
            if (value is "" or RunLogModes.Off or RunLogModes.Summary or RunLogModes.Detail) { field = value; return; }
            Logger?.Warn($"RunLogMode: unknown mode \"{value}\", falling back to \"{RunLogModes.Off}\"");
            field = RunLogModes.Off;
        }
    } = "";
    public TimeSpan ScriptMaxExecutionTime { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>Maximum node hops per message; 0 disables the check.</summary>
    public long MsgMaxHops { get; set; }
    public ITaskPool? Pool { get; set; }
    public IComponentRegistry? ComponentsRegistry { get; set; }
    public IParser? Parser { get; set; }
    public ILogger? Logger { get; set; } = StdLogger.Default;
    public Metadata Properties { get; set; } = new();
    public Dictionary<string, object?>? Udf { get; set; }
    public string SecretKey { get; set; } = "";
    public bool EndpointEnabled { get; set; } = true;
    public ILocker? Locker { get; set; }
    public string Owner { get; set; } = "";
    public INodePool? NodePool { get; set; }
    public bool NodeClientInitNow { get; set; }
    public bool AllowCycle { get; set; }
    public ICache? Cache { get; set; }
    /// <summary>
    /// Host-defined expression scopes by name. Expressions, scripts and fields evaluated per message read <c>name.x</c> from the
    /// provider each time, so new state is seen without a reload; a scope wins over a metadata key of the same name. Text replaced
    /// at init knows only global, vars and ruleChain, and keeps <c>${name.x}</c> as it is. Names are checked when an engine loads.
    /// </summary>
    public Dictionary<string, IStateProvider>? StateScopes { get; set; }

    /// <summary>Adds a scope; throws for a name expressions or scripts cannot use.</summary>
    public void RegisterStateScope(string name, IStateProvider provider)
    {
        StateScopeName.Validate(name);
        ArgumentNullException.ThrowIfNull(provider);
        (StateScopes ??= [])[name] = provider;
    }

    public void RegisterUdf(string name, object? value)
    {
        if (value is Script { Type: not ScriptTypes.All } s) name = s.Type + ScriptTypes.FuncSeparator + name;
        (Udf ??= [])[name] = value;
    }

    public object? GetUdf(string name, string scriptType = "")
    {
        if (Udf is null) return null;
        var key = scriptType.Length == 0 ? name : scriptType + ScriptTypes.FuncSeparator + name;
        return Udf.TryGetValue(key, out var v) ? v is Script s ? s.Content : v : null;
    }

    public Dict GetUdfs(string scriptType = "")
    {
        var result = new Dict();
        foreach (var (k, v) in Udf ?? [])
        {
            if (scriptType.Length == 0) result[k] = v;
            else if (v is Script s && s.Type == scriptType)
            {
                var prefix = s.Type + ScriptTypes.FuncSeparator;
                result[k.StartsWith(prefix, StringComparison.Ordinal) ? k[prefix.Length..] : k] = s.Content;
            }
        }
        return result;
    }
}
