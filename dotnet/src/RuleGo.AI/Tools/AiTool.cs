namespace RuleGo.AI.Tools;

/// <summary>A tool's name, description and JSON-schema parameters, as sent to the model.</summary>
public sealed record ToolInfo(string Name, string Desc, JsonObject? Parameters = null)
{
    public Llm.LlmToolDefinition ToDefinition() =>
        new(Name, Desc, (Parameters ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }).ToJsonString());
}

/// <summary>A tool the agent can describe to the model (Go: eino tool.BaseTool).</summary>
public interface IAiTool
{
    ToolInfo Info(Context ctx);
}

/// <summary>A tool the agent can call with JSON arguments (Go: eino tool.InvokableTool).</summary>
public interface IInvokableTool : IAiTool
{
    Task<string> InvokeAsync(Context ctx, string arguments);
}

/// <summary>A skill tool whose listing is built per call (Go: tool.DynamicSkillLister).</summary>
public interface IDynamicSkillLister : IAiTool
{
    Task<string> ListSkillsAsync(Context ctx);
    string SkillInstruction { get; }
}

public sealed class ToolDefinition
{
    public string Name { get; set; } = "";
    public string Desc { get; set; } = "";
    public object? Config { get; set; }
    public Func<Dict, IAiTool>? Factory { get; set; }
    public IAiTool? Instance { get; set; }
}

public sealed class ToolForm
{
    public string Type { get; set; } = "";
    public string Label { get; set; } = "";
    public string Category { get; set; } = "AI Tool";
    public string Desc { get; set; } = "";
    public List<ComponentFormField>? Fields { get; set; }
    public JsonObject? ParamsOneOf { get; set; }
}

/// <summary>Built-in tools by name, with their default instances and config factories.</summary>
public sealed class ToolRegistry
{
    public static ToolRegistry Default { get; } = new();

    private readonly Lock _lock = new();
    private readonly Dictionary<string, IAiTool> _tools = [];
    private readonly Dictionary<string, ToolDefinition> _defs = [];

    /// <summary>Registers a tool with its default config; the factory builds configured instances.</summary>
    public static void RegisterTool<T>(string name, string desc, T defaultCfg, Func<T, IAiTool> factory, T? formConfig = null) where T : class, new()
    {
        var def = new ToolDefinition
        {
            Name = name, Desc = desc, Config = formConfig ?? defaultCfg,
            Factory = m =>
            {
                var cfg = new T();
                Maps.Decode(m, cfg);
                return factory(cfg);
            },
            Instance = factory(defaultCfg),
        };
        Default.RegisterDef(def);
    }

    public static IAiTool? FromConfig(Config c, string name) => c.GetUdf(name, ScriptTypes.AiTool) as IAiTool;

    public void Register(IAiTool tool)
    {
        var info = tool.Info(Context.Background);
        lock (_lock) _tools[info.Name] = tool;
    }

    public void RegisterDef(ToolDefinition def)
    {
        lock (_lock)
        {
            if (def.Instance is { } inst)
            {
                if (def.Name.Length == 0) def.Name = inst.Info(Context.Background).Name;
                _tools[def.Name] = inst;
            }
            _defs[def.Name] = def;
        }
    }

    public bool Unregister(string name)
    {
        lock (_lock) return _tools.Remove(name) | _defs.Remove(name);
    }

    public IAiTool? Get(string name)
    {
        lock (_lock) return _tools.GetValueOrDefault(name);
    }

    public ToolDefinition? GetDef(string name)
    {
        lock (_lock) return _defs.GetValueOrDefault(name);
    }

    public IReadOnlyDictionary<string, IAiTool> Snapshot()
    {
        lock (_lock) return new Dictionary<string, IAiTool>(_tools);
    }

    public List<ToolInfo> List()
    {
        lock (_lock) return [.. _tools.Values.Select(t => t.Info(Context.Background))];
    }

    public Dict Builtins() => new() { ["tools"] = List() };

    public List<ToolForm> GetToolForms()
    {
        lock (_lock)
        {
            var forms = new List<ToolForm>();
            foreach (var (name, t) in _tools)
            {
                var info = t.Info(Context.Background);
                var form = new ToolForm { Type = name, Label = name, Desc = info.Desc, ParamsOneOf = info.Parameters };
                if (_defs.TryGetValue(name, out var def) && def.Config is not null)
                {
                    if (form.Desc.Length == 0) form.Desc = def.Desc;
                    form.Fields = Forms.GetFields(def.Config);
                }
                forms.Add(form);
            }
            foreach (var (name, def) in _defs)
                if (!_tools.ContainsKey(name))
                    forms.Add(new ToolForm { Type = name, Label = name, Desc = def.Desc, Fields = def.Config is null ? null : Forms.GetFields(def.Config) });
            return forms;
        }
    }
}

/// <summary>Builds JSON-schema parameter objects for tool infos.</summary>
public static class ToolSchema
{
    public static JsonObject Obj(params (string Name, JsonObject Schema)[] props) => Obj(null, props);

    public static JsonObject Obj(string[]? required, params (string Name, JsonObject Schema)[] props)
    {
        var p = new JsonObject();
        foreach (var (n, s) in props) p[n] = s;
        var o = new JsonObject { ["type"] = "object", ["properties"] = p };
        if (required is { Length: > 0 }) o["required"] = new JsonArray([.. required.Select(r => (JsonNode)r)]);
        return o;
    }

    public static JsonObject Prop(string type, string desc, params string[] enumValues)
    {
        var o = new JsonObject { ["type"] = type, ["description"] = desc };
        if (enumValues.Length > 0) o["enum"] = new JsonArray([.. enumValues.Select(e => (JsonNode)e)]);
        return o;
    }

    public static JsonObject Array(string desc, JsonObject items) => new() { ["type"] = "array", ["description"] = desc, ["items"] = items };
}
