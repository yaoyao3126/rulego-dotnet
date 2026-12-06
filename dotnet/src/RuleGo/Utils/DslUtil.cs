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
