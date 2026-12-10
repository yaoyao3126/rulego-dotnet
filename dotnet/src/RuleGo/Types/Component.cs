namespace RuleGo.Types;

public interface IComponentDef { ComponentForm Def(); }
public interface ICategory { string Category { get; } }
public interface IDesc { string Desc { get; } }

public sealed class ComponentFormList : Dictionary<string, ComponentForm>
{
    public ComponentForm? GetComponent(string name) => Values.FirstOrDefault(c => c.Type == name);

    public List<ComponentForm> Sorted() =>
        [.. Values.OrderBy(v => v.Category, StringComparer.Ordinal).ThenBy(v => v.Order).ThenBy(v => v.Type, StringComparer.Ordinal)];

    public (List<ComponentForm> Items, int Total) GetByPage(int page, int pageSize)
    {
        if (page < 1 || pageSize < 1) throw new RuleGoException("invalid page or pageSize");
        var values = Sorted();
        if (values.Count == 0) return ([], 0);
        var start = (page - 1) * pageSize;
        if (start > values.Count) throw new RuleGoException("page out of range");
        return ([.. values.Skip(start).Take(pageSize)], values.Count);
    }
}

public sealed class ComponentForm
{
    public string Type { get; set; } = "";
    public string Category { get; set; } = "";
    public int Order { get; set; }
    public List<ComponentFormField>? Fields { get; set; }
    public string Label { get; set; } = "";
    public string Desc { get; set; } = "";
    public string Icon { get; set; } = "";
    public List<string>? RelationTypes { get; set; }
    public bool Disabled { get; set; }
    public string Version { get; set; } = "";
    public string ComponentKind { get; set; } = "";
    [JsonName("router"), OmitEmpty] public RouterForm? RouterForm { get; set; }

    /// <summary>An endpoint's form: its description and a router whose From is one required "path" field.</summary>
    public static ComponentForm ForEndpoint(string desc, string pathLabel, string pathDesc) =>
        new() { Desc = desc, RouterForm = new() { From = RouterFormField.RequiredPath(pathLabel, pathDesc) } };
}

public sealed class RouterForm
{
    [OmitEmpty] public bool Hide { get; set; }
    [OmitEmpty] public RouterFormField? From { get; set; }
    [OmitEmpty] public RouterFormField? To { get; set; }
    [OmitEmpty] public ComponentFormField? Params { get; set; }
    [OmitEmpty] public List<Dict>? DefaultValue { get; set; }
}

public sealed class RouterFormField
{
    public ComponentFormField Path { get; set; } = new();
    [OmitEmpty] public RouterProcessorsField? Processors { get; set; }

    /// <summary>A required string field named "path".</summary>
    public static RouterFormField RequiredPath(string label, string desc) =>
        new() { Path = new() { Name = "path", Type = "string", Label = label, Desc = desc, Required = true } };
}

public sealed class RouterProcessorsField { [OmitEmpty] public bool Hide { get; set; } }

public sealed class ComponentFormField
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public object? DefaultValue { get; set; }
    public string Label { get; set; } = "";
    public string Desc { get; set; } = "";
    public string Validate { get; set; } = "";
    public List<Dict>? Rules { get; set; }
    public List<ComponentFormField>? Fields { get; set; }
    public Dict? Component { get; set; }
    public bool Required { get; set; }
    [OmitEmpty] public string Ref { get; set; } = "";
    [OmitEmpty] public string Group { get; set; } = "";
}

/// <summary>Describes a configuration property for the visual editor.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class FieldAttribute(string label = "", string desc = "") : Attribute
{
    public string Label { get; } = label;
    public string Desc { get; } = desc;
    public bool Required { get; init; }
    public string Component { get; init; } = "";
    public string Rules { get; init; } = "";
    public string Validate { get; init; } = "";
    public string Ref { get; init; } = "";
    public string Group { get; init; } = "";
}

/// <summary>Flattens a nested configuration object's properties into its parent.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SquashAttribute : Attribute;

public sealed class ComponentSlice
{
    private readonly Lock _lock = new();
    private readonly List<INode> _items = [];
    public void Add(params IEnumerable<INode> nodes) { lock (_lock) _items.AddRange(nodes); }
    public INode[] Components() { lock (_lock) return [.. _items]; }
}
