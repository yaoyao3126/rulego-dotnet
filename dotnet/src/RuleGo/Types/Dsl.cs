namespace RuleGo.Types;

/// <summary>Free-form node or chain configuration. Values are plain CLR objects as produced by <see cref="GoJson"/>.</summary>
public sealed class Configuration : Dictionary<string, object?>
{
    public Configuration() { }
    public Configuration(IEnumerable<KeyValuePair<string, object?>> items) : base(items) { }
    public Configuration Copy() => new(this);
}

[AttributeUsage(AttributeTargets.Property)]
public sealed class OmitEmptyAttribute : Attribute;

/// <summary>The JSON name of a property; defaults to camelCase of the property name.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class JsonNameAttribute(string name) : Attribute { public string Name { get; } = name; }

/// <summary>Excludes a property from JSON.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class JsonSkipAttribute : Attribute;

public class RuleChain
{
    [JsonName("ruleChain")] public RuleChainBaseInfo Info { get; set; } = new();
    public RuleMetadata Metadata { get; set; } = new();

    public RuleNode? GetNode(string nodeId) => Metadata.Nodes?.Find(n => n.Id == nodeId);
}

public sealed class RuleChainBaseInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool DebugMode { get; set; }
    public bool Root { get; set; }
    public bool Disabled { get; set; }
    [OmitEmpty] public Configuration? Configuration { get; set; }
    [OmitEmpty] public Dict? AdditionalInfo { get; set; }

    public object? GetAdditionalInfo(string key) => AdditionalInfo?.GetValueOrDefault(key);
    public void PutAdditionalInfo(string key, object? value) => (AdditionalInfo ??= [])[key] = value;
}

public sealed class RuleMetadata
{
    public int FirstNodeIndex { get; set; }
    [OmitEmpty] public List<EndpointDsl>? Endpoints { get; set; }
    public List<RuleNode>? Nodes { get; set; }
    public List<NodeConnection>? Connections { get; set; }
    [OmitEmpty] public List<RuleChainConnection>? RuleChainConnections { get; set; }
}

public class RuleNode
{
    public string Id { get; set; } = "";
    [OmitEmpty] public Dict? AdditionalInfo { get; set; }
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public bool DebugMode { get; set; }
    public Configuration? Configuration { get; set; }
    [OmitEmpty] public NodeLogConfig? LogConfig { get; set; }

    public object? GetAdditionalInfo(string key) => AdditionalInfo?.GetValueOrDefault(key);
}

public sealed class NodeLogConfig
{
    [OmitEmpty] public string Before { get; set; } = "";
    [OmitEmpty] public string After { get; set; } = "";
}

public sealed class NodeConnection
{
    public string FromId { get; set; } = "";
    public string ToId { get; set; } = "";
    public string Type { get; set; } = "";
    [OmitEmpty] public string Label { get; set; } = "";
}

public sealed class RuleChainConnection
{
    public string FromId { get; set; } = "";
    public string ToId { get; set; } = "";
    public string Type { get; set; } = "";
}

public sealed class RuleChainRunSnapshot : RuleChain
{
    public string Id { get; set; } = "";
    public long StartTs { get; set; }
    public long EndTs { get; set; }
    public List<RuleNodeRunLog> Logs { get; set; } = [];
    [OmitEmpty] public Dict? AdditionalInfo { get; set; }
}

public sealed class RuleNodeRunLog
{
    [JsonName("nodeId")] public string Id { get; set; } = "";
    public RuleMsg InMsg { get; set; } = new();
    public RuleMsg OutMsg { get; set; } = new();
    public string RelationType { get; set; } = "";
    public string Err { get; set; } = "";
    public List<string>? LogItems { get; set; }
    public long StartTs { get; set; }
    public long EndTs { get; set; }

    internal RuleNodeRunLog Clone()
    {
        var copy = (RuleNodeRunLog)MemberwiseClone();
        if (LogItems is not null) copy.LogItems = [.. LogItems];
        return copy;
    }
}

public sealed class EndpointDsl : RuleNode
{
    public List<string>? Processors { get; set; }
    public List<RouterDsl>? Routers { get; set; }
}

public sealed class RouterDsl
{
    public string Id { get; set; } = "";
    public List<object?>? Params { get; set; }
    public FromDsl From { get; set; } = new();
    public ToDsl To { get; set; } = new();
    [OmitEmpty] public Dict? AdditionalInfo { get; set; }
}

public sealed class FromDsl
{
    public string Path { get; set; } = "";
    public Configuration? Configuration { get; set; }
    public List<string>? Processors { get; set; }
}

public sealed class ToDsl
{
    public string Path { get; set; } = "";
    public Configuration? Configuration { get; set; }
    public bool Wait { get; set; }
    public List<string>? Processors { get; set; }
}
