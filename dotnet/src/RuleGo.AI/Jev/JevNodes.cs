using System.Net;
using System.Net.Http.Headers;
using RuleGo.Components;
namespace RuleGo.AI.Jev;

/// <summary>Constants of the TypeSafe AI System One (Jev) nodes.</summary>
public static class JevConstants
{
    public const string DefaultUrl = "https://api.typesafe.ai/v1/systemone", DefaultModel = "jev-latest";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    public const int DefaultMaxRetries = 2, MaxChoiceOptions = 255, MaxScoreLevels = 10;
    public const double GateThreshold = 0.5, DefaultMinConfidence = 0.5;
    public const string AnswerQuestionId = "answer", MetadataPrefix = "jev", FilterMetadataPrefix = "jevFilter";
    public const string AnswerChoice = "choice", AnswerNoul = "noul", AnswerScore = "score";
    public const string OutputMetadata = "metadata", OutputData = "data";
}

public class JevCommonConfig
{
    [Field("API URL", "System One endpoint, e.g. https://api.typesafe.ai/v1/systemone", Required = true)] public string Url { get; set; } = "";
    [Field("API Key", "System One API key. Supports ${global.xxx} templates", Required = true)] public string Key { get; set; } = "";
    [Field("Model", "Model name, e.g. jev-latest")] public string Model { get; set; } = "";
    [Field("Input Expression", "State expression. Supports ${msg.key} and ${metadata.key}. Empty uses msg.GetData()")] public string Input { get; set; } = "";
}

public sealed class JevConfiguration : JevCommonConfig
{
    [Field("Question", "The single question to ask about the input, e.g. '选择最匹配的意图' or '该命令具有破坏性'", Required = true)] public string Question { get; set; } = "";
    [Field("Answer Type", "choice: options, route by winning option; noul: yes/no statement, route True/False; score: ordered levels, route by nearest level")] public string AnswerType { get; set; } = "";
    [Field("Options", "choice: option list (also the route relations); score: 2-10 ordered levels; ignored by noul")] public List<JevOption>? Options { get; set; }
    [Field("Extra Questions", "Asked in parallel with the main question in one request; answers are tagged only and never affect routing")] public List<JevExtraQuestion>? ExtraQuestions { get; set; }
    [Field("Output To", "metadata: write results to msg.Metadata (default, payload untouched); data (alias msg): replace msg.Data with the results JSON object")] public string OutputTo { get; set; } = "";
    [Field("Min Confidence", "Answers below this confidence go to the Default relation instead of the winning option. Default 0.5, negative disables")] public double MinConfidence { get; set; }
}

public sealed class JevFilterConfiguration : JevCommonConfig
{
    [Field("Question", "The claim to verify against the input, e.g. '该命令会修改或删除数据，具有破坏性'. Probability >= 0.5 routes True", Required = true)] public string Question { get; set; } = "";
}

public sealed class JevExtraQuestion
{
    [Field("ID", "Answer key in the results (metadata: jev.<id>, data: <id>)", Required = true)] public string Id { get; set; } = "";
    [Field("Type", "noul: yes/no; choice: pick one; score: rubric rating", Required = true)] public string Type { get; set; } = "";
    [Field("Question", "What to ask about the input", Required = true)] public string Question { get; set; } = "";
    [Field("Options", "choice: option->description; score: 2-10 ordered levels; ignored by noul")] public List<JevOption>? Options { get; set; }
}

public sealed class JevOption
{
    [Field("Name", "Option or level name, used as route relation type", Required = true)] public string Name { get; set; } = "";
    [Field("Description", "What this option/level means, helps the model decide")] public string Description { get; set; } = "";
}

public sealed class JevAnswer
{
    public string Type { get; set; } = "";
    public string Choice { get; set; } = "";
    public double? Noul { get; set; }
    public double? Score { get; set; }
    public double? Confidence { get; set; }
    public SortedDictionary<string, double>? Probabilities { get; set; }

    public string PrimaryValue => Type switch
    {
        JevConstants.AnswerChoice => Choice,
        JevConstants.AnswerNoul => Noul is { } n ? GoStrconv.FormatPlain(n) : "",
        JevConstants.AnswerScore => Score is { } s ? GoStrconv.FormatPlain(s) : "",
        _ => "",
    };

    public object Value => Type switch
    {
        JevConstants.AnswerNoul when Noul is { } n => n,
        JevConstants.AnswerScore when Score is { } s => s,
        _ => Choice,
    };
}

public sealed record JevResponse(string Model, Dictionary<string, JevAnswer> Answers, int InputTokens, int OutputTokens);

/// <summary>Client of the System One API: retries network errors, 429 and 529 with backoff 200ms, 400ms ...</summary>
public sealed class JevClient(TimeSpan timeout, HttpClient? http = null)
{
    private readonly HttpClient _http = http ?? new HttpClient { Timeout = timeout };

    public async Task<JevResponse> QueryAsync(string url, string apiKey, string model, object state, Dict questions, int maxRetries, CancellationToken ct)
    {
        var body = GoJson.Serialize(new Dict { ["model"] = model, ["state"] = state, ["questions"] = questions });
        Exception? last = null;
        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(200 << (attempt - 1)), ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (apiKey.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            HttpResponseMessage resp;
            try { resp = await _http.SendAsync(req, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException { InnerException: TimeoutException })
            {
                last = new RuleGoException($"failed to call System One API: {e.Message}", e);
                continue;
            }
            using (resp)
            {
                var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var status = (int)resp.StatusCode;
                if (resp.StatusCode == HttpStatusCode.TooManyRequests || status == 529) { last = new RuleGoException($"System One API overloaded (HTTP {status})"); continue; }
                if (status is < 200 or >= 300) throw new RuleGoException($"System One API error (HTTP {status}): {(text.Length <= 200 ? text : text[..200] + "...")}");
                return Parse(text);
            }
        }
        throw last!;
    }

    internal static JevResponse Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var answers = new Dictionary<string, JevAnswer>();
            if (root.TryGetProperty("answers", out var a) && a.ValueKind == JsonValueKind.Object)
                foreach (var p in a.EnumerateObject()) answers[p.Name] = ParseAnswer(p.Value);
            var usage = root.TryGetProperty("usage", out var u) ? u : default;
            return new(Llm.ChatJson.Str(root, "model"), answers, Int(usage, "input_tokens"), Int(usage, "output_tokens"));
        }
        catch (JsonException e) { throw new RuleGoException($"failed to parse response: {e.Message}", e); }
    }

    private static JevAnswer ParseAnswer(JsonElement e)
    {
        static double? Num(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        var answer = new JevAnswer { Type = Llm.ChatJson.Str(e, "type"), Choice = Llm.ChatJson.Str(e, "choice"), Noul = Num(e, "noul"), Score = Num(e, "score"), Confidence = Num(e, "confidence") };
        if (e.TryGetProperty("probabilities", out var p) && p.ValueKind == JsonValueKind.Object)
            answer.Probabilities = new(p.EnumerateObject().Where(x => x.Value.ValueKind == JsonValueKind.Number).ToDictionary(x => x.Name, x => x.Value.GetDouble()), StringComparer.Ordinal);
        return answer;
    }

    private static int Int(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
}

/// <summary>Input, key and client shared by ai/jev and ai/jevFilter.</summary>
public abstract class JevNodeBase : NodeBase, IDesc
{
    private Template? _input, _keyTemplate;
    private string _key = "";
    private bool _hasVar;
    internal JevClient Client { get; set; } = null!;
    public abstract string Desc { get; }

    protected void InitCommon(JevCommonConfig cfg)
    {
        cfg.Url = cfg.Url.Trim() is { Length: > 0 } u ? u : JevConstants.DefaultUrl;
        cfg.Model = cfg.Model.Trim() is { Length: > 0 } m ? m : JevConstants.DefaultModel;
        cfg.Input = cfg.Input.Trim();
        if (cfg.Input.Length > 0) { _input = Compile(cfg.Input, "invalid input expression"); _hasVar |= _input.HasVar; }
        _key = cfg.Key.Trim();
        if (_key.Length > 0 && Compile(_key, "invalid key template") is { HasVar: true } kt) { _keyTemplate = kt; _hasVar = true; }
        Client = new JevClient(JevConstants.DefaultTimeout);
    }

    private static Template Compile(string text, string error)
    {
        try { return Template.Create(text); }
        catch (RuleGoException e) { throw new RuleGoException($"{error}: {e.Message}", e); }
    }

    protected Dict? Env(IRuleContext ctx, RuleMsg msg) => _hasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null;

    protected string ApiKey(Dict? env)
    {
        if (_keyTemplate is null) return _key;
        try { return Str.ToString(_keyTemplate.Execute(env)); }
        catch (RuleGoException e) { throw new RuleGoException($"failed to execute key template: {e.Message}", e); }
    }

    /// <summary>The input text; JSON objects and arrays are sent as structured state.</summary>
    protected object BuildState(Dict? env, RuleMsg msg)
    {
        string text;
        if (_input is null) text = msg.GetData();
        else
        {
            try { text = Str.ToString(_input.Execute(env)); }
            catch (RuleGoException e) { throw new RuleGoException($"failed to execute input template: {e.Message}", e); }
        }
        text = text.Trim();
        if (text.Length == 0) throw new RuleGoException("empty state: input data is empty");
        if ((msg.DataType == DataTypes.Json || text.StartsWith('{') || text.StartsWith('[')) && GoJson.TryParse(text, out var v) && v is Dict or List<object?>) return v!;
        return text;
    }

    protected static Dict NoulQuestion(string statement) => new() { ["type"] = JevConstants.AnswerNoul, ["instructions"] = statement };

    protected static void WriteDecision(Metadata md, string prefix, JevResponse resp, JevAnswer a)
    {
        md.PutValue(prefix + ".model", resp.Model);
        md.PutValue(prefix + ".usage", $"{resp.InputTokens}/{resp.OutputTokens}");
        WriteAnswer(md, prefix, "answer", a);
    }

    protected static void WriteAnswer(Metadata md, string prefix, string key, JevAnswer a)
    {
        md.PutValue($"{prefix}.{key}", a.PrimaryValue);
        if (a.Confidence is { } c) md.PutValue($"{prefix}.{key}.confidence", GoStrconv.FormatPlain(c));
        if (a.Probabilities is { } p) md.PutValue($"{prefix}.{key}.probabilities", GoJson.Serialize(p.ToDictionary(x => x.Key, x => (object?)x.Value)));
    }

    protected static string NoulRelation(JevAnswer a) =>
        a.Noul is not { } n ? throw new RuleGoException("no noul probability returned") : n >= JevConstants.GateThreshold ? RelationTypes.True : RelationTypes.False;

    protected async Task<(JevResponse Resp, JevAnswer Answer)?> AskAsync(IRuleContext ctx, RuleMsg msg, string url, string model, Func<Dict> questions)
    {
        try
        {
            var env = Env(ctx, msg);
            var state = BuildState(env, msg);
            var resp = await Client.QueryAsync(url, ApiKey(env), model, state, questions(), JevConstants.DefaultMaxRetries, ctx.Context.Token).ConfigureAwait(false);
            if (resp.Answers.TryGetValue(JevConstants.AnswerQuestionId, out var a)) return (resp, a);
            await ctx.TellFailure(msg, new RuleGoException("no answer returned"));
        }
        catch (Exception e) when (e is RuleGoException or OperationCanceledException or HttpRequestException)
        {
            await ctx.TellFailure(msg, e);
        }
        return null;
    }
}

/// <summary>ai/jev: asks System One one question and routes by the answer: the winning option, True/False, or the nearest level.</summary>
public sealed class JevNode : JevNodeBase
{
    private string _answerType = "", _outputTo = "";
    private List<string> _levels = [];
    private readonly List<(string Id, Dict Doc)> _extras = [];

    public JevConfiguration Config { get; } = new()
    {
        Url = JevConstants.DefaultUrl, Model = JevConstants.DefaultModel, AnswerType = JevConstants.AnswerChoice,
        MinConfidence = JevConstants.DefaultMinConfidence, Question = "选择与输入内容最匹配的意图",
        Options = [new() { Name = "createRule", Description = "创建条件触发的自动化联动规则" }, new() { Name = "control", Description = "控制设备开关或调节参数" }, new() { Name = "query", Description = "查询设备当前状态或数值" }],
    };
    public override string Type => "ai/jev";
    public override INode New() => new JevNode();
    public override string Desc => "Ask one question via TypeSafe AI System One (Jev) and route by the answer. Answer types: choice (options), noul (yes/no, True/False), score (ordered levels). Asks extra questions in parallel for tagging only. outputTo metadata writes results to msg.Metadata (default); outputTo data/msg replaces msg.Data with the results JSON. Low-confidence answers go to the Default relation";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.MinConfidence == 0) Config.MinConfidence = JevConstants.DefaultMinConfidence;
        _answerType = Config.AnswerType.Trim().ToLowerInvariant() is { Length: > 0 } t ? t : JevConstants.AnswerChoice;
        if (_answerType is not (JevConstants.AnswerChoice or JevConstants.AnswerNoul or JevConstants.AnswerScore))
            throw new RuleGoException($"unsupported answerType '{Config.AnswerType}', expected choice|noul|score");
        _outputTo = Config.OutputTo.Trim().ToLowerInvariant() switch { "" => JevConstants.OutputMetadata, "msg" => JevConstants.OutputData, var o => o };
        if (_outputTo is not (JevConstants.OutputMetadata or JevConstants.OutputData))
            throw new RuleGoException($"unsupported outputTo '{Config.OutputTo}', expected metadata|data");
        if (Config.Question.Trim().Length == 0) throw new RuleGoException("question is required");
        _levels = ValidateOptions(_answerType, Config.Options ?? []);
        foreach (var q in Config.ExtraQuestions ?? []) { q.Id = q.Id.Trim(); q.Question = q.Question.Trim(); }
        ValidateExtras();
        InitCommon(Config);
    }

    internal static List<string> ValidateOptions(string answerType, List<JevOption> opts)
    {
        switch (answerType)
        {
            case JevConstants.AnswerNoul: return [];
            case JevConstants.AnswerChoice:
                if (opts.Count < 2) throw new RuleGoException("choice requires at least 2 options");
                if (opts.Count > JevConstants.MaxChoiceOptions) throw new RuleGoException($"choice supports at most {JevConstants.MaxChoiceOptions} options");
                var seen = new HashSet<string>();
                for (var i = 0; i < opts.Count; i++)
                {
                    var name = opts[i].Name.Trim();
                    if (name.Length == 0) throw new RuleGoException($"options[{i}]: name is required");
                    if (!seen.Add(name)) throw new RuleGoException($"options[{i}]: duplicate option name '{name}'");
                }
                return [];
            default:
                if (opts.Count is < 2 or > JevConstants.MaxScoreLevels) throw new RuleGoException($"score requires 2-{JevConstants.MaxScoreLevels} ordered levels in options");
                return [.. opts.Select((o, i) => o.Name.Trim() is { Length: > 0 } n ? n : throw new RuleGoException($"options[{i}]: name is required"))];
        }
    }

    private void ValidateExtras()
    {
        var seen = new HashSet<string>();
        var qs = Config.ExtraQuestions ?? [];
        for (var i = 0; i < qs.Count; i++)
        {
            var q = qs[i];
            if (q.Id.Length == 0) throw new RuleGoException($"extraQuestions[{i}]: id is required");
            if (q.Id == JevConstants.AnswerQuestionId) throw new RuleGoException($"extraQuestions[{i}]: id '{JevConstants.AnswerQuestionId}' is reserved");
            if (!seen.Add(q.Id)) throw new RuleGoException($"extraQuestions[{i}]: duplicate id '{q.Id}'");
            if (q.Question.Length == 0) throw new RuleGoException($"extraQuestions[{i}] '{q.Id}': question is required");
            var t = q.Type.Trim().ToLowerInvariant() is { Length: > 0 } tt ? tt : JevConstants.AnswerChoice;
            if (t is not (JevConstants.AnswerChoice or JevConstants.AnswerNoul or JevConstants.AnswerScore))
                throw new RuleGoException($"extraQuestions[{i}] '{q.Id}': unsupported answerType '{q.Type}', expected noul|choice|score");
            try { ValidateOptions(t, q.Options ?? []); }
            catch (RuleGoException e) { throw new RuleGoException($"extraQuestions[{i}] '{q.Id}': {e.Message}", e); }
            _extras.Add((q.Id, QuestionDoc(t, q.Question, q.Options ?? [])));
        }
    }

    internal static Dict QuestionDoc(string answerType, string question, List<JevOption> opts) => answerType switch
    {
        JevConstants.AnswerNoul => NoulQuestion(question),
        JevConstants.AnswerScore => new()
        {
            ["type"] = JevConstants.AnswerScore, ["instructions"] = question,
            ["criteria"] = opts.Select(o => (object?)(o.Description.Trim() is { Length: > 0 } d ? d : o.Name.Trim())).ToList(),
        },
        _ => new() { ["type"] = JevConstants.AnswerChoice, ["instructions"] = question, ["criteria"] = opts.ToDictionary(o => o.Name.Trim(), o => (object?)o.Description) },
    };

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        Dict Questions()
        {
            var qs = new Dict { [JevConstants.AnswerQuestionId] = QuestionDoc(_answerType, Config.Question.Trim(), Config.Options ?? []) };
            foreach (var (id, doc) in _extras) qs[id] = doc;
            return qs;
        }
        if (await AskAsync(ctx, msg, Config.Url, Config.Model, Questions).ConfigureAwait(false) is not var (resp, a)) return;
        if (_outputTo == JevConstants.OutputData) WriteToPayload(msg, resp, a);
        else
        {
            WriteDecision(msg.Metadata, JevConstants.MetadataPrefix, resp, a);
            foreach (var (id, _) in _extras)
                if (resp.Answers.TryGetValue(id, out var ea)) WriteAnswer(msg.Metadata, JevConstants.MetadataPrefix, id, ea);
            if (a.Type == JevConstants.AnswerScore && a.Score is not null) msg.Metadata.PutValue(JevConstants.MetadataPrefix + ".level", NearestLevel(a));
        }
        string relation;
        try { relation = RouteRelation(a); }
        catch (RuleGoException e) { await ctx.TellFailure(msg, e); return; }
        await ctx.TellNext(msg, relation);
    }

    private string RouteRelation(JevAnswer a) => a.Type switch
    {
        JevConstants.AnswerChoice when a.Choice.Length == 0 => throw new RuleGoException("empty choice returned"),
        JevConstants.AnswerChoice => a.Confidence < Config.MinConfidence ? RelationTypes.Default : a.Choice,
        JevConstants.AnswerNoul => NoulRelation(a),
        JevConstants.AnswerScore when a.Score is null => throw new RuleGoException("no score returned"),
        JevConstants.AnswerScore => a.Confidence < Config.MinConfidence ? RelationTypes.Default : NearestLevel(a),
        _ => throw new RuleGoException($"unsupported answer type '{a.Type}'"),
    };

    private string NearestLevel(JevAnswer a) => _levels[Math.Clamp((int)Math.Round(a.Score!.Value, MidpointRounding.AwayFromZero), 0, _levels.Count - 1)];

    private void WriteToPayload(RuleMsg msg, JevResponse resp, JevAnswer a)
    {
        var result = new Dict
        {
            ["model"] = resp.Model, ["usage"] = new Dict { ["input"] = (long)resp.InputTokens, ["output"] = (long)resp.OutputTokens }, ["answer"] = a.Value,
        };
        void Tag(string key, JevAnswer x)
        {
            if (x.Confidence is { } c) result[key + ".confidence"] = c;
            if (x.Probabilities is { } p) result[key + ".probabilities"] = p.ToDictionary(e => e.Key, e => (object?)e.Value);
        }
        Tag("answer", a);
        if (a.Type == JevConstants.AnswerScore && a.Score is not null) result["level"] = NearestLevel(a);
        foreach (var (id, _) in _extras)
        {
            if (!resp.Answers.TryGetValue(id, out var ea)) continue;
            result[id] = ea.Value;
            Tag(id, ea);
        }
        msg.SetData(GoJson.Serialize(result));
        msg.DataType = DataTypes.Json;
    }
}

/// <summary>ai/jevFilter: a jsFilter-style gate; True when System One finds the statement holds (probability &gt;= 0.5).</summary>
public sealed class JevFilterNode : JevNodeBase
{
    public JevFilterConfiguration Config { get; } = new() { Url = JevConstants.DefaultUrl, Model = JevConstants.DefaultModel, Question = "该命令会修改或删除数据，具有破坏性" };
    public override string Type => "ai/jevFilter";
    public override INode New() => new JevFilterNode();
    public override string Desc => "jsFilter-style gate via TypeSafe AI System One (Jev): verify one statement against the input, route True when the noul probability >= 0.5, otherwise False. No scripting: write a natural-language statement instead of code";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.Question.Trim().Length == 0) throw new RuleGoException("question is required");
        InitCommon(Config);
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        if (await AskAsync(ctx, msg, Config.Url, Config.Model, () => new Dict { [JevConstants.AnswerQuestionId] = NoulQuestion(Config.Question.Trim()) }).ConfigureAwait(false) is not var (resp, a)) return;
        WriteDecision(msg.Metadata, JevConstants.FilterMetadataPrefix, resp, a);
        string relation;
        try { relation = NoulRelation(a); }
        catch (RuleGoException e) { await ctx.TellFailure(msg, e); return; }
        await ctx.TellNext(msg, relation);
    }
}
