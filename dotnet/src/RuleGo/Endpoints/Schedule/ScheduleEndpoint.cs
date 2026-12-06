namespace RuleGo.Endpoints.Schedule;

public sealed class ScheduleEndpoint : EndpointBase, IComponentDef, ICategory
{
    public const string TypeName = Keys.EndpointTypePrefix + "schedule";

    private sealed record Job(Cron Cron, Router Router, string ScopeId, CancellationTokenSource Cts);
    private sealed class TickMessage(byte[] body, string dataType, Metadata md) : MessageBase
    {
        public override byte[] Body() => body;
        protected override RuleMsg CreateMsg() => RuleMsg.FromBytes(0, "", dataType, md, body);
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<int, Job> _jobs = [];
    private int _nextId;
    private bool _running, _closed;
    private string _chainId = "";
    private Config _config = new();

    public override string Type => TypeName;
    public override string Id { get; } = Guid.NewGuid().ToString();
    public override INode New() => new ScheduleEndpoint();

    public ComponentForm Def() => new()
    {
        Desc = "Scheduled task endpoint that triggers rule chains at specified times. from.path must be a full 6-field cron expression (Seconds Minutes Hours Day-of-month Month Day-of-week), e.g. `*/5 * * * * *` runs every 5 seconds. A bare `*` is NOT a valid cron expression.",
        RouterForm = new()
        {
            From = new() { Path = new() { Name = "path", Type = "string", Label = "Cron", Desc = "6-field cron expression, e.g. */5 * * * * *", Required = true } },
            Params = new() { Name = "params", Type = "array", Desc = "message body + data type emitted on each scheduled tick (no external input), e.g. [\"{}\",\"JSON\"]; do not leave null", Required = true },
        },
    };

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        _config = ruleConfig;
        Logger = ruleConfig.Logger;
        _chainId = GetRuleChainDefinition(configuration)?.Info.Id ?? "";
    }

    public override string AddRouter(Router router, params object?[] args)
    {
        if (router is null) throw new RuleGoException("router can not nil");
        if (router.FromFlow is null) throw new RuleGoException("from can not nil");
        if (args.Length > 0) router.Params = args;
        var cron = Cron.Parse(router.FromPath);
        var scopeId = router.Id.Length > 0 ? router.Id : router.FromPath;
        lock (_lock)
        {
            _closed = false;
            var id = ++_nextId;
            var job = _jobs[id] = new(cron, router, scopeId, new());
            router.Id = id.ToString(CultureInfo.InvariantCulture);
            if (_running) _ = RunAsync(job);
            return router.Id;
        }
    }

    public override void RemoveRouter(string routerId, params object?[] args)
    {
        if (!int.TryParse(routerId, out var id)) throw new RuleGoException($"{routerId} it is an illegal routing id");
        lock (_lock) if (_jobs.Remove(id, out var job)) job.Cts.Cancel();
    }

    public override Task StartAsync()
    {
        lock (_lock)
        {
            if (_closed) throw new RuleGoException("cron has not been initialized yet");
            if (_running) return Task.CompletedTask;
            _running = true;
            foreach (var j in _jobs.Values) _ = RunAsync(j);
        }
        return Task.CompletedTask;
    }

    private async Task RunAsync(Job job)
    {
        // With a shared locker, only one instance fires each time slot.
        var guard = _config.Locker is null ? null : new OnceGuard(_config, OnceGuard.Scope(Type, _config.Owner, _chainId, job.ScopeId));
        var next = job.Cron.Next(DateTime.Now);
        while (next is { } due)
        {
            var delay = due - DateTime.Now;
            try { if (delay > TimeSpan.Zero) await Task.Delay(delay < TimeSpan.FromDays(1) ? delay : TimeSpan.FromDays(1), job.Cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (DateTime.Now < due) continue;
            if (job.Cts.IsCancellationRequested) return;
            _ = FireAsync(job.Router, guard, due);
            next = job.Cron.Next(DateTime.Now > due ? DateTime.Now : due);
        }
    }

    /// <summary>One tick of <paramref name="router"/> outside the cron loop (Go's handler).</summary>
    internal Task FireAsync(Router router) => FireAsync(router, null, DateTime.Now);

    private async Task FireAsync(Router router, OnceGuard? guard, DateTime slot)
    {
        try
        {
            if (guard is not null && !await guard.AllowAsync(null, new DateTimeOffset(slot).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false)) return;
            var p = router.Params;
            var body = Encoding.UTF8.GetBytes(Str.ToString(p.ElementAtOrDefault(0)));
            var type = Str.ToString(p.ElementAtOrDefault(1)) is { Length: > 0 } t ? t : DataTypes.Json;
            var md = Metadata.From(Str.ToStringMap(p.ElementAtOrDefault(2)));
            md[Keys.TriggerSource] = Type;
            await DoProcessAsync(Context.Background, router, new Exchange(new TickMessage(body, type, md), new MessageBase())).ConfigureAwait(false);
        }
        catch (Exception e) { Logger?.Error($"schedule endpoint handler err :{e}"); }
    }

    public override void Destroy()
    {
        lock (_lock)
        {
            foreach (var j in _jobs.Values) j.Cts.Cancel();
            _jobs.Clear();
            (_running, _closed) = (false, true);
        }
        base.Destroy();
    }
}
