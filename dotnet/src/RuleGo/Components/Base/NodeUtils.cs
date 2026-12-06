namespace RuleGo.Components;

public static class NodeUtils
{
    public static readonly RuleGoException NodePoolNil = new("node pool is nil");
    public static readonly RuleGoException ClientNotInit = new("client not init");

    public static IChainCtx? GetChainCtx(Configuration c) => c.GetValueOrDefault(Keys.ChainCtx) as IChainCtx;
    public static RuleNode GetSelfDefinition(Configuration c) => c.GetValueOrDefault(Keys.SelfDefinition) as RuleNode ?? new();
    public static Dict? GetVars(Configuration c) => c.TryGetValue(Keys.Vars, out var v) ? new() { [Keys.Vars] = v } : null;
    public static Dict GetEnv(IRuleContext ctx, RuleMsg msg) => ctx.GetEnv(msg, false);
    public static Dict GetEnvAndMetadata(IRuleContext ctx, RuleMsg msg) => ctx.GetEnv(msg, true);
    public static bool IsNodePool(string server) => server.StartsWith(Keys.RefPrefix, StringComparison.Ordinal);
    public static string GetInstanceId(string server) => IsNodePool(server) ? server[Keys.RefPrefix.Length..] : "";
    public static bool IsInitNetResource(Configuration c) => c.ContainsKey(Keys.IsInitNetResource);

    /// <summary>The payload as the natural script type: parsed JSON, bytes, or text.</summary>
    public static object? GetDataByType(RuleMsg msg) => msg.DataType switch
    {
        DataTypes.Json => Engine.DefaultRuleContext.JsonOrText(msg),
        DataTypes.Binary => msg.GetBytes(),
        _ => msg.GetData(),
    };

    public static void TrimStrings(Configuration c)
    {
        foreach (var (k, v) in c.ToArray()) if (v is string s) c[k] = s.Trim();
    }

    public static List<string> ToNodeIds(object? value) => value switch
    {
        string s => [.. s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)],
        System.Collections.IEnumerable l => [.. l.Cast<object?>().Select(Str.ToString).Select(s => s.Trim()).Where(s => s.Length > 0)],
        _ => [],
    };
}

/// <summary>Stable short hash of a configuration object.</summary>
public static class ConfigKey
{
    public static string Of(object? configuration)
    {
        try { return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(GoJson.SerializeToUtf8(configuration)).AsSpan(0, 8)); }
        catch (RuleGoException) { return "config"; }
    }

    public static string NodeIdOf(Configuration c) => (c.GetValueOrDefault(Keys.SelfDefinition) as RuleNode)?.Id ?? "";
}

/// <summary>Accumulates loop and group results shared by several container nodes.</summary>
internal static class MergeUtils
{
    public static Dict ToMap(IEnumerable<WrapperMsg?> msgs)
    {
        var merged = new Dict();
        foreach (var w in msgs)
        {
            if (w is null || w.NodeId.Length == 0) continue;
            if (Engine.DefaultRuleContext.JsonOrText(w.Msg) is Dict m) foreach (var (k, v) in m) merged[k] = v;
            else merged[w.NodeId] = Engine.DefaultRuleContext.JsonOrText(w.Msg);
        }
        return merged;
    }

    /// <summary>Drops empty slots and clears metadata, which has been merged separately.</summary>
    public static List<WrapperMsg>? WithoutMetadata(IEnumerable<WrapperMsg?> msgs)
    {
        var r = new List<WrapperMsg>();
        foreach (var w in msgs)
        {
            if (w is null || w.NodeId.Length == 0) continue;
            w.Msg.Metadata.Clear();
            r.Add(w);
        }
        return r.Count == 0 ? null : r;
    }

    /// <summary>Copies successful branches' metadata onto the result; returns the combined branch errors, if any.</summary>
    public static RuleGoException? Metadata(IEnumerable<WrapperMsg?> msgs, RuleMsg target)
    {
        var errors = new StringBuilder();
        foreach (var w in msgs)
        {
            if (w is null) continue;
            if (w.Err.Length > 0) errors.Append($"NodeId={w.NodeId},Err={w.Err} ");
            else if (w.NodeId.Length > 0) w.Msg.Metadata.ForEach((k, v) => { target.Metadata.PutValue(k, v); return true; });
        }
        return errors.Length > 0 ? new(errors.ToString()) : null;
    }
}
