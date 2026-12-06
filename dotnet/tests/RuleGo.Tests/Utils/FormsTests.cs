namespace RuleGo.Tests.Utils;

/// <summary>
/// utils/reflect/reflect_test.go: visual-editor forms built from synthetic configuration classes.
/// Go reads struct tags by reflection; .NET reads <see cref="FieldAttribute"/>. GoldenTests.ComponentForms checks the real components.
/// </summary>
public class FormsTests
{
    private abstract class Node(string type) : NodeBase
    {
        public override string Type => type;
        public override INode New() => this;
    }

    private static ComponentFormField F(ComponentForm f, string name) => Assert.Single(f.Fields!, x => x.Name == name);

    // ---- TestGetFieldsExcludePrivateFields ----
    private sealed class PrivateConfig
    {
        [Field("公有字段", "这是一个公有字段")] public string PublicField { get; set; } = "";
        [Field("另一个公有字段", "这是另一个公有字段")] public int AnotherPublic { get; set; }
        private string Hidden { get; set; } = "";
        public override string ToString() => Hidden + Internal;
        internal string Internal { get; set; } = "";
    }
    private sealed class PrivateNode() : Node("private") { public PrivateConfig Config { get; set; } = new(); }

    [Fact]
    public void GetFields_ExcludesNonPublic()
    {
        var f = Forms.GetComponentForm(new PrivateNode());
        Assert.Equal(["publicField", "anotherPublic"], f.Fields!.Select(x => x.Name));
        Assert.Equal(("公有字段", "这是一个公有字段"), (F(f, "publicField").Label, F(f, "publicField").Desc));
        Assert.Equal(("另一个公有字段", "这是另一个公有字段"), (F(f, "anotherPublic").Label, F(f, "anotherPublic").Desc));
    }

    // ---- TestGetFieldsWithJSONTag(s): names, rules and component JSON ----
    private sealed class TagConfig
    {
        [JsonName("required_field"), Field("必填字段", Rules = """[{"required":true,"message":"此字段为必填项"},{"min":3,"message":"最少3个字符"}]""")]
        public string RequiredField { get; set; } = "";
        [JsonName("select_field"), Field("选择字段", Component = """{"type":"select","filterable":true,"options":[{"label":"选项1","value":"option1"},{"label":"选项2","value":"option2"}]}""")]
        public string SelectField { get; set; } = "";
        [JsonName("complex_field"), Field("复杂字段",
            Rules = """[{"required":true,"message":"必填"},{"min":1,"message":"最小1"},{"max":100,"message":"最大100"}]""",
            Component = """{"type":"number","step":1,"placeholder":"请输入1-100的数字"}""")]
        public int ComplexField { get; set; }
        [JsonName("mixed_field"), Field("混合字段", Required = true, Rules = """[{"pattern":"^[a-zA-Z]+$","message":"只能包含字母"}]""")]
        public string MixedField { get; set; } = "";
    }
    private sealed class TagNode() : Node("tags") { public TagConfig Config { get; set; } = new(); }

    [Fact]
    public void GetFields_JsonNames_Rules_Component()
    {
        var f = Forms.GetComponentForm(new TagNode());
        Assert.Equal(4, f.Fields!.Count);
        var req = F(f, "required_field");
        Assert.Equal("必填字段", req.Label);
        Assert.Equal(2, req.Rules!.Count);
        Assert.Equal((true, "此字段为必填项"), (req.Rules[0]["required"], req.Rules[0]["message"]));
        Assert.Equal((3.0, "最少3个字符"), (req.Rules[1]["min"], req.Rules[1]["message"]));
        var sel = F(f, "select_field");
        Assert.Equal(("select", true), (sel.Component!["type"], sel.Component["filterable"]));
        var options = (List<object?>)sel.Component["options"]!;
        Assert.Equal(2, options.Count);
        Assert.Equal(("选项1", "option1"), (((Dict)options[0]!)["label"], ((Dict)options[0]!)["value"]));
        var cx = F(f, "complex_field");
        Assert.Equal(3, cx.Rules!.Count);
        Assert.Equal(("number", 1.0, "请输入1-100的数字"), (cx.Component!["type"], cx.Component["step"], cx.Component["placeholder"]));
        var mixed = F(f, "mixed_field");
        Assert.Equal(2, mixed.Rules!.Count); // the required flag's rule plus the JSON rule
        Assert.Equal((true, "This field is required"), (mixed.Rules[0]["required"], mixed.Rules[0]["message"]));
        Assert.Equal(("^[a-zA-Z]+$", "只能包含字母"), (mixed.Rules[1]["pattern"], mixed.Rules[1]["message"]));
    }

    // ---- TestGetFieldsWithSquash / TestGetFieldsWithJsonSquash ----
    private sealed class BaseConfig { [Field("基础字段")] public string BaseField { get; set; } = ""; }
    private sealed class SquashConfig
    {
        [Squash] public BaseConfig Base { get; set; } = new();
        [Field("其他字段")] public string OtherField { get; set; } = "";
    }
    private sealed class SquashNode() : Node("squash") { public SquashConfig Config { get; set; } = new(); }

    [Fact]
    public void GetFields_Squash_FlattensNestedConfig()
    {
        var f = Forms.GetComponentForm(new SquashNode());
        Assert.Equal(["baseField", "otherField"], f.Fields!.Select(x => x.Name));
        Assert.Equal(("基础字段", "其他字段"), (F(f, "baseField").Label, F(f, "otherField").Label));
    }

    // ---- TestGetFieldsWithRefTag / TestRefTagEmptyWhenNotSet ----
    private sealed class RefConfig
    {
        [Field(Ref = "primary")] public string Server { get; set; } = "";
        [Field(Ref = "shared")] public string Username { get; set; } = "";
        [Field(Ref = "shared")] public string Password { get; set; } = "";
        [Field] public string Topic { get; set; } = "";
    }
    private sealed class RefNode() : Node("testRefTag") { public RefConfig Config { get; set; } = new(); }

    [Fact]
    public void GetFields_RefTag()
    {
        var f = Forms.GetComponentForm(new RefNode());
        Assert.Equal("testRefTag", f.Type);
        Assert.Equal(["primary", "shared", "shared", ""], f.Fields!.Select(x => x.Ref));
    }

    // ---- TestGetFieldsKindNames ----
    private sealed class Sub { public string Inner { get; set; } = ""; }
    private sealed class KindConfig
    {
        public Dictionary<string, string> HeaderMap { get; set; } = [];
        public List<string> Tags { get; set; } = [];
        public int[] Fixed { get; set; } = new int[2];
        public Sub Sub { get; set; } = new();
        public double Ratio { get; set; }
        public bool Flag { get; set; }
        public long Big { get; set; }
    }
    private sealed class KindNode() : Node("richKind") { public KindConfig Config { get; set; } = new(); }

    [Fact]
    public void GetFields_KindNames()
    {
        var f = Forms.GetComponentForm(new KindNode());
        Assert.Equal(["map", "array", "array", "struct", "float64", "bool", "int64"], f.Fields!.Select(x => x.Type));
        Assert.Equal("inner", Assert.Single(F(f, "sub").Fields!).Name);
    }

    // ---- TestGetComponentConfig / TestGetComponentConfigBranches ----
    private sealed class LowerConfigNode() : Node("lower") { private Sub Config { get; } = new(); }
    private sealed class NoConfigNode() : Node("none");

    [Fact]
    public void GetComponentConfig_PrivateOrMissingConfig()
    {
        Assert.IsType<Sub>(Forms.GetConfig(new LowerConfigNode()));
        Assert.Equal("inner", Assert.Single(Forms.GetComponentForm(new LowerConfigNode()).Fields!).Name);
        Assert.Null(Forms.GetConfig(new NoConfigNode()));
        Assert.Empty(Forms.GetComponentForm(new NoConfigNode()).Fields ?? []);
    }

    // ---- TestGetComponentFormRelationTypes / EndpointKind / DefGetter / CategoryAndDesc ----
    private sealed class TypedNode(string type) : Node(type);
    private sealed class MyFilterNode() : Node("f");
    private sealed class SwitchNamedNode() : Node("s");
    private sealed class DefNode() : Node("orig"), IComponentDef
    {
        public ComponentForm Def() => new() { Type = "overriddenType", Category = "overriddenCategory", Order = 9, Fields = [new() { Name = "only" }] };
    }
    private sealed class CategoryDescNode() : Node("cd"), ICategory, IDesc
    {
        public string Category => "custom-category";
        public string Desc => "custom-desc";
    }

    [Fact]
    public void GetComponentForm_RelationTypes_Kind_DefOverride_CategoryDesc()
    {
        Assert.Equal([RelationTypes.True, RelationTypes.False, RelationTypes.Success, RelationTypes.Failure], Forms.GetComponentForm(new TypedNode("iterator")).RelationTypes);
        Assert.Equal([RelationTypes.True, RelationTypes.False, RelationTypes.Failure], Forms.GetComponentForm(new MyFilterNode()).RelationTypes);
        Assert.Empty(Forms.GetComponentForm(new SwitchNamedNode()).RelationTypes!);
        Assert.Equal([RelationTypes.Success, RelationTypes.Failure], Forms.GetComponentForm(new TypedNode("plain")).RelationTypes);

        var ep = Forms.GetComponentForm(new RuleGo.Endpoints.Rest.RestEndpoint());
        Assert.Equal(ComponentKinds.Endpoint, ep.ComponentKind);
        Assert.Empty(ep.RelationTypes!);

        var def = Forms.GetComponentForm(new DefNode());
        Assert.Equal(("overriddenType", "overriddenCategory", 9, 1), (def.Type, def.Category, def.Order, def.Fields!.Count));
        var cd = Forms.GetComponentForm(new CategoryDescNode());
        Assert.Equal(("custom-category", "custom-desc"), (cd.Category, cd.Desc));
    }
}
