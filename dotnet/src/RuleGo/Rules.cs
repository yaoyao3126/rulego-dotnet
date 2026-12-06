using RuleGo.Engine;
using RuleGo.Endpoints;
namespace RuleGo;

/// <summary>Entry point over the default engine pool.</summary>
public static class Rules
{
    public static RuleEnginePool Pool => RuleEnginePool.Default;
    public static RuleComponentRegistry Registry => RuleComponentRegistry.Default;
    public static EndpointPool Endpoints => EndpointPool.Default;

    public static Config NewConfig(Action<Config>? configure = null) => RuleEngine.NewConfig(configure);
    /// <summary>Loads every *.json rule chain below a folder.</summary>
    public static void Load(string folderPath, params RuleEngineOption[] opts) => Pool.Load(folderPath, opts);
    /// <summary>Creates an engine, or returns the one already registered under the id. An empty id uses the chain's own.</summary>
    public static IRuleEngine New(string id, string dsl, params RuleEngineOption[] opts) => Pool.New(id, dsl, opts);
    public static IRuleEngine? Get(string id) => Pool.Get(id);
    public static void Del(string id) => Pool.Del(id);
    public static void Stop() => Pool.Stop();
    /// <summary>Sends a message to every engine in the pool.</summary>
    public static void OnMsg(RuleMsg msg) => Pool.OnMsg(msg);
    public static void Reload(params RuleEngineOption[] opts) => Pool.Reload(opts);
    public static IEnumerable<KeyValuePair<string, IRuleEngine>> Engines => Pool.Entries;
}
