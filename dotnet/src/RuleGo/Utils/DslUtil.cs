using System.Text.RegularExpressions;
namespace RuleGo.Utils;

public static partial class DslUtil
{
    private static readonly HashSet<string> BuiltinVars = ["msg", "metadata", "msgType", "global", "vars", "len", "string", "int", "float", "bool", "true", "false"];

    [GeneratedRegex(@"(?:^|[^a-zA-Z0-9_./-])([a-zA-Z0-9_\-/]+)\.(data|msg|metadata|id|ts|dataType|global|vars)(?:[^a-zA-Z0-9_]|$)")]
    private static partial Regex NodeRef { get; }

    public static Dictionary<string, List<string>> ParseCrossNodeDependencies(RuleChain def)
    {
        var result = new Dictionary<string, List<string>>();
        foreach (var node in def.Metadata.Nodes ?? [])
        {
            var refs = ExtractReferencedNodeIds(node.Configuration).Where(id => IsNodeIdDefined(def, id)).ToList();
            if (refs.Count > 0) result[node.Id] = refs;
        }
        return result;
    }

    public static List<string> GetReferencedNodeIds(RuleChain def) =>
        [.. (def.Metadata.Nodes ?? []).SelectMany(n => ExtractReferencedNodeIds(n.Configuration)).Where(id => IsNodeIdDefined(def, id)).Distinct()];

    public static bool IsNodeIdDefined(RuleChain def, string nodeId) => def.GetNode(nodeId) is not null;
    public static bool IsFlowNode(RuleChain def, string nodeId) => def.GetNode(nodeId)?.Type == "flow";

    public static List<string> ExtractReferencedNodeIds(IReadOnlyDictionary<string, object?>? configuration) =>
        [.. (configuration?.Values ?? Enumerable.Empty<object?>()).SelectMany(Extract).Distinct()];

    private static IEnumerable<string> Extract(object? value) => value switch
    {
        string s => ExtractNodeReferences(s),
        IReadOnlyDictionary<string, object?> m => m.Values.SelectMany(Extract),
        IEnumerable<object?> l => l.SelectMany(Extract),
        _ => [],
    };

    public static List<string> ExtractNodeReferences(string expression) =>
        [.. NodeRef.Matches(expression).Select(m => m.Groups[1].Value).Where(id => !BuiltinVars.Contains(id)).Distinct()];

    public static List<string> ParseVars(string prefix, RuleChain def, params string[] includeNodeIds)
    {
        var vars = new HashSet<string>();
        foreach (var node in def.Metadata.Nodes ?? [])
        {
            if (includeNodeIds.Length > 0 && !includeNodeIds.Contains(node.Id)) continue;
            foreach (var (name, value) in node.Configuration ?? [])
                if (value is string s)
                    vars.UnionWith(name.Contains("script", StringComparison.OrdinalIgnoreCase) ? Str.ParseVars(prefix, s) : Str.ParseVarsWithBraces(prefix, s));
        }
        return [.. vars];
    }

    /// <summary>
    /// Turns a definition into one instance of it: the chain id becomes the instance id, endpoint routes to the old id follow it,
    /// and the instance's vars override the chain's. Returns the merged vars.
    /// </summary>
    public static Dictionary<string, string> BindInstanceDef(RuleChain def, string instanceId, IReadOnlyDictionary<string, string> vars)
    {
        if (instanceId.Length > 0)
        {
            RetargetRoutes(def, def.Info.Id, instanceId);
            def.Info.Id = instanceId;
        }
        var merged = new Dictionary<string, string>(Str.ToStringMap(def.Info.Configuration?.GetValueOrDefault(Keys.Vars)));
        foreach (var (k, v) in vars) merged[k] = v;
        if (merged.Count > 0) (def.Info.Configuration ??= [])[Keys.Vars] = merged.ToDictionary(p => p.Key, p => (object?)p.Value);
        return merged;
    }

    /// <summary>chain:old and chain:old:node become chain:new; an id that only starts with the old one is another chain.</summary>
    private static void RetargetRoutes(RuleChain def, string oldId, string newId)
    {
        if (oldId.Length == 0 || oldId == newId) return;
        var target = "chain:" + oldId;
        foreach (var r in (def.Metadata.Endpoints ?? []).SelectMany(e => e.Routers ?? []))
            if (r.To.Path == target || r.To.Path.StartsWith(target + ":", StringComparison.Ordinal))
                r.To.Path = "chain:" + newId + r.To.Path[target.Length..];
    }

    /// <summary>
    /// The names used as <c>${vars.x}</c> in the chain, node and endpoint configuration that <paramref name="vars"/> lacks, sorted.
    /// Those are replaced at init, so a missing one would stay in the running configuration. Scripts read vars at run time and are not checked.
    /// </summary>
    public static List<string> CheckMissingVars(RuleChain def, IReadOnlyDictionary<string, string> vars)
    {
        var endpoints = def.Metadata.Endpoints ?? [];
        var routers = endpoints.SelectMany(e => e.Routers ?? []);
        IEnumerable<object?> values =
        [
            def.Info.Configuration,
            .. (def.Metadata.Nodes ?? []).Select(n => n.Configuration),
            .. endpoints.SelectMany(e => new object?[] { e.Configuration, e.Processors }),
            .. routers.SelectMany(r => new object?[] { r.Params, r.From.Path, r.From.Configuration, r.From.Processors, r.To.Path, r.To.Configuration, r.To.Processors }),
        ];
        return [.. values.SelectMany(VarRefs).Where(name => !vars.ContainsKey(name)).Distinct().Order(StringComparer.Ordinal)];
    }

    private static IEnumerable<string> VarRefs(object? value) => value switch
    {
        string s => Str.TplVar.Matches(s).Select(m => m.Groups[1].Value.Trim())
            .Where(k => k.StartsWith(VarsPrefix, StringComparison.Ordinal) && k.Length > VarsPrefix.Length).Select(k => k[VarsPrefix.Length..]),
        IReadOnlyDictionary<string, object?> m => m.Values.SelectMany(VarRefs),
        IEnumerable<object?> l => l.SelectMany(VarRefs),
        _ => [],
    };

    private const string VarsPrefix = Keys.Vars + ".";

    public static Dict GetInitNodeEnv(Config config, RuleChain def) => new()
    {
        [Keys.Global] = config.Properties.Values(),
        [Keys.Vars] = def.Info.Configuration?.GetValueOrDefault(Keys.Vars),
    };

    public static Configuration ProcessVariables(Config config, RuleChain def, Configuration from)
    {
        var env = GetInitNodeEnv(config, def);
        return new(from.Select(p => KeyValuePair.Create<string, object?>(p.Key, p.Value is string s ? Template.Replace(s, env) : p.Value)));
    }
}
