namespace RuleGo.Components.External;

public sealed class LevelKey
{
    [Field("Level", "Cache level")] public string Level { get; set; } = "";
    [Field("Key", "Cache key, supports ${metadata.key} and ${msg.key} substitution", Required = true)] public string Key { get; set; } = "";

    internal const string Chain = "chain", Global = "global";
    internal static ICache Cache(IRuleContext ctx, string level) => (level == Global ? ctx.GlobalCache : ctx.ChainCache) ?? throw Errors.CacheNotInitialized;
}

public sealed class CacheGetNodeConfiguration
{
    [Field("Keys", "Cache keys to query", Required = true)] public List<LevelKey>? Keys { get; set; }
    [Field("Output Mode", "0=merge to metadata, 1=replace msg")] public int OutputMode { get; set; }
    [Field("When Not Found", "Behavior when key not found: ignore, error, default(return empty)")] public string WhenKeyNotFound { get; set; } = "";
}

public sealed class CacheGetNode : NodeBase, IDesc
{
    public const int MergeToMetadata = 0, MergeToMsg = 1, NewMsg = 2;
    private List<(string Level, Template Key)> _keys = [];
    public CacheGetNodeConfiguration Config { get; } = new() { Keys = [new() { Level = LevelKey.Chain, Key = "key1" }], OutputMode = NewMsg };
    public override string Type => "cacheGet";
    public override INode New() => new CacheGetNode();
    public string Desc => "Retrieve data from chain/global cache. Supports wildcard keys (*), variable substitution. outputMode: 0=metadata, 1=merge to msg, 2=replace msg. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        _keys = [.. (Config.Keys ?? []).Select(k => (k.Level, Template.Create(k.Key)))];
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        try
        {
            var env = NodeUtils.GetEnvAndMetadata(ctx, msg);
            var values = new Dict();
            foreach (var (level, template) in _keys)
            {
                var key = template.ExecuteAsString(env);
                var cache = LevelKey.Cache(ctx, level);
                if (key.EndsWith('*')) foreach (var (k, v) in cache.GetByPrefix(key[..^1])) values[k] = v;
                else
                {
                    try { values[key] = cache.Get(key); }
                    catch (RuleGoException e) when (ReferenceEquals(e, Errors.CacheMiss)) { values[key] = null; }
                }
            }
            if (values.Values.All(v => v is null))
            {
                var when = Config.WhenKeyNotFound.ToLowerInvariant();
                if (when == "failure" || (when != "success" && Config.OutputMode == NewMsg)) throw Errors.CacheMiss;
            }
            switch (Config.OutputMode)
            {
                case MergeToMetadata: foreach (var (k, v) in values) msg.Metadata.PutValue(k, Str.ToString(v)); break;
                case MergeToMsg:
                    if (msg.DataType != DataTypes.Json) throw new RuleGoException("data type must be JSON type");
                    if (!GoJson.TryParse(msg.GetData(), out var parsed) || parsed is not Dict map) throw new RuleGoException("data must be able to be serialized into a map structure");
                    foreach (var (k, v) in values) map[k] = v;
                    msg.SetData(Str.ToString(map));
                    break;
                default: msg.SetData(Str.ToString(values)); break;
            }
        }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        ctx.TellSuccess(msg);
    }
}

public sealed class CacheItem
{
    [Field("Level", "Cache level")] public string Level { get; set; } = "";
    [Field("Key", "Cache key, supports ${metadata.key} and ${msg.key} substitution", Required = true)] public string Key { get; set; } = "";
    [Field("Value", "Cache value, supports ${metadata.key} and ${msg.key} substitution", Required = true)] public object? Value { get; set; }
    [Field("TTL", "Cache TTL, e.g. 10s, 5m, 1h")] public string Ttl { get; set; } = "";
}

public sealed class CacheSetNodeConfiguration { [Field("Items", "Cache items to set", Required = true)] public List<CacheItem>? Items { get; set; } }

public sealed class CacheSetNode : NodeBase, IDesc
{
    private List<(string Level, Template Key, Template Value, string Ttl)> _items = [];
    public CacheSetNodeConfiguration Config { get; } = new() { Items = [new() { Level = LevelKey.Chain, Key = "key1", Value = "value1", Ttl = "1h" }] };
    public override string Type => "cacheSet";
    public override INode New() => new CacheSetNode();
    public string Desc => "Store data in chain/global cache with TTL. Keys and values support ${metadata.key} and ${msg.key} substitution. TTL format: 1h, 30m, 10s. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        _items = [.. (Config.Items ?? []).Select(i => (i.Level, Template.Create(i.Key), Template.Create(i.Value), i.Ttl))];
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        try
        {
            var env = _items.Exists(i => i.Key.HasVar || i.Value.HasVar) ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null;
            foreach (var (level, key, value, ttl) in _items)
            {
                if (key.ExecuteAsString(env) is not { Length: > 0 } k) throw new RuleGoException("key is empty");
                LevelKey.Cache(ctx, level).Set(k, value.Execute(env), ttl);
            }
        }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        ctx.TellSuccess(msg);
    }
}

public sealed class CacheDeleteNodeConfiguration { [Field("Keys", "Cache keys to delete", Required = true)] public List<LevelKey>? Keys { get; set; } }

public sealed class CacheDeleteNode : NodeBase, IDesc
{
    private List<(string Level, Template Key)> _keys = [];
    public CacheDeleteNodeConfiguration Config { get; } = new() { Keys = [new() { Level = LevelKey.Chain, Key = "key1" }] };
    public override string Type => "cacheDelete";
    public override INode New() => new CacheDeleteNode();
    public string Desc => "Delete data from chain/global cache. Supports exact keys and wildcard prefix deletion (*). Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        _keys = [.. (Config.Keys ?? []).Select(k => (k.Level, (Template)new MixedTemplate(k.Key)))];
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        try
        {
            var env = NodeUtils.GetEnvAndMetadata(ctx, msg);
            foreach (var (level, template) in _keys)
            {
                var key = template.ExecuteAsString(env);
                if (key.EndsWith('*')) LevelKey.Cache(ctx, level).DeleteByPrefix(key[..^1]); else LevelKey.Cache(ctx, level).Delete(key);
            }
        }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        ctx.TellSuccess(msg);
    }
}
