namespace RuleGo.Components.Transform;

public sealed class ExprTransformNodeConfiguration
{
    [Field("Expression", "Single expression to transform msg. Result replaces msg data. Takes priority over mapping")] public string Expr { get; set; } = "";
    [Field("Mapping", """Field-to-expression map, e.g. {"name":"upper(msg.name)"}. Used when expr is empty""")] public Dictionary<string, string>? Mapping { get; set; }
}

public sealed class ExprTransformNode : NodeBase, IDesc
{
    private ExprTemplate? _expr;
    private Dictionary<string, ExprTemplate> _mapping = [];
    public ExprTransformNodeConfiguration Config { get; } = new();
    public override string Type => "exprTransform";
    public override INode New() => new ExprTransformNode();
    public string Desc => "Transform messages using expr-lang. Single expr replaces msg, or mapping creates multi-field JSON. Variables: id, ts, data, msg, metadata, type, dataType. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.Expr.Trim() is { Length: > 0 } e) _expr = new(e);
        else _mapping = (Config.Mapping ?? []).ToDictionary(p => p.Key, p => new ExprTemplate(p.Value));
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        try
        {
            var env = NodeUtils.GetEnv(ctx, msg);
            object? result;
            if (_expr is not null) result = _expr.Execute(env);
            else
            {
                result = _mapping.ToDictionary(p => p.Key, p => p.Value.Execute(env));
                msg.DataType = DataTypes.Json;
            }
            msg.SetData(Str.ToStringOrThrow(result));
        }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        ctx.TellSuccess(msg);
    }
}

public sealed class JsTransformNodeConfiguration
{
    [Field("Transform Script", "JavaScript script, must return {'msg':msg,'metadata':metadata,'msgType':msgType}. Params: msg, metadata, msgType, dataType", Required = true)]
    public string JsScript { get; set; } = "";
}

public sealed class JsTransformNode : NodeBase, IDesc
{
    public const string DefaultScript = "return {'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':dataType};";
    public static readonly RuleGoException ReturnFormatError = new("return the value is not a map");
    private JsEngine? _js;
    public JsTransformNodeConfiguration Config { get; } = new() { JsScript = DefaultScript };
    public override string Type => "jsTransform";
    public override INode New() => new JsTransformNode();
    public string Desc => "Transform messages using JavaScript. Must return {'msg':msg,'metadata':metadata,'msgType':msgType}. Params: msg, metadata, msgType, dataType.";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        // The default script is the identity transform; skip the engine entirely.
        if (Config.JsScript.Trim() is "" or DefaultScript) return;
        _js = JsEngine.Wrapped(ruleConfig, $"function Transform(msg, metadata, msgType, dataType) {{\n{Config.JsScript}\n}}", configuration);
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        if (_js is null) { ctx.TellSuccess(msg); return; }
        try
        {
            if (_js.Execute(ctx, "Transform", NodeUtils.GetDataByType(msg), msg.Metadata.Values(), msg.Type, msg.DataType) is not Dict result)
            {
                ctx.TellFailure(msg, ReturnFormatError);
                return;
            }
            Apply(msg, result);
        }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        ctx.TellSuccess(msg);
    }

    private static void Apply(RuleMsg msg, Dict result)
    {
        if (result.TryGetValue(Keys.DataType, out var dt) && Str.ToString(dt) is { Length: > 0 } dataType) msg.DataType = dataType;
        if (result.TryGetValue(Keys.MsgType, out var mt)) msg.Type = Str.ToString(mt);
        if (result.TryGetValue(Keys.Metadata, out var md)) msg.Metadata.ReplaceAll(Str.ToStringMap(md));
        if (result.TryGetValue(Keys.Msg, out var data)) SetData(msg, data);
    }

    private static void SetData(RuleMsg msg, object? data)
    {
        if ((data as byte[] ?? (data is List<object?> list ? ToBytes(list) : null)) is { } bytes) msg.SetBytes(bytes);
        else msg.SetData(Str.ToStringOrThrow(data));
    }

    /// <summary>Go's reading of an array result: numbers are bytes, checked in order; the first non-number makes it text (null).</summary>
    private static byte[]? ToBytes(List<object?> list)
    {
        var bytes = new byte[list.Count];
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not (long or double or int)) return null;
            bytes[i] = ToByte(Convert.ToDouble(list[i], CultureInfo.InvariantCulture), i);
        }
        return bytes;
    }

    private static byte ToByte(double v, int index) => v is >= 0 and <= 255 && v == Math.Truncate(v)
        ? (byte)v
        : throw new RuleGoException($"byte array element at index {index} has invalid value {Str.ToString(v)}: must be integer in range 0-255");
}

public sealed class MetadataTransformNodeConfiguration
{
    [Field("Mapping", """Field-to-expression map, e.g. {"temperature":"msg.temperature"}""", Required = true)] public Dictionary<string, string> Mapping { get; set; } = [];
    [Field("Is New", "true=create new metadata structure, false=update existing keys")] public bool IsNew { get; set; }
}

public sealed class MetadataTransformNode : NodeBase, IDesc
{
    private Dictionary<string, ExprTemplate> _mapping = [];
    public MetadataTransformNodeConfiguration Config { get; } = new() { Mapping = new() { ["temperature"] = "msg.temperature" } };
    public override string Type => "metadataTransform";
    public override INode New() => new MetadataTransformNode();
    public string Desc => "Transform message metadata using expr-lang mapping. isNew=true replaces all metadata, false updates existing keys. Variables: id, ts, data, msg, metadata, type, dataType";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Config.Mapping = [];
        Maps.Decode(configuration, Config);
        _mapping = Config.Mapping.ToDictionary(p => p.Key, p => new ExprTemplate(p.Value));
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        Dictionary<string, string> values;
        try
        {
            var env = NodeUtils.GetEnv(ctx, msg);
            values = _mapping.ToDictionary(p => p.Key, p => Str.ToString(p.Value.Execute(env)));
        }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        if (Config.IsNew) msg.Metadata.ReplaceAll(values);
        else foreach (var (k, v) in values) msg.Metadata.PutValue(k, v);
        ctx.TellSuccess(msg);
    }
}

public sealed class TemplateNodeConfiguration
{
    [Field("Template", "Go text/template content or 'file:/path/to/template'. Variables: .id, .ts, .data, .msg, .metadata, .type, .dataType", Required = true)]
    public string Template { get; set; } = "";
}

public sealed class TemplateNode : NodeBase, IDesc
{
    private GoTemplate? _template;
    public TemplateNodeConfiguration Config { get; } = new()
    {
        Template = "\"id\": \"{{ .id}}\"\n\"ts\": \"{{ .ts}}\"\n\"type\": \"{{ .type}}\"\n\"msgType\": \"{{ .msgType}}\"\n\"data\": \"{{ .data | escape}}\"\n\"dataType\": \"{{ .dataType}}\"\n",
    };
    public override string Type => "text/template";
    public override INode New() => new TemplateNode();
    public string Desc => "Transform messages using Go text/template. Variables: .id, .ts, .data, .msg, .metadata, .type, .dataType. Supports 'file:' prefix for external templates. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        var text = Config.Template;
        if (text.StartsWith("file:", StringComparison.Ordinal))
        {
            try { text = File.ReadAllText(text["file:".Length..]); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException(e.Message, e); }
        }
        _template = GoTemplate.Parse(text, BuiltinFuncs.Template.GetAll());
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        string text;
        try { text = _template!.Execute(NodeUtils.GetEnv(ctx, msg)); }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return; }
        msg.SetData(text);
        ctx.TellSuccess(msg);
    }
}
