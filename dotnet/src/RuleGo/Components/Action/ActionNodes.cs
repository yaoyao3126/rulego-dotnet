using System.Diagnostics;
namespace RuleGo.Components.Action;

public sealed class DelayNodeConfiguration
{
    [Field("Max Pending Messages", "Maximum pending messages in delay queue, default 1000")] public int MaxPendingMsgs { get; set; }
    [Field("Delay (ms)", "Delay duration in ms. Supports numbers or ${metadata.key} expressions", Required = true)] public string DelayMs { get; set; } = "";
    [Field("Overwrite", "true=keep only one pending message (new overwrites old), false=queue all messages")] public bool Overwrite { get; set; }
    /// <summary>Deprecated: use DelayMs.</summary>
    public int PeriodInSeconds { get; set; }
    /// <summary>Deprecated: use DelayMs.</summary>
    public string PeriodInSecondsPattern { get; set; } = "";
}

/// <summary>Holds messages for a period before passing them on.</summary>
public sealed class DelayNode : NodeBase, IDesc
{
    public const string DelayMsgType = "DELAY_NODE_MSG_TYPE", KeyDelayOffsetMs = "_delayOffsetMs";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, RuleMsg> _pending = [];
    private string _lastId = "";
    private Template? _template;
    private long _fixedMs;

    public DelayNodeConfiguration Config { get; private set; } = new() { MaxPendingMsgs = 1000, DelayMs = "60000" };
    public override string Type => "delay";
    public override INode New() => new DelayNode();
    public string Desc => "Delay message delivery. delayMs supports static values or ${metadata.key} expressions. overwrite=true keeps only one pending message. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Config = new();
        Maps.Decode(configuration, Config);
        if (Config.MaxPendingMsgs <= 0) Config.MaxPendingMsgs = 1000;
        Config.DelayMs = Config.DelayMs.Trim();
        if (Config.DelayMs.Length == 0) return;
        if (long.TryParse(Config.DelayMs, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _fixedMs)) return;
        try { _template = Template.Create(Config.DelayMs); }
        catch (RuleGoException e) { throw Errors.Wrap("failed to create delay time template", e); }
    }

    private long DelayMs(IRuleContext ctx, RuleMsg msg)
    {
        if (Config.DelayMs.Length > 0)
        {
            if (_fixedMs > 0) return _fixedMs;
            if (_template is null) throw new RuleGoException("no delay time configured");
            var s = _template.ExecuteAsString(NodeUtils.GetEnvAndMetadata(ctx, msg));
            return long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v
                : throw new RuleGoException($"failed to parse delay time from template result '{s}': strconv.ParseInt: parsing \"{s}\": invalid syntax");
        }
        var seconds = Config.PeriodInSeconds;
        if (Config.PeriodInSecondsPattern.Length > 0)
        {
            var s = Template.Replace(Config.PeriodInSecondsPattern, NodeUtils.GetEnvAndMetadata(ctx, msg));
            if (!int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out seconds)) throw new RuleGoException($"strconv.Atoi: parsing \"{s}\": invalid syntax");
        }
        return seconds * 1000L;
    }

    private static long OffsetMs(RuleMsg msg)
    {
        var v = msg.Metadata.GetValue(KeyDelayOffsetMs);
        if (v.Length == 0) return 0;
        return long.TryParse(v.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var o) ? o
            : throw new RuleGoException($"failed to parse offset ms from metadata '{v}': strconv.ParseInt: parsing \"{v}\": invalid syntax");
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        if (msg.Type == DelayMsgType) { Release(ctx, msg); return; }
        if (Admit(ctx, msg) is not { } delay) return;
        if (delay <= 0) { ctx.TellSuccess(msg); return; }
        var ack = msg.Copy();
        ack.Type = DelayMsgType;
        ctx.TellSelf(ack, delay);
    }

    /// <summary>The delay is over: the held message (the latest one, when overwriting) goes on.</summary>
    private void Release(IRuleContext ctx, RuleMsg ack)
    {
        RuleMsg? pending;
        lock (_lock)
            if (_pending.Remove(ack.Id, out pending) && Config.Overwrite) _lastId = "";
        if (pending is not null) ctx.TellSuccess(pending);
        else ctx.TellFailure(ack, new RuleGoException("msg not found"));
    }

    /// <summary>
    /// The message's delay in ms, holding it when positive. Null when it is absorbed (overwriting a message still
    /// held) or refused (too many held, or a bad delay), in which case the outcome has been reported.
    /// </summary>
    private long? Admit(IRuleContext ctx, RuleMsg msg)
    {
        lock (_lock)
        {
            if (_lastId.Length > 0 && _pending.ContainsKey(_lastId)) { _pending[_lastId] = msg; return null; }
            if (_pending.Count >= Config.MaxPendingMsgs) { ctx.TellFailure(msg, new RuleGoException("max limit of pending messages")); return null; }
            long delay;
            try { delay = DelayMs(ctx, msg) - OffsetMs(msg); }
            catch (RuleGoException e) { ctx.TellFailure(msg, e); return null; }
            if (delay > 0) Hold(msg);
            return delay;
        }
    }

    private void Hold(RuleMsg msg)
    {
        if (Config.Overwrite) _lastId = msg.Id;
        _pending[msg.Id] = msg;
    }
}

public sealed class ExecCommandNodeConfiguration
{
    [Field("Command", "Command to execute. Supports ${metadata.key} and ${msg.key} substitution", Required = true)] public string Cmd { get; set; } = "";
    [Field("Arguments", "Command arguments, each supports ${metadata.key} and ${msg.key} substitution")] public List<string>? Args { get; set; }
    [Field("Log Output", "true=redirect command stdout to debug log")] public bool Log { get; set; }
    [Field("Replace Data", "true=replace message data with command output")] public bool ReplaceData { get; set; }
}

/// <summary>Runs a local command, guarded by allow and deny lists from engine properties.</summary>
public sealed class ExecCommandNode : NodeBase, IDesc
{
    public const string KeyWhitelist = "execNodeWhitelist", KeyMode = "execNodeMode", KeyDeny = "execNodeDeny", KeyDenyArgs = "execNodeDenyArgs", KeyWorkDir = "workDir";
    public const string ModeAllow = "allow", ModeDeny = "deny";
    public static readonly RuleGoException CmdNotAllowed = new("cmd not allowed error");
    public static readonly RuleGoException CmdDenied = new("cmd is denied error");

    private Template _cmd = null!;
    private List<Template> _args = [];
    private bool _hasVar;

    public ExecCommandNodeConfiguration Config { get; } = new();
    public List<string> CommandWhitelist { get; private set; } = [];
    public List<string> CommandDeny { get; private set; } = [];
    public List<string> DenyArgs { get; private set; } = [];
    public string Mode { get; private set; } = ModeAllow;
    public override string Type => "exec";
    public override INode New() => new ExecCommandNode();
    public string Desc => "Execute local system commands with security controls (whitelist/deny). Supports ${metadata.key} and ${msg.key} substitution. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        static List<string> Split(string s) => [.. s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        CommandWhitelist = Split(ruleConfig.Properties.GetValue(KeyWhitelist));
        CommandDeny = Split(ruleConfig.Properties.GetValue(KeyDeny));
        DenyArgs = Split(ruleConfig.Properties.GetValue(KeyDenyArgs));
        Mode = ruleConfig.Properties.GetValue(KeyMode) is { Length: > 0 } m ? m : ModeAllow;
        _cmd = Template.Create(Config.Cmd);
        _args = [.. (Config.Args ?? []).SelectMany(a => a.StartsWith('"') ? [a] : a.Split(' ')).Select(a => Template.Create(a))];
        _hasVar = _cmd.HasVar || _args.Exists(a => a.HasVar);
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var env = _hasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null;
        var command = _cmd.ExecuteAsString(env);
        var args = _args.ConvertAll(a => a.ExecuteAsString(env));
        if (Refusal(command, args) is { } refused) { await ctx.TellFailure(msg, refused); return; }
        try
        {
            var output = await RunAsync(ctx, msg, command, args).ConfigureAwait(false);
            if (Config.ReplaceData) msg.SetData(output);
        }
        catch (Exception e) { await ctx.TellFailure(msg, e as RuleGoException ?? new RuleGoException(e.Message, e)); return; }
        await ctx.TellSuccess(msg);
    }

    /// <summary>A denied command or argument pattern always refuses; in allow mode so does a command not on the list.</summary>
    private RuleGoException? Refusal(string command, List<string> args)
    {
        var full = args.Count > 0 ? command + " " + string.Join(' ', args) : command;
        if (CommandDeny.Contains(command) || DenyArgs.Exists(d => full.Contains(d, StringComparison.Ordinal))) return CmdDenied;
        return Mode == ModeAllow && !CommandWhitelist.Contains(command) ? CmdNotAllowed : null;
    }

    private async Task<string> RunAsync(IRuleContext ctx, RuleMsg msg, string command, List<string> args)
    {
        var capture = Config.Log || Config.ReplaceData;
        using var p = new Process
        {
            StartInfo = new(command, args)
            {
                WorkingDirectory = msg.Metadata.GetValue(KeyWorkDir), UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            },
        };
        ctx.Context.Token.ThrowIfCancellationRequested();
        p.Start();
        p.StandardInput.Close();
        using var kill = ctx.Context.Token.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
        var stdout = Pump(p.StandardOutput, "info");
        var stderr = Pump(p.StandardError, "error");
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        await p.WaitForExitAsync().ConfigureAwait(false);
        if (ctx.Context.Err is { } err) throw err;
        if (p.ExitCode != 0) throw new RuleGoException($"exit status {p.ExitCode}");
        return stdout.Result.Length > 0 ? stdout.Result : stderr.Result;

        async Task<string> Pump(StreamReader reader, string level)
        {
            var sb = new StringBuilder();
            var buf = new char[4096];
            int n;
            while ((n = await reader.ReadAsync(buf).ConfigureAwait(false)) > 0)
            {
                if (capture) sb.Append(buf, 0, n);
                if (!Config.Log) continue;
                var log = msg.Copy();
                log.SetData(new string(buf, 0, n));
                ctx.OnDebug(ctx.RuleChain?.GetNodeId().Id ?? "", FlowTypes.Log, ctx.GetSelfId(), log, level, null);
            }
            return sb.ToString();
        }
    }
}

public sealed record FunctionDef(string Name, [property: JsonSkip] Func<IRuleContext, RuleMsg, ValueTask> F, string Label = "", string Desc = "");

/// <summary>Named functions callable from the "functions" node.</summary>
public sealed class FunctionsRegistry
{
    private readonly Lock _lock = new();
    private readonly List<FunctionDef> _defs = [];

    public void Register(string name, Func<IRuleContext, RuleMsg, ValueTask> f, string label = "", string desc = "") => Register(new FunctionDef(name, f, label, desc));
    public void Register(string name, System.Action<IRuleContext, RuleMsg> f, string label = "", string desc = "") =>
        Register(name, (c, m) => { f(c, m); return ValueTask.CompletedTask; }, label, desc);

    public void Register(FunctionDef def)
    {
        lock (_lock)
        {
            var i = _defs.FindIndex(d => d.Name == def.Name);
            if (i < 0) _defs.Add(def); else _defs[i] = def;
        }
    }

    public void UnRegister(string name) { lock (_lock) _defs.RemoveAll(d => d.Name == name); }
    public Func<IRuleContext, RuleMsg, ValueTask>? Get(string name) { lock (_lock) return _defs.Find(d => d.Name == name)?.F; }
    public List<FunctionDef> List() { lock (_lock) return [.. _defs]; }
    public List<string> Names() { lock (_lock) return _defs.ConvertAll(d => d.Name); }
}

public sealed class FunctionsNodeConfiguration
{
    [Field("Function Name", "Registered function name. Supports ${metadata.key} and ${msg.key} substitution", Required = true)] public string FunctionName { get; set; } = "";
    [Field("Parameter", "Function input parameter. Supports ${metadata.key} and ${msg.key}. If empty, uses message payload")] public string Param { get; set; } = "";
}

public sealed class FunctionsNode : NodeBase, IDesc
{
    public static FunctionsRegistry Functions { get; } = new();
    private Template? _name, _param;

    public FunctionsNodeConfiguration Config { get; } = new() { FunctionName = "test" };
    public override string Type => "functions";
    public override INode New() => new FunctionsNode();
    public string Desc => "Invoke a registered custom function by name. functionName supports ${metadata.key} and ${msg.key} substitution. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        try { _name = Template.Create(Config.FunctionName); } catch (RuleGoException e) { throw Errors.Wrap("failed to create function name template", e); }
        if (Config.Param.Length == 0) return;
        try { _param = Template.Create(Config.Param); } catch (RuleGoException e) { throw Errors.Wrap("failed to create param template", e); }
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var env = _name is { HasVar: true } || _param is not null ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null;
        var name = _name?.ExecuteAsString(env) ?? Config.FunctionName;
        if (Functions.Get(name) is not { } f) { await ctx.TellFailure(msg, new RuleGoException($"can not found the function={name}")); return; }
        if (_param is not null) msg.SetData(_param.ExecuteAsString(env));
        await f(ctx, msg).ConfigureAwait(false);
    }
}

public sealed class LogNodeConfiguration
{
    [Field("Log Script", "JavaScript script to format log message. Must return a string. Params: msg, metadata, msgType, dataType", Required = true)] public string JsScript { get; set; } = "";
    [Field("Output To", "both (default): debug console and server log; console: debug console only; logger: server log only",
        Component = """{"type":"select","options":[{"label":"both","value":"both"},{"label":"console","value":"console"},{"label":"logger","value":"logger"}]}""")]
    public string OutputTo { get; set; } = "";
}

public sealed class LogNode : NodeBase, IDesc
{
    public static readonly RuleGoException ReturnFormatError = new("return the value is not a string");
    private JsEngine? _js;
    private ILogger? _logger;
    private string _outputTo = "both";

    public LogNodeConfiguration Config { get; } = new()
    {
        JsScript = @"return 'Incoming message:\n' + JSON.stringify(msg) + '\nIncoming metadata:\n' + JSON.stringify(metadata);",
    };
    public override string Type => "log";
    public override INode New() => new LogNode();
    public string Desc => "Format and log messages using JavaScript. Script must return a string. Params: msg, metadata, msgType, dataType. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        _js = JsEngine.Wrapped(ruleConfig, $"function ToString(msg, metadata, msgType, dataType) {{\n{Config.JsScript}\n}}", configuration);
        _outputTo = Config.OutputTo.Trim().ToLowerInvariant() switch
        {
            "" => "both",
            "both" => "both", "console" => "console", "logger" => "logger",
            _ => throw new RuleGoException($"outputTo must be 'both', 'console' or 'logger', got: {Config.OutputTo}"),
        };
        _logger = ruleConfig.Logger;
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        object? result;
        try { result = _js!.Execute(ctx, "ToString", NodeUtils.GetDataByType(msg), msg.Metadata.Values(), msg.Type, msg.DataType); }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        if (result is not string text) { ctx.TellFailure(msg, ReturnFormatError); return; }
        var chainId = ctx.RuleChain?.GetNodeId().Id ?? "";
        if (_outputTo != "console") _logger?.Info($"[chain={chainId} node={ctx.GetSelfId()}] {text}");
        if (_outputTo != "logger")
        {
            var log = msg.Copy();
            log.SetData(text);
            ctx.OnDebug(chainId, FlowTypes.Log, ctx.GetSelfId(), log, RelationTypes.Success, null);
        }
        ctx.TellSuccess(msg);
    }
}

public sealed class FetchNodeOutputNodeConfiguration
{
    [Field("Node ID", "Target node ID whose output will be retrieved", Required = true)] public string NodeId { get; set; } = "";
}

public sealed class FetchNodeOutputNode : NodeBase, IDesc
{
    public FetchNodeOutputNodeConfiguration Config { get; } = new();
    public override string Type => "fetchNodeOutput";
    public override INode New() => new FetchNodeOutputNode();
    public string Desc => "Retrieve cached output of a specified node by nodeId. Auto-establishes node dependency for output caching. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        var chain = NodeUtils.GetChainCtx(configuration) ?? throw new RuleGoException("chain ctx is nil");
        chain.AddNodeDependency(NodeUtils.GetSelfDefinition(configuration).Id, Config.NodeId);
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        if (ctx.GetNodeRuleMsg(Config.NodeId) is { } m) ctx.TellSuccess(m.Copy());
        else ctx.TellFailure(msg, new RuleGoException($"node {Config.NodeId} output not found"));
    }
}
