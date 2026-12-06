namespace RuleGo.Utils;

public sealed class JsonSchema
{
    public string Type { get; set; } = "";
    public Dictionary<string, FieldSchema>? Properties { get; set; }
    public List<string>? Required { get; set; }

    public bool IsRequired(string field) => Required?.Contains(field) ?? false;

    /// <summary>Validates required fields and primitive types; throws on the first violation.</summary>
    public void Validate(IReadOnlyDictionary<string, object?> data)
    {
        foreach (var f in Required ?? [])
            if (!data.ContainsKey(f)) throw new RuleGoException($"missing required field: {f}");
        foreach (var (name, field) in Properties ?? [])
            if (data.TryGetValue(name, out var v))
            {
                try { ValidateType(v, field.Type); }
                catch (RuleGoException e) { throw new RuleGoException($"field {name}: {e.Message}", e); }
            }
    }

    internal static void ValidateType(object? v, string type)
    {
        var ok = type switch
        {
            "string" => v is string,
            "integer" => v is double,
            "boolean" => v is bool,
            "array" => v is IList<object?>,
            "object" => v is IDictionary<string, object?>,
            _ => throw new RuleGoException($"unsupported type: {type}"),
        };
        if (!ok) throw new RuleGoException($"expected {type}, got {(v is null ? "<nil>" : Maps.GoName(v))}");
    }
}

public sealed class FieldSchema
{
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public object? Default { get; set; }
    public Dictionary<string, FieldSchema>? Properties { get; set; }
    public List<string>? Required { get; set; }
    public Dict? Component { get; set; }
}
