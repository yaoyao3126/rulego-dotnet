using System.Globalization;
using System.Security.Cryptography;
namespace RuleGo.Tests.Utils;

/// <summary>Ported from utils/{str,cast,aes,json,pool,maps,cache,schema,js,fs,dsl,lca,el}.</summary>
public class UtilsTests
{
    private sealed class Address { public string Detail { get; set; } = ""; }
    private sealed class User { public string Username { get; set; } = ""; public int Age { get; set; } public Address Address { get; set; } = new(); public List<string>? Hobbies { get; set; } public TimeSpan Timeout { get; set; } }
    private sealed class SquashBase { [JsonName("base_field")] public string BaseField { get; set; } = ""; }
    private sealed class Squashed { [Squash] public SquashBase Base { get; set; } = new(); public string Other { get; set; } = ""; }
    private sealed class ChainInfo { [JsonName("id")] public string ID { get; set; } = ""; public string Name { get; set; } = ""; public bool DebugMode { get; set; } }

    [Fact]
    public void Str_ToString()
    {
        foreach (var o in (object[])[123, 123u, (sbyte)123, (byte)123, (short)123, (ushort)123, 123L, 123UL]) Assert.Equal("123", Str.ToString(o));
        Assert.Equal("3.14", Str.ToString(3.14f));
        Assert.Equal("3.14", Str.ToString(3.14));
        Assert.Equal("true", Str.ToString(true));
        Assert.Equal("hello", Str.ToString("hello"u8.ToArray()));
        Assert.Equal("", Str.ToString(null));
        Assert.Equal("error", Str.ToString(new RuleGoException("error")));
        Assert.Equal("1h0m0s", Str.ToString(TimeSpan.FromHours(1)));
        Assert.Equal("""{"name":"lala"}""", Str.ToString(new Dictionary<string, string> { ["name"] = "lala" }));
        Assert.Contains("NaN", Assert.ThrowsAny<RuleGoException>(() => Str.ToStringOrThrow(new Dict { ["name"] = double.NaN })).Message);
        Assert.Equal("Hello, Alice. You are 18 years old.", Str.SprintfDict("Hello, ${name}. You are ${age} years old.${addr}", new Dictionary<string, string> { ["name"] = "Alice", ["age"] = "18", ["addr"] = "" }));
        Assert.Equal("Hello, Alice and ${unknown}", Str.SprintfDict("Hello, ${name} and ${unknown}", new Dictionary<string, string> { ["name"] = "Alice" }));
    }

    [Fact]
    public void Str_Misc()
    {
        foreach (var o in (object[])[new Dict { ["name"] = "lala", ["age"] = 5 }, new Dictionary<string, string> { ["name"] = "lala" }, """{"name":"lala"}"""]) Assert.Equal("lala", Str.ToStringMap(o)["name"]);
        Assert.Equal((10, 4), (Str.RandomStr(10).Length, Str.RandomStr(4).Length));
        Assert.NotEqual(Str.RandomStr(10), Str.RandomStr(10));
        Assert.True(Str.CheckHasVar("${ddd}") && Str.CheckHasVar("${ ddd }") && !Str.CheckHasVar("${ddd") && !Str.CheckHasVar("ddd"));
        Assert.Equal("name=$1 and age=$2", Str.ConvertDollarPlaceholder("name=? and age=?", "postgres"));
        Assert.Equal("name=?", Str.ConvertDollarPlaceholder("name=?", "mysql"));
        Assert.Equal(["", "hello", "hELLO"], new[] { "", "Hello", "HELLO" }.Select(Str.ToLowerFirst));
        Assert.Equal(["hello_lala", "hello", "helloage"], new[] { "${hello_lala}", "hello}", "${hello} ${age}" }.Select(Str.RemoveBraces));
        Assert.Equal(["name", "age"], Str.ParseVarsWithBraces("vars", "a ${vars.name} ${vars.age} ${vars.name}"));
        Assert.Empty(Str.ParseVarsWithBraces("vars", "vars.name"));
        Assert.Equal(["name", "age"], Str.ParseVars("msg", "msg.name and msg.age and msg.name"));
        // Go TestToStringMapString: object-keyed maps and nested values; a plain object gives an empty map.
        foreach (var o in (object[])[new Dict { ["name"] = "lala", ["age"] = 5, ["user"] = new User() }, new Dictionary<object, string> { ["name"] = "lala" }, new Dictionary<object, object> { ["name"] = "lala" }])
            Assert.Equal("lala", Str.ToStringMap(o)["name"]);
        Assert.Empty(Str.ToStringMap(new User()));
        Assert.Equal(["name", "age"], Str.ParseVars("vars", "a ${vars.name} and ${vars.age} and ${vars.name}"));
        Assert.Equal(["name", "age"], Str.ParseVarsWithBraces("msg", "a ${msg.name} ${msg.age} ${msg.name}"));
        Assert.Equal("${x}", Str.SprintfDict("${x}", null)); // Go TestSprintfDictMissingKeys
    }

    [Fact]
    public void Cast_All()
    {
        foreach (var o in (object[])[123, (sbyte)123, (short)123, 123L, 123u, (byte)123, (ushort)123, 123UL, "123"])
        {
            Assert.Equal((123, 123L, 123.0), (Cast.ToInt(o), Cast.ToInt64(o), Cast.ToFloat64(o)));
            Assert.Equal("123", Cast.ToString(o));
        }
        Assert.Equal((1, 1L), (Cast.ToInt(1.1), Cast.ToInt64(1.1f)));
        foreach (var bad in (object[])["abc", new List<object?> { 1 }]) Assert.True(!Cast.TryToInt64(bad, out _) && !Cast.TryToFloat64(bad, out _) && !Cast.TryToBool(bad, out _) && !Cast.TryToDuration(bad, out _));
        Assert.False(Cast.TryToFloat64(TimeSpan.FromSeconds(1), out _));
        foreach (var t in (object[])[true, 1, 1.0, "true", "1"]) Assert.True(Cast.ToBool(t));
        foreach (var f in (object[])[false, 0, 0.0, "false", "0"]) Assert.True(Cast.TryToBool(f, out var b) && !b && !Cast.ToBool(f));
        // Like Go's ToBoolE, a value that is not a bool converts to false as well as failing.
        Assert.True(!Cast.TryToBool(new List<object?>(), out var none) && !none && !Cast.ToBool(new List<object?>()));
        Assert.True(Cast.TryToDuration("1s", out var d) && d == TimeSpan.FromSeconds(1));
        Assert.True(Cast.TryToDuration(1000, out d) && d == TimeSpan.FromMicroseconds(1));
        Assert.False(Cast.TryToDuration(1.5, out _));
        // Go TestToDurationE: a duration passes through; every integer width is nanoseconds.
        Assert.True(Cast.TryToDuration(TimeSpan.FromSeconds(1), out d) && d == TimeSpan.FromSeconds(1));
        foreach (var o in (object[])[(sbyte)100, (byte)100, (short)100, (ushort)100, 100, 100u, 100L, 100UL])
            Assert.True(Cast.TryToDuration(o, out d) && d == TimeSpan.FromTicks(1));
        Assert.False(Cast.TryToDuration("abc", out _));
        // Go TestToFloat64 float32 case and TestToString.
        Assert.Equal((double)3.14f, Cast.ToFloat64(3.14f));
        Assert.Equal(3.14, Cast.ToFloat64("3.14"));
        Assert.Equal(("", "test", "true", "false"), (Cast.ToString(null), Cast.ToString("test"), Cast.ToString(true), Cast.ToString(false)));
        Assert.Equal(("3.14", "3.14"), (Cast.ToString(3.14), Cast.ToString(3.14f)));
        Assert.Equal(("test", "test error"), (Cast.ToString("test"u8.ToArray()), Cast.ToString(new InvalidOperationException("test error"))));
        Assert.Equal("1h0m0s", Cast.ToString(TimeSpan.FromHours(1)));
        Assert.Equal("""{"a":1}""", Cast.ToString(new Dictionary<string, int> { ["a"] = 1 }));
        Assert.Equal("""{"k":"v"}""", Cast.ToString(new Dictionary<object, object> { ["k"] = "v" }));
    }

    [Fact]
    public void Aes_RoundTripsAndRejectsTampering()
    {
        foreach (var key in (string[])["secret", "thisisareallylongkeythatwillbetruncatedbygenerateKeyfunction", "exactlythirtytwobyteslongkey1234"])
            foreach (var text in (string[])["Hello, World!", "", "1234567890123456"]) Assert.Equal(text, AesUtil.Decrypt(AesUtil.Encrypt(text, key), key));
        foreach (var bad in (string[])["not a hex string", "0011223344556677", "00112233445566778899aabbccddeeff", "00112233445566778899aabbccddeeff0011"]) Assert.ThrowsAny<Exception>(() => AesUtil.Decrypt(bad, "secret"));
        Assert.ThrowsAny<Exception>(() => AesUtil.Decrypt(AesUtil.Encrypt("secret data", "secret"), "wrong-key"));
        // Go TestGenerateKey: short keys are padded with '0' to 32 bytes, long keys truncated, so the expanded forms are equivalent.
        Assert.Equal("x", AesUtil.Decrypt(AesUtil.Encrypt("x", "short"), "short000000000000000000000000000"));
        Assert.Equal("x", AesUtil.Decrypt(AesUtil.Encrypt("x", "thisisalongerkeythanthirtytwobytes"), "thisisalongerkeythanthirtytwobyt"));
        Assert.Equal("x", AesUtil.Decrypt(AesUtil.Encrypt("x", "exactlythirtytwobyteslongkey1234"), "exactlythirtytwobyteslongkey1234"));
        string Raw(byte[] padded)
        {
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = Encoding.ASCII.GetBytes("secret".PadRight(32, '0'));
            return Convert.ToHexStringLower([.. new byte[16], .. aes.EncryptCbc(padded, new byte[16], PaddingMode.None)]);
        }
        var p = new byte[32];
        p[31] = 17;
        Assert.ThrowsAny<Exception>(() => AesUtil.Decrypt(Raw(p), "secret"));
        Array.Fill(p, (byte)0xAA);
        (p[31], p[30]) = (2, 1);
        Assert.ThrowsAny<Exception>(() => AesUtil.Decrypt(Raw(p), "secret"));
        Assert.ThrowsAny<Exception>(() => AesUtil.Decrypt(Raw(new byte[32]), "secret"));
    }

    [Fact]
    public void Json_DoesNotEscapeHtml_And_RejectsGarbage()
    {
        Assert.Equal("""{"detail":"test & < >"}""", GoJson.Serialize(new Address { Detail = "test & < >" }));
        foreach (var bad in (string[])["""{"a":"b", invalid}""", "", "{", "nul", "[1,]"]) Assert.ThrowsAny<RuleGoException>(() => GoJson.Parse(bad));
        Assert.Null(GoJson.Parse("null"));
        Assert.Equal("{}", GoJson.Serialize(GoJson.Parse("{}")));
    }

    [Fact]
    public async Task WorkerPool_RunsAll_And_Limits()
    {
        var pool = new WorkerPool();
        var n = 0;
        for (var i = 0; i < 10000; i++) pool.Submit(() => { Interlocked.Increment(ref n); return Task.CompletedTask; });
        await T.Until(() => n == 10000);
        await T.Until(() => pool.Running == 0);
        pool.Start();
        pool.Start();
        pool.Stop();
        Assert.ThrowsAny<Exception>(() => pool.Submit(() => Task.CompletedTask));
        // Go TestWorkerPoolSubmitWithoutQuota: no worker can be created, so Submit fails instead of queueing.
        Assert.Equal("no idle workers", Assert.ThrowsAny<RuleGoException>(() => new WorkerPool(0).Submit(() => Task.CompletedTask)).Message);
    }

    /// <summary>Go el TestExecuteTemplate: nested paths resolve, empty values become "", unknown variables stay as written.</summary>
    [Fact]
    public void El_ExecuteTemplate_PathsAndUnknown()
    {
        var dict = new Dict
        {
            ["name"] = "Alice", ["age"] = "18",
            ["info"] = new Dict { ["job"] = new Dict { ["title"] = "Engineer" }, ["location"] = new Dict { ["city"] = "GZ", ["addr"] = "" } },
        };
        Assert.Equal("Hello, Alice. You are 18 years old. I am an Engineer from GZ . ${unknown}",
            Template.Replace("Hello, ${name}. You are ${age} years old. I am an ${info.job.title} from ${info.location.city} ${info.location.addr}. ${unknown}", dict));
        Assert.Equal("Hello, Alice.", Template.Replace("Hello, Alice.", dict));
    }

    [Fact]
    public void Maps_Decode()
    {
        var u = new User { Hobbies = ["a", "b"] };
        Maps.Decode(new Dict { ["userName"] = "lala", ["Age"] = 5.0, ["Address"] = new Dict { ["detail"] = "test" }, ["Hobbies"] = new List<object?> { "c" }, ["Timeout"] = "5s" }, u);
        Assert.Equal(("lala", 5, "test", "c", TimeSpan.FromSeconds(5)), (u.Username, u.Age, u.Address.Detail, u.Hobbies!.Single(), u.Timeout));
        Assert.ThrowsAny<RuleGoException>(() => Maps.Decode(new Dict { ["Timeout"] = "5invalid" }, new User()));
        Assert.ThrowsAny<RuleGoException>(() => Maps.Decode("not a map", new User()));
        Maps.Decode(null, u);
        var w = new Squashed();
        Maps.Decode(new Dict { ["base_field"] = "b", ["other"] = "o" }, w);
        Assert.Equal(("b", "o"), (w.Base.BaseField, w.Other));
        // Go TestMap2StructWithoutJsonTag / WithJsonTag: exact and case-insensitive names; a JSON name wins.
        var n1 = new NoTag();
        Maps.Decode(new Dict { ["SimpleField"] = "value1", ["CamelCase"] = "value2" }, n1);
        var n2 = new NoTag();
        Maps.Decode(new Dict { ["simpleField"] = "value1", ["camelcase"] = "value2", ["my_field"] = "value3" }, n2);
        Assert.Equal(("value1", "value2", "value1", "value2", "value3"), (n1.SimpleField, n1.CamelCase, n2.SimpleField, n2.CamelCase, n2.MyField));
    }

    private sealed class NoTag { public string SimpleField { get; set; } = ""; public string CamelCase { get; set; } = ""; [JsonName("my_field")] public string MyField { get; set; } = ""; }

    [Fact]
    public void Maps_Get()
    {
        var v = new Dict { ["name"] = "Alice", ["age"] = 25, ["address"] = new Dict { ["city"] = "Beijing", ["detail"] = null }, ["friends"] = new List<object?> { "Bob" } };
        Assert.Equal("Alice", Maps.Get(v, "name"));
        Assert.Equal("Beijing", Maps.Get(v, "address.city"));
        foreach (var p in (string[])["address.detail", "address.detail.x", "hobbies", "address.zipcode", "", "..."]) Assert.Null(Maps.Get(v, p));
        Assert.Null(Maps.Get("not a map", "f"));
        var global = new Dictionary<string, string> { ["root_dir"] = "/w", ["llm.providers.default.name"] = "openai" };
        var env = new Dict { ["global"] = global };
        Assert.Equal("/w", Maps.Get(env, "global.root_dir"));
        Assert.Equal("openai", Maps.Get(env, "global.llm.providers.default.name"));
        Assert.Null(Maps.Get(env, "global.llm.providers.default.nope"));
        Assert.Equal("openai", Maps.Get(global, "llm.providers.default.name"));
        var info = new ChainInfo { ID = "c1", Name = "Test", DebugMode = true };
        foreach (var k in (string[])["id", "ID"]) Assert.Equal("c1", Maps.Get(info, k));
        Assert.Equal(true, Maps.Get(new Dict { ["ruleChain"] = info }, "ruleChain.debugMode"));
        Assert.Equal("Test", Maps.Get(info, "NAME"));
        Assert.Null(Maps.Get(info, "nonexistent"));
        // Go TestGet / TestGetWithStruct: non-string keys, nested objects, null objects.
        Assert.Null(Maps.Get(new Dictionary<int, string> { [1] = "x" }, "1"));
        var user = new User { Username = "testuser", Age = 30, Address = new Address { Detail = "Beijing" } };
        Assert.Equal(("testuser", 30, "Beijing"), (Maps.Get(user, "Username"), Maps.Get(user, "Age"), ((Address)Maps.Get(user, "Address")!).Detail));
        Assert.Equal("Beijing", Maps.Get(user, "Address.Detail"));
        Assert.Null(Maps.Get((User?)null, "id"));
        Assert.Equal(["Bob"], (List<object?>)Maps.Get(v, "friends")!);
    }

    [Fact]
    public async Task Cache_TtlPrefixGcLruNamespace()
    {
        using var c = new MemoryCache(TimeSpan.FromMilliseconds(50));
        c.Set("k", "v");
        Assert.False(c.GcRunning);
        c.Set("e", "v", "100ms");
        Assert.True(c.GcRunning && c.Has("e"));
        await T.Until(() => !c.Has("e") && !c.GcRunning && c.Count == 1);
        Assert.Same(Errors.CacheMiss, Record.Exception(() => c.Get("e")));
        c.Set("e2", "v", "10s");
        Assert.True(c.GcRunning);
        c.StopGc();
        Assert.False(c.GcRunning);
        Assert.ThrowsAny<RuleGoException>(() => c.Set("bad", "v", "invalid"));
        Assert.False(c.Has("bad"));
        foreach (var k in (string[])["p_1", "p_2", "o"]) c.Set(k, k, "1m");
        Assert.Equal(["p_1", "p_2"], c.GetByPrefix("p_").Keys.Order());
        c.DeleteByPrefix("p_");
        Assert.True(!c.Has("p_1") && c.Has("o"));
        c.Delete("o");
        Assert.False(c.Has("o"));

        using var lru = new MemoryCache(TimeSpan.FromMinutes(1), 3);
        for (var i = 0; i < 3; i++) lru.Set("k" + i, i);
        lru.Get("k0");
        lru.Set("k3", 3);
        Assert.True(lru.Has("k0") && !lru.Has("k1") && lru.Count == 3);

        var ns = new NamespaceCache(c, "test:");
        ns.Set("a", 1, "1m");
        Assert.Equal((1, 1), ((int)ns.Get("a")!, (int)c.Get("test:a")!));
        ns.Set("sub:b", 2);
        Assert.Equal(["a", "sub:b"], ns.GetByPrefix("").Keys.Order());
        ns.DeleteByPrefix("sub:");
        Assert.True(ns.Has("a") && !ns.Has("sub:b"));
        ns.DeleteByPrefix("");
        Assert.True(!ns.Has("a") && c.Has("k"));

        // Go TestStartGCBranches: a non-expiring entry starts no GC; further expiring entries reuse the running one.
        using var gc = new MemoryCache(TimeSpan.FromMinutes(1));
        gc.Set("k", "v", "0");
        Assert.False(gc.GcRunning);
        gc.Set("k", "v", "10m");
        gc.Set("k2", "v", "10m");
        Assert.True(gc.GcRunning);
        gc.StopGc();
        Assert.False(gc.GcRunning);
        gc.Set("k3", "v", "10m");
        Assert.True(gc.GcRunning);
        // Go TestNamespaceCacheNilSafety: no backing cache means "cache not initialized", reads are empty.
        var none = new NamespaceCache(null, "ns:");
        Assert.Same(Errors.CacheNotInitialized, Record.Exception(() => none.Set("k", "v", "1m")));
        Assert.Same(Errors.CacheNotInitialized, Record.Exception(() => none.Get("k")));
        Assert.Same(Errors.CacheNotInitialized, Record.Exception(() => none.Delete("k")));
        Assert.Same(Errors.CacheNotInitialized, Record.Exception(() => none.DeleteByPrefix("k")));
        Assert.False(none.Has("k"));
        Assert.Empty(none.GetByPrefix(""));
        // Nested prefixes keep the part after the namespace.
        var nested = new NamespaceCache(c, "prefix:");
        nested.Set("sub1", "value1");
        nested.Set("sub2", "value2");
        Assert.Equal(["sub1", "sub2"], nested.GetByPrefix("sub").Keys.Order());
        Assert.Equal("value1", c.Get("prefix:sub1"));
    }

    [Theory]
    [InlineData("hello", "string", null)]
    [InlineData(123.0, "integer", null)]
    [InlineData(true, "boolean", null)]
    [InlineData("123", "integer", "expected integer, got string")]
    [InlineData("true", "boolean", "expected boolean, got string")]
    [InlineData(null, "custom", "unsupported type: custom")]
    public void Schema_Types(object? value, string type, string? error)
    {
        var e = Record.Exception(() => JsonSchema.ValidateType(value, type));
        Assert.Equal(error, e?.Message);
    }

    [Fact]
    public void Schema_Validate()
    {
        var s = new JsonSchema { Type = "object", Required = ["name", "age"], Properties = new() { ["name"] = new() { Type = "string" }, ["age"] = new() { Type = "integer" }, ["address"] = new() { Type = "object", Required = ["street"] } } };
        Assert.True(s.IsRequired("age") && !s.IsRequired("email") && !new JsonSchema().IsRequired("x"));
        s.Validate(new Dict { ["name"] = "J", ["age"] = 30.0, ["address"] = new Dict { ["city"] = "x" } });
        Assert.Equal("missing required field: age", Assert.ThrowsAny<RuleGoException>(() => s.Validate(new Dict { ["name"] = "J" })).Message);
        Assert.Equal("field age: expected integer, got string", Assert.ThrowsAny<RuleGoException>(() => s.Validate(new Dict { ["name"] = "J", ["age"] = "30" })).Message);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Scripts call it on the registered instance.")]
    private sealed class Tool { public string Query(string id) => "result:" + id; }

    [Fact]
    public async Task Js_UdfsGlobalsTimeoutAndIsolation()
    {
        var config = T.Config(c => c.ScriptMaxExecutionTime = TimeSpan.FromMilliseconds(400));
        config.Properties["name"] = "lala";
        config.RegisterUdf("add", (Func<int, int, int>)((a, b) => a + b));
        config.RegisterUdf("handleMsg", (Func<Dict, Dict, string, Dict>)((m, _, _) => { m["returnFromGo"] = "returnFromGo"; return m; }));
        config.RegisterUdf("isNumberScript", "function isNumber(value){ return typeof value === 'number'; }");
        config.RegisterUdf("utils", new Script(ScriptTypes.Js, "var u={pad:function(s){return ('00'+s).slice(-2)}};"));
        config.RegisterUdf("add2", new Script(ScriptTypes.Js, (Func<int, int, int>)((a, b) => a + b)));
        config.RegisterUdf("timeoutFunc", new Script(ScriptTypes.Js, "function timeoutFunc(v){ var s=Date.now(); while (Date.now() < s + 5000); }"));
        config.RegisterUdf("tool", new Tool());
        config.RegisterUdf("tool2", new Script(ScriptTypes.All, new Tool()));
        var js = new JsEngine(config, """
            function Filter(msg) { function result(){ return 'aa' } return msg==result() }
            function Transform() { return {n:isNumber(5), add:add2(5,3), pad:u.pad(7)} }
            function GetValue() { return global.name }
            function Sum() { return add(1,5) }
            function Handle(msg, md, t) { return handleMsg(msg, md, t) }
            function S1() { return tool.Query('user01') }
            function S2() { return tool2.Query('user02') }
            function Leak() { if (typeof leaked === 'undefined') { leaked = 1; return 'fresh' } return 'dirty' }
            """, new Dict { ["username"] = "lala" });
        object? X(string f, params object?[] a) => js.Execute(null, f, a);
        Assert.Equal(false, X("Filter", "bb"));
        Assert.Equal(true, X("Filter", "aa"));
        Assert.Equal("""{"add":8,"n":true,"pad":"07"}""", GoJson.Serialize(new Dict(((Dict)X("Transform")!).OrderBy(p => p.Key))));
        Assert.Equal("lala", X("GetValue"));
        Assert.Equal("6", Str.ToString(X("Sum")));
        Assert.Equal("returnFromGo", ((Dict)X("Handle", new Dict(), new Dict(), "t")!)["returnFromGo"]);
        Assert.StartsWith("execution timeout", Assert.ThrowsAny<RuleGoException>(() => X("timeoutFunc", 1)).Message);
        Assert.ThrowsAny<RuleGoException>(() => X("undefinedFunction"));
        Assert.Equal(("result:user01", "result:user02"), (X("S1"), X("S2")));
        for (var i = 0; i < 10; i++) Assert.Equal((i * 2 + 1).ToString(CultureInfo.InvariantCulture), Str.ToString(X("add2", i, i + 1)));
        var all = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => Str.ToString(X("add2", i, 1)))));
        Assert.Equal(Enumerable.Range(1, 200).Select(i => i.ToString(CultureInfo.InvariantCulture)), all);
    }

    /// <summary>What a registered function does to its arguments shows in the script, as recorded from Go's engine.</summary>
    [Theory]
    [InlineData("edit(msg); return JSON.stringify(msg)", """{"n":5,"in":{"x":"deep","kept":true},"l":["first",2],"new":1}""")]
    [InlineData("var held = msg.in; edit(msg); return held.x", "deep")]
    [InlineData("edit(msg); return msg.untouched === undefined && 'gone' in msg", "false")]
    [InlineData("meta(md); return md.k + md.other", "changedv2")]
    [InlineData("list(msg.l); return JSON.stringify(msg.l)", """["set",2]""")]
    [InlineData("rest(1, msg); return msg.rest", "true")]
    [InlineData("try { fails(msg) } catch (e) { return e.message + msg.before }", "no1")]
    [InlineData("var b = bytes(msg.b); return msg.b[0]", "9")]
    // Not in Go: a .NET list can also grow and shrink in place, and a loosely typed copy must not rewrite what it did not change.
    [InlineData("grow(msg.l); return JSON.stringify(msg.l)", "[1,2,3]")]
    [InlineData("clear(msg.l); return msg.l.length", "0")]
    [InlineData("texts({ n: 1, s: 'a' }); var o = { n: 1, s: 'a' }; texts(o); return JSON.stringify(o)", """{"n":1,"s":"b"}""")]
    public void Js_FunctionChangesReachTheScript(string body, string want)
    {
        var config = T.Config();
        config.RegisterUdf("edit", (Action<Dict>)(m =>
        {
            (m["new"], m["n"], ((Dict)m["in"]!)["x"], ((List<object?>)m["l"]!)[0]) = (1, 5, "deep", "first");
            m.Remove("gone");
            m.Remove("b");
        }));
        config.RegisterUdf("meta", (Action<Dictionary<string, string>>)(m => m["k"] = "changed"));
        config.RegisterUdf("list", (Action<List<object?>>)(l => l[0] = "set"));
        config.RegisterUdf("grow", (Action<List<object?>>)(l => l.Add(3)));
        config.RegisterUdf("clear", (Action<List<object?>>)(l => l.Clear()));
        config.RegisterUdf("rest", (Action<object?[]>)(a => ((Dict)a[1]!)["rest"] = true));
        config.RegisterUdf("fails", (Action<Dict>)(m => { m["before"] = 1; throw new InvalidOperationException("no"); }));
        config.RegisterUdf("bytes", (Action<byte[]>)(b => b[0] = 9));
        config.RegisterUdf("texts", (Action<Dictionary<string, string>>)(m => m["s"] = "b"));
        var msg = new Dict { ["n"] = 1, ["gone"] = 1, ["in"] = new Dict { ["x"] = 1, ["kept"] = true }, ["l"] = new List<object?> { 1, 2 }, ["b"] = new byte[] { 1, 2 } };
        var result = new JsEngine(config, $"function f(msg, md) {{ {body} }}").Execute(null, "f", msg, new Dictionary<string, string> { ["k"] = "v", ["other"] = "v2" });
        Assert.Equal(want, result is bool b ? (b ? "true" : "false") : Str.ToString(result));
        Assert.Equal(1, msg["n"]); // the host's own data stays as it was
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Scripts call it on the registered instance.")]
    private sealed class Shelf
    {
        public Shelf? Inner { get; init; }
        public Action<Dict> Handler { get; } = m => m["new"] = 1;
        public Shelf Make() => new();
        public void Set(Dict m) => m["new"] = 1;
        public void Edit(Dict m)
        {
            (m["new"], m["n"], ((Dict)m["in"]!)["x"], ((List<object?>)m["l"]!)[0]) = (1, 5, "deep", "first");
            m.Remove("gone");
            m.Remove("b");
        }
        public void Any(object o) => ((Dict)o)["new"] = 1;
        public void Meta(Dictionary<string, string> m) => m["k"] = "changed";
        public void First(List<object?> l) => l[0] = "set";
        public void Grow(List<object?> l) => l.Add(3);
        public void Bytes(byte[] b) => b[0] = 9;
        public void Rest(params object?[] a) => ((Dict)a[^1]!)["rest"] = true;
        public int Count(params object?[] a) => a.Length;
        public void Fails(Dict m) { m["before"] = 1; throw new InvalidOperationException("no"); }
        public string Kind(Dict m) => "map" + m.Count;
        public string Kind(string s) => "text" + s;
        public string Text(string s) => s;
        public string Name(User u) => u.Username + u.Age;
        public int Run(Func<int, int> f) => f(1);
        public object? Raw(Func<Jint.Native.JsValue, Jint.Native.JsValue[], Jint.Native.JsValue> f) => f(Jint.Native.JsValue.Undefined, []);
        public object Echo(object f) => f;
    }

    /// <summary>The same holds for the methods of a registered object, and for whatever a script reaches through one. All but Grow as in Go.</summary>
    [Theory]
    [InlineData("shelf.Set(msg); return msg.new", "1")]
    [InlineData("shelf.set(msg); return msg.new", "1")]
    [InlineData("shelf.Edit(msg); return JSON.stringify(msg)", """{"n":5,"in":{"x":"deep","kept":true},"l":["first",2],"new":1}""")]
    [InlineData("var held = msg.in; shelf.Edit(msg); return held.x", "deep")]
    [InlineData("shelf.Any(msg); return msg.new", "1")]
    [InlineData("shelf.Meta(md); return md.k + md.other", "changedv2")]
    [InlineData("shelf.First(msg.l); return JSON.stringify(msg.l)", """["set",2]""")]
    [InlineData("shelf.Grow(msg.l); return JSON.stringify(msg.l)", "[1,2,3]")]
    [InlineData("shelf.Bytes(msg.b); return msg.b[0]", "9")]
    [InlineData("shelf.Rest(1, msg); return msg.rest", "true")]
    [InlineData("shelf.Inner.Set(msg); return msg.new", "1")]
    [InlineData("shelf.Make().Set(msg); return msg.new", "1")]
    [InlineData("shelf.Handler(msg); return msg.new", "1")]
    [InlineData("fns.set(msg); return msg.new", "1")]
    [InlineData("var f = shelf.Set; f(msg); return msg.new", "1")]
    [InlineData("try { shelf.Fails(msg) } catch (e) { return e.message + msg.before }", "no1")]
    // A map picks the overload for a map. Text, objects, params and functions arrive as usual, and the object shows no extra keys.
    [InlineData("return shelf.Kind(msg) + shelf.Kind('s') + shelf.Text('t') + shelf.Name({ Username: 'a', Age: 3 })", "map5textsta3")]
    [InlineData("return shelf.Count([1, 2]) + ',' + shelf.Count(1, msg) + ',' + shelf.Count()", "2,2,0")]
    [InlineData("return shelf.Run(function (x) { return x + 1 })", "2")]
    [InlineData("return Object.keys(shelf).join() + (shelf.Set === shelf.Set) + ('Set' in shelf)", "Inner,Handlertruetrue")]
    public void Js_MethodChangesReachTheScript(string body, string want)
    {
        var config = T.Config();
        config.RegisterUdf("shelf", new Shelf { Inner = new() });
        config.RegisterUdf("fns", new Dict { ["set"] = (Action<Dict>)(m => m["new"] = 1) });
        var msg = new Dict { ["n"] = 1, ["gone"] = 1, ["in"] = new Dict { ["x"] = 1, ["kept"] = true }, ["l"] = new List<object?> { 1, 2 }, ["b"] = new byte[] { 1, 2 } };
        var result = new JsEngine(config, $"function f(msg, md) {{ {body} }}").Execute(null, "f", msg, new Dictionary<string, string> { ["k"] = "v", ["other"] = "v2" });
        Assert.Equal(want, result is bool b ? (b ? "true" : "false") : Str.ToString(result));
        Assert.Equal(1, msg["n"]); // the host's own data stays as it was
    }

    /// <summary>$ctx is made when a script reads it: one object per call, and none is left for the next call.</summary>
    [Fact]
    public void Js_ContextOfTheCall()
    {
        var js = new JsEngine(T.Config(), """
            function same() { return $ctx === $ctx && $ctx != null }
            function none() { return $ctx == null }
            function assigned() { $ctx = 5; return $ctx }
            """);
        var ctx = new RuleGo.Tests.Golden.MockRuleContext(T.Config(), null);
        Assert.Equal(true, js.Execute(null, "none"));
        Assert.Equal(true, js.Execute(ctx, "same"));
        Assert.Equal(true, js.Execute(null, "none"));
        Assert.Equal(5L, js.Execute(ctx, "assigned"));
        Assert.Equal(true, js.Execute(ctx, "same"));
    }

    [Fact]
    public void Js_ScriptCannotCatchItsOwnTimeoutThroughAMethod()
    {
        var config = T.Config(c => c.ScriptMaxExecutionTime = TimeSpan.FromMilliseconds(200));
        config.RegisterUdf("shelf", new Shelf());
        var js = new JsEngine(config, """
            function slow() { try { shelf.Run(function () { while (true); }) } catch (e) { return 'caught' } }
            function fails() { shelf.Fails({}) }
            function ok() { return 'ok' }
            """);
        Assert.StartsWith("execution timeout", Assert.ThrowsAny<RuleGoException>(() => js.Execute(null, "slow")).Message);
        Assert.StartsWith("Error: no", Assert.ThrowsAny<RuleGoException>(() => js.Execute(null, "fails")).Message);
        Assert.Equal("ok", js.Execute(null, "ok"));
    }

    private static readonly int[] StackSizes = [1536 * 1024, 8192 * 1024]; // .NET's default for a thread on Windows, and on Linux

    /// <summary>Runs the script's f on a thread with each stack, and checks that its engine still works afterwards.</summary>
    private static IEnumerable<string> RunOnStacks(string script, TimeSpan timeout)
    {
        foreach (var size in StackSizes)
        {
            var config = T.Config(c => c.ScriptMaxExecutionTime = timeout);
            config.RegisterUdf("shelf", new Shelf());
            config.RegisterUdf("call", (Func<object, object?>)(f => ((Jint.Native.Function.Function)f).Engine.Invoke((Jint.Native.JsValue)f)));
            var result = "";
            var thread = new Thread(() =>
            {
                var js = new JsEngine(config, script + " function ok() { return 'ok' }");
                try { result = Str.ToString(js.Execute(null, "f")); } catch (RuleGoException e) { result = e.Message; }
                result += "|" + js.Execute(null, "ok");
            }, size);
            thread.Start();
            thread.Join();
            yield return result;
        }
    }

    /// <summary>Go's stack grows until the script times out. Here a script that calls itself without end fails; unguarded, it ends this process.</summary>
    [Theory]
    [InlineData("function a(n) { return n * a(n - 1) } return a(1)")]
    [InlineData("function a() { [1].forEach(a) } a()")]
    [InlineData("function a() { return [2, 1].sort(a) } a()")]
    [InlineData("function a() { try { return a() } finally { } } a()")]
    [InlineData("function a(x = a()) { return x } a()")]
    [InlineData("function A() { new A() } new A()")]
    [InlineData("function* a() { yield* a() } return [...a()]")]
    [InlineData("var o = { get p() { return this.p } }; return o.p")]
    [InlineData("var o = { toJSON: function () { return JSON.stringify(o) } }; return JSON.stringify(o)")]
    [InlineData("var o = {}; for (var i = 0; i < 100000; i++) o = { o: o }; return JSON.stringify(o)")]
    [InlineData("var o = {}; for (var i = 0; i < 100000; i++) o = new Proxy(o, {}); return o.p")]
    // Through the host, where every level takes a method call and a conversion.
    [InlineData("function a() { return shelf.Run(a) } return a()")]
    [InlineData("function a() { return shelf.Run(function () { return a() }) } return a()")]
    [InlineData("function a() { return shelf.Raw(a) } return a()")]
    [InlineData("function a() { return call(a) } return a()")]
    public void Js_EndlessRecursionFailsTheScriptOnly(string body)
    {
        Assert.All(RunOnStacks($"function f() {{ {body} }}", TimeSpan.FromSeconds(20)), r => Assert.Matches(@"^RangeError: Maximum call stack size exceeded.*\|ok$", r));
        Assert.All(RunOnStacks($"function f() {{ try {{ {body} }} catch (e) {{ return e.name }} }}", TimeSpan.FromSeconds(20)), r => Assert.Equal("RangeError|ok", r));
    }

    /// <summary>An error far down in nested calls through the host arrives as it was thrown.</summary>
    [Theory]
    [InlineData("shelf.Fails({})", "Error: no at f (")]
    [InlineData("throw new TypeError('deep')", "TypeError: deep at f (")]
    [InlineData("try { shelf.Fails({}) } catch (e) { return 7 }", "7|ok")]
    [InlineData("while (true);", "execution timeout")]
    [InlineData("return 7", "7|ok")]
    public void Js_ErrorsPassThroughNestedHostCalls(string last, string want)
    {
        foreach (var call in new[] { "shelf.Run(a)", "shelf.Run(function () { return a() })", "shelf.Raw(a)", "call(a)" })
            Assert.All(RunOnStacks($"var n = 0; function a() {{ if (n++ < 100) return {call}; {last} }} function f() {{ return a() }}", last.StartsWith("while") ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(20)),
                r => Assert.StartsWith(want, r.Replace("Error: execution", "execution")));
    }

    [Fact]
    public void Js_RecursionThatEndsStillWorks()
    {
        Assert.All(RunOnStacks("function sum(n) { return n == 0 ? 0 : n + sum(n - 1) } function f() { return sum(500) }", TimeSpan.FromSeconds(20)), r => Assert.Equal("125250|ok", r));
        // A function that goes to the host and back stays the same one.
        Assert.All(RunOnStacks("function f() { var g = function (x) { return x }; return [g === shelf.Echo(g), typeof shelf.Echo(g)].join() }", TimeSpan.FromSeconds(20)), r => Assert.Equal("true,function|ok", r));
    }

    /// <summary>Endless recursion while a script loads is logged like any other error there. A source nested too deeply does not compile.</summary>
    [Fact]
    public void Js_ScriptThatRecursesWhileLoading()
    {
        foreach (var load in new[] { "function a() { return a() } a();", "function a() { [1].forEach(a) } a();", "var a = function () { return shelf.Run(a) }; a();" })
        {
            Assert.All(RunOnStacks($"function f() {{ return 'loaded' }} {load}", TimeSpan.FromSeconds(20)), r => Assert.Equal("loaded|ok", r));
            var config = T.Config();
            config.RegisterUdf("shelf", new Shelf());
            config.RegisterUdf("recursive.js", new Script(ScriptTypes.Js, load));
            Assert.Equal("ok", new JsEngine(config, "function f() { return 'ok' }").Execute(null, "f"));
        }
        foreach (var nested in new[] { new string('(', 100_000) + "1" + new string(')', 100_000), "1" + string.Concat(Enumerable.Repeat("+1", 100_000)) })
            Assert.ThrowsAny<RuleGoException>(() => new JsEngine(T.Config(), $"function f() {{ return {nested} }}"));
    }

    [Fact]
    public void Js_FunctionStoringAMapInItself_FailsTheScriptOnly()
    {
        var config = T.Config();
        config.RegisterUdf("loop", (Action<Dict>)(m => m["self"] = m));
        var js = new JsEngine(config, "function f(msg) { loop(msg) } function ok() { return 'ok' }");
        Assert.StartsWith("RangeError", Assert.ThrowsAny<RuleGoException>(() => js.Execute(null, "f", new Dict())).Message);
        Assert.Equal("ok", js.Execute(null, "ok"));
    }

    /// <summary>Go TestPreCompileJsErrors, TestExecuteNotAFunction, TestExecuteScriptTimeout, TestNewVmUdfVariants,
    /// TestNewVmFromVars, TestExecuteWithRuleContext and TestNewVmScriptRunError.</summary>
    [Fact]
    public void Js_UdfErrors_NotAFunction_Vars_Ctx_TopLevelScript()
    {
        var bad = T.Config();
        bad.RegisterUdf("badScript", "function broken(");
        Assert.ThrowsAny<RuleGoException>(() => new JsEngine(bad, "function Transform(msg){return msg}"));
        var bad2 = T.Config();
        bad2.RegisterUdf("badNamed", new Script(ScriptTypes.Js, "var x = {"));
        Assert.ThrowsAny<RuleGoException>(() => new JsEngine(bad2, "function Transform(msg){return msg}"));

        var plain = new JsEngine(T.Config(), "var notAFunc = 1");
        Assert.ThrowsAny<RuleGoException>(() => plain.Execute(null, "notAFunc", "arg"));
        Assert.ThrowsAny<RuleGoException>(() => plain.Execute(null, "missing", "arg"));

        var loop = new JsEngine(T.Config(c => c.ScriptMaxExecutionTime = TimeSpan.FromMilliseconds(50)), "function Loop(msg){ while(true){} }");
        Assert.ThrowsAny<RuleGoException>(() => loop.Execute(null, "Loop", "x"));

        var variants = T.Config();
        variants.RegisterUdf("ignoredExpr", new Script("Expr", "not js")); // other script types are not loaded into JS
        variants.RegisterUdf("goHelper", new Script(ScriptTypes.Js, (Func<int, int>)(v => v * 2)));
        Assert.Equal("42|ok", new JsEngine(variants, "function TestVariants(msg){ return goHelper(21) + '|' + 'ok' }").Execute(null, "TestVariants", [null]));

        Assert.Equal("from-outer", new JsEngine(T.Config(), "function GetVar(){ return myVar }", new Dict { ["myVar"] = "from-outer" }).Execute(null, "GetVar"));
        var ctx = new RuleGo.Tests.Golden.MockRuleContext(T.Config(), null);
        Assert.Equal(true, new JsEngine(T.Config(), "function Transform(msg){ return $ctx != null }").Execute(ctx, "Transform", [null]));

        // An endless or failing top-level script must not hang construction.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { _ = new JsEngine(T.Config(c => c.ScriptMaxExecutionTime = TimeSpan.FromMilliseconds(30)), "while(true){}"); } catch (RuleGoException) { }
        try { _ = new JsEngine(T.Config(c => c.ScriptMaxExecutionTime = TimeSpan.Zero), "null.foo"); } catch (RuleGoException) { }
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    /// <summary>Compiled scripts are shared between engines by name and source; a failed compile is not remembered.</summary>
    [Fact]
    public void Js_ProgramsAreSharedByNameAndSource()
    {
        var src = $"function inc(n) {{ return n + 1; }} // {Guid.NewGuid()}";
        var first = JsEngine.Prepare(src, "udf1").Program;
        Assert.NotSame(first, JsEngine.Prepare(src + " ", "udf1").Program);
        Assert.NotSame(first, JsEngine.Prepare(src, "udf2").Program);
        // Several tries: another test class may fill the cache, and so clear it, between two calls.
        Assert.Contains(Enumerable.Range(0, 5), _ => ReferenceEquals(JsEngine.Prepare(src, "udf1").Program, JsEngine.Prepare(src, "udf1").Program));
        for (var i = 0; i < 2; i++) Assert.ThrowsAny<RuleGoException>(() => JsEngine.Prepare("function ( {", "udf1"));

        // Engines sharing a program keep their own state.
        const string counter = "var n = 0; function Next() { return ++n; }";
        var (a, b) = (new JsEngine(T.Config(), counter), new JsEngine(T.Config(), counter));
        Assert.Equal((1L, 2L, 1L), ((long)a.Execute(null, "Next")!, (long)a.Execute(null, "Next")!, (long)b.Execute(null, "Next")!));

        // A full cache starts over; nothing that was compiled stops working.
        for (var i = 0; i < 1100; i++) JsEngine.Prepare($"var x = {i};", "filler");
        Assert.Equal(3L, a.Execute(null, "Next"));
        Assert.Equal(1L, new JsEngine(T.Config(), counter).Execute(null, "Next"));
    }

    [Fact]
    public void Js_SyntaxErrorFailsAtConstruction() => Assert.ThrowsAny<RuleGoException>(() => new JsEngine(T.Config(), "function ( {"));

    [Fact]
    public void Fs_SaveLoadAppendGlob()
    {
        var dir = Directory.CreateTempSubdirectory("rulego-fs").FullName;
        Fs.Save($"{dir}/a/b/x.json", "1"u8.ToArray());
        Fs.Append($"{dir}/a/b/x.json", "2"u8.ToArray());
        Fs.Save($"{dir}/a/y.json", []);
        Fs.Save($"{dir}/a/z.txt", []);
        Assert.Equal("12", Encoding.UTF8.GetString(Fs.Load($"{dir}/a/b/x.json")!));
        Assert.Null(Fs.Load($"{dir}/nope"));
        Assert.True(Fs.Exists(dir) && !Fs.Exists(dir + "/nope"));
        Assert.Equal(2, Fs.GetFilePaths($"{dir}/*.json").Count);
        Assert.Single(Fs.GetFilePaths($"{dir}/*.json", "y.json"));
        Directory.Delete(dir, true);

        // Go TestSaveAndLoadFile / TestIsExist / TestLocalFileStorageGetFilePaths / TestPackageLevelDelegates on Go's file tree.
        dir = Directory.CreateTempSubdirectory("rulego-fs").FullName;
        try
        {
            foreach (var f in (string[])["a.json", "b.json", "c.txt", "skip.log", "sub/d.json", "excluded/e.json"]) Fs.Save(Path.Combine(dir, f), Encoding.UTF8.GetBytes(f));
            Assert.Equal("sub/d.json", Encoding.UTF8.GetString(Fs.Load(Path.Combine(dir, "sub", "d.json"))!));
            Assert.False(Fs.Exists(Path.Combine(dir, "nonexistentdir")));
            var all = Fs.GetFilePaths(Path.Combine(dir, "*.json"));
            all.Sort(StringComparer.Ordinal);
            Assert.Equal(4, all.Count); // the file name pattern matches at every depth
            Assert.Equal((Path.Combine(dir, "a.json"), Path.Combine(dir, "b.json")), (all[0], all[1]));
            Assert.Empty(Fs.GetFilePaths(Path.Combine(dir, "*.txt"), "c.*"));
            var kept = Fs.GetFilePaths(Path.Combine(dir, "*.json"), "excluded");
            Assert.Equal(3, kept.Count);
            Assert.DoesNotContain(kept, x => x.StartsWith(Path.Combine(dir, "excluded"), StringComparison.Ordinal));
            Assert.ThrowsAny<RuleGoException>(() => Fs.GetFilePaths(Path.Combine(dir, "missing", "*.json")));
            var nested = Path.Combine(dir, "pkg", "dir");
            Fs.CreateDirs(nested);
            Assert.True(Fs.Exists(nested));
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class JsonUser
    {
        [JsonName("Username")] public string Username { get; set; } = "";
        [JsonName("Age")] public int Age { get; set; }
        [JsonName("Address")] public JsonAddress Address { get; set; } = new();
    }
    private sealed class JsonAddress { [JsonName("Detail")] public string Detail { get; set; } = ""; }

    /// <summary>Go utils/json: Marshal keeps HTML characters, Unmarshal rejects bad input, Format indents with two spaces.</summary>
    [Fact]
    public void Json_Marshal_Unmarshal_Format()
    {
        var user = new JsonUser { Username = "test & < >", Age = 30, Address = new() { Detail = "Some Street" } };
        Assert.Equal("""{"Username":"test & < >","Age":30,"Address":{"Detail":"Some Street"}}""", GoJson.Serialize(user));
        var back = (Dict)GoJson.Parse(GoJson.Serialize(user))!;
        Assert.Equal("test & < >", back["Username"]);
        foreach (var bad in (string[])["""{"Username":"test", invalid}""", ""]) Assert.ThrowsAny<RuleGoException>(() => GoJson.Parse(bad));
        Assert.Equal("{\n  \"Username\": \"test\"\n}", GoJson.Serialize(GoJson.Parse("""{"Username":"test"}"""), indent: true));
        Assert.Equal(("{}", "null"), (GoJson.Serialize(GoJson.Parse("{}"), indent: true), GoJson.Serialize(GoJson.Parse("null"), indent: true)));
    }

    [Fact]
    public void Fs_LocalFileStorage()
    {
        var s = new LocalFileStorage();
        Assert.Equal("default", s.Name);
        var dir = Directory.CreateTempSubdirectory("rulego-fs").FullName;
        try
        {
            var p = Path.Combine(dir, "x", "y", "f.txt");
            s.Save(p, "data"u8.ToArray());
            Assert.Equal("data", Encoding.UTF8.GetString(s.Get(p)));
            // A file in the way of a directory makes saving fail.
            var blocker = Path.Combine(dir, "blocker");
            File.WriteAllText(blocker, "f");
            Assert.ThrowsAny<IOException>(() => s.Save(Path.Combine(blocker, "nested", "f.txt"), "d"u8.ToArray()));
            Assert.ThrowsAny<IOException>(() => s.SaveAppend(Path.Combine(blocker, "nested", "f.txt"), "d"u8.ToArray()));
            p = Path.Combine(dir, "append", "log.txt");
            s.SaveAppend(p, "a"u8.ToArray());
            s.SaveAppend(p, "b"u8.ToArray());
            Assert.Equal("ab", Encoding.UTF8.GetString(s.Get(p)));
            p = Path.Combine(dir, "del.txt");
            s.Save(p, "x"u8.ToArray());
            s.Delete(p);
            Assert.False(s.IsExist(p));
            Assert.ThrowsAny<IOException>(() => s.Delete(p)); // like os.Remove, a missing path is an error
            p = Path.Combine(dir, "d1", "d2");
            s.CreateDirs(p);
            Assert.True(s.IsExist(p));
            s.CreateDirs(p); // no-op
            Assert.ThrowsAny<IOException>(() => s.CreateDirs(Path.Combine(blocker, "nested")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(1700000000L, TimeUnit.Second)]
    [InlineData(1700000000000L, TimeUnit.Millisecond)]
    [InlineData(1700000000000000L, TimeUnit.Microsecond)]
    [InlineData(1700000000000000000L, TimeUnit.Nanosecond)]
    [InlineData(1700000000L, TimeUnit.Minute)] // unknown units fall back to seconds
    [InlineData(1700000000L, TimeUnit.Hour)]
    public void Cast_ConvertIntToTime(long ts, TimeUnit unit) => Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), Cast.ConvertIntToTime(ts, unit));

    private sealed class Parents(params (string Child, string[] Parents)[] map) : IParentProvider
    {
        private readonly Dictionary<RuleNodeId, List<RuleNodeId>> _map = map.ToDictionary(m => new RuleNodeId(m.Child), m => m.Parents.Select(p => new RuleNodeId(p)).ToList());
        public IReadOnlyList<RuleNodeId>? GetParentNodeIds(RuleNodeId id) => _map.GetValueOrDefault(id);
    }

    [Theory]
    [InlineData("3", "1<-3", "1")]
    [InlineData("4", "1<-2;1<-3;2,3<-4", "1")]
    [InlineData("7", "13<-4;4<-14;14,13<-7", "13")]
    [InlineData("1", "1<-2", null)]
    [InlineData("J", "A<-B;A<-C;B<-D;B<-E;C<-F;D,E<-H;F<-I;H,I<-J", "A")]
    [InlineData("H", "A<-B;A<-C;B<-D;B<-E;C<-F;D,E<-H;F<-I;H,I<-J", "B")]
    [InlineData("6", "1<-2;1<-3;2<-4;4<-5;5,3<-6", "1")]
    [InlineData("join", "a<-x;b<-y;x,y<-join", null)]
    [InlineData("join", "root<-mid;mid<-leaf;mid,leaf<-join", "mid")]
    public void Lca_Of(string node, string edges, string? expected)
    {
        var lca = new LcaCalculator(new Parents([.. edges.Split(';').Select(e => e.Split("<-")).Select(e => (e[1], e[0].Split(',')))]));
        for (var i = 0; i < 3; i++) Assert.Equal(expected, lca.GetLca(new(node))?.Id);
    }

    /// <summary>Go TestLCACalculator_Cache, _IsAncestor, _Concurrency and TestGetLCAOfNodesCycleFallsBack.</summary>
    [Fact]
    public async Task Lca_Cache_IsAncestor_Concurrency_Cycles()
    {
        var lca = new LcaCalculator(new Parents(("2", ["1"]), ("3", ["1", "2"])));
        Assert.Equal(0, lca.CacheSize);
        Assert.Equal("1", lca.GetLca(new("3"))?.Id);
        Assert.Equal(1, lca.CacheSize);
        Assert.Equal("1", lca.GetLca(new("3"))?.Id); // served from the cache
        lca.ClearCache();
        Assert.Equal(0, lca.CacheSize);
        Assert.True(lca.IsAncestor(new("1"), new("3")));
        Assert.True(lca.IsAncestor(new("2"), new("3")));
        Assert.False(lca.IsAncestor(new("3"), new("1")));
        Assert.False(lca.IsAncestor(new("3"), new("3")));

        // Many readers over one calculator: root-level joins resolve to root, sub-joins to node_1.
        var map = new List<(string, string[])> { ("node_1", ["root"]), ("node_2", ["root"]) };
        for (var i = 0; i < 10; i++) { map.Add(($"a{i}", ["node_1"])); map.Add(($"b{i}", ["node_1"])); map.Add(($"j{i}", [$"a{i}", $"b{i}"])); map.Add(($"r{i}", ["node_1", "node_2"])); }
        var shared = new LcaCalculator(new Parents([.. map]));
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(t => Task.Run(() => Enumerable.Range(0, 10).Select(i => (shared.GetLca(new($"j{i}"))?.Id, shared.GetLca(new($"r{i}"))?.Id)).ToList())));
        Assert.All(results.SelectMany(r => r), r => Assert.Equal(("node_1", "root"), r));

        // In a cycle every common ancestor is an ancestor of another: the result falls back to one of the cycle nodes.
        var cyclic = new LcaCalculator(new Parents(("x", ["y"]), ("y", ["x"]), ("p", ["x"]), ("q", ["y"])));
        Assert.Contains(cyclic.GetLcaOfNodes([new("p"), new("q")])?.Id, (string[])["x", "y"]);
    }

    [Theory]
    [InlineData("A1,A2", "A")]
    [InlineData("A1,B1", "root")]
    [InlineData("A1,C1", "root")]
    [InlineData("B,C1", "B")]
    [InlineData("A1", "A")]
    [InlineData("root", "root")]
    [InlineData("A,X", null)]
    [InlineData("", null)]
    public void Lca_OfNodes(string nodes, string? expected)
    {
        var lca = new LcaCalculator(new Parents(("A", ["root"]), ("B", ["root"]), ("A1", ["A"]), ("A2", ["A"]), ("B1", ["B"]), ("C", ["B"]), ("C1", ["C"]), ("X", ["other"])));
        Assert.Equal(expected, lca.GetLcaOfNodes([.. nodes.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(n => new RuleNodeId(n))])?.Id);
    }

    // ---- recorded from Go ----
    private static readonly List<Dict> El = ((List<object?>)GoJson.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "el.json")))!).ConvertAll(x => (Dict)x!);

    [Fact]
    public void Dsl_ReferencedNodeIds_MatchGo()
    {
        var diffs = El.Where(r => (string)r["kind"]! == "refs").Select(r =>
        {
            var want = ((List<object?>?)r["out"] ?? []).Cast<string>().Order(StringComparer.Ordinal);
            var got = DslUtil.ExtractReferencedNodeIds(r["data"] as Dict).Order(StringComparer.Ordinal);
            return want.SequenceEqual(got) ? null : $"{GoJson.Serialize(r["data"])}\n  go : {string.Join(',', want)}\n  net: {string.Join(',', got)}";
        }).OfType<string>().ToList();
        Assert.True(diffs.Count == 0, string.Join('\n', diffs));
    }

    /// <summary>dsl_test.go helpers used by the engine for cross-node references and init-time variables.</summary>
    [Fact]
    public void Dsl_Helpers()
    {
        var def = GoJson.Deserialize<RuleChain>("""
            {"ruleChain":{"id":"c","configuration":{"vars":{"scaleFactor":"2"}}},"metadata":{"nodes":[
              {"id":"config_node","type":"jsTransform","configuration":{"jsScript":"return {'msg':msg};"}},
              {"id":"dynamic_function_node","type":"jsTransform","configuration":{"jsScript":"var c = config_node.msg.x; return {'msg':msg};"}},
              {"id":"validator_node","type":"jsFilter","configuration":{"jsScript":"return dynamic_function_node.msg.ok;"}},
              {"id":"independent_node","type":"log","configuration":{"jsScript":"return 'x'"}},
              {"id":"f1","type":"flow","configuration":{"targetId":"sub"}}],"connections":[]}}
            """);
        var deps = DslUtil.ParseCrossNodeDependencies(def);
        Assert.Equal(["config_node"], deps["dynamic_function_node"]);
        Assert.Equal(["dynamic_function_node"], deps["validator_node"]);
        Assert.False(deps.ContainsKey("config_node") || deps.ContainsKey("independent_node"));
        Assert.True(DslUtil.IsFlowNode(def, "f1"));
        Assert.False(DslUtil.IsFlowNode(def, "config_node") || DslUtil.IsFlowNode(def, "none") || DslUtil.IsFlowNode(new RuleChain(), "f1"));
        Assert.Equal(["config_node", "dynamic_function_node"], DslUtil.GetReferencedNodeIds(def).Order());
        Assert.True(DslUtil.IsNodeIdDefined(def, "validator_node"));
        Assert.False(DslUtil.IsNodeIdDefined(def, "") || DslUtil.IsNodeIdDefined(def, "node4"));
        Assert.Equal(["n1", "n2", "n3"], DslUtil.ExtractReferencedNodeIds(new Configuration
        {
            ["nested"] = new Dict { ["expr"] = "${n1.msg.field}" },
            ["list"] = new List<object?> { "n2.metadata.x", 42, true },
            ["typed"] = new Configuration { ["expr"] = "n3.data" },
        }).Order());
        var config = T.Config(c => c.Properties.PutValue("k", "v"));
        var env = DslUtil.GetInitNodeEnv(config, def);
        Assert.Equal("v", Assert.IsType<Dictionary<string, string>>(env[Keys.Global])["k"]);
        Assert.Equal("2", Assert.IsType<Dict>(env[Keys.Vars])["scaleFactor"]);
        env = DslUtil.GetInitNodeEnv(T.Config(), new RuleChain());
        Assert.Empty(Assert.IsType<Dictionary<string, string>>(env[Keys.Global]));
        Assert.Null(env[Keys.Vars]);
    }

    /// <summary>js_engine_test.go TestShiftErrorLine: compile errors report lines relative to the user's script.</summary>
    [Fact]
    public void Js_ShiftErrorLine()
    {
        var err = Assert.ThrowsAny<RuleGoException>(() => new JsEngine(T.Config(), "function F() {\nnull.?bad\n}", null));
        Assert.Matches(@"Line \d+:", err.Message);
        var line = int.Parse(System.Text.RegularExpressions.Regex.Match(err.Message, @"Line (\d+):").Groups[1].Value);
        var shifted = JsEngine.ShiftErrorLine(err, -1);
        Assert.Contains($"Line {line - 1}:", shifted.Message);
        Assert.DoesNotContain($"Line {line}:", shifted.Message);
        var plain = new RuleGoException("execution timeout");
        Assert.Same(plain, JsEngine.ShiftErrorLine(plain, -1));
        var first = new RuleGoException("(anonymous): Line 1:5 Unexpected token");
        Assert.Same(first, JsEngine.ShiftErrorLine(first, -1)); // never shifted before line 1
    }

    /// <summary>utils/mqtt client_test.go TestNormalizeConfigKeys: legacy key spellings are accepted, new ones win.</summary>
    [Fact]
    public void Mqtt_NormalizeConfigKeys()
    {
        var c = new Configuration { ["qOS"] = (byte)1, ["clientID"] = "legacy", ["cAFile"] = "/tmp/ca.pem", ["other"] = "keep" };
        MqttConfiguration.NormalizeKeys(c);
        Assert.Equal(((byte)1, "legacy", "/tmp/ca.pem", "keep"), (c["qos"], c["clientId"], c["caFile"], c["other"]));
        c = new Configuration { ["qOS"] = (byte)0, ["qos"] = (byte)2 };
        MqttConfiguration.NormalizeKeys(c);
        Assert.Equal((byte)2, c["qos"]);
    }

    /// <summary>utils/mqtt client_test.go TestNewTLSConfig: certificate files load, bad paths fail before connecting.</summary>
    [Fact]
    public async Task Mqtt_TlsConfig()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var dir = Directory.CreateTempSubdirectory("rulego-mqtls").FullName;
        File.WriteAllText(Path.Combine(dir, "ca.pem"), cert.ExportCertificatePem());
        File.WriteAllText(Path.Combine(dir, "c.pem"), cert.ExportCertificatePem());
        File.WriteAllText(Path.Combine(dir, "k.pem"), rsa.ExportPkcs8PrivateKeyPem());
        MqttConfiguration Cfg(string ca, string crt, string key) => new() { Server = "tls://127.0.0.1:1", CaFile = ca, CertFile = crt, CertKeyFile = key };
        var bad = await Assert.ThrowsAnyAsync<RuleGoException>(() => MqttClientWrapper.ConnectAsync(Cfg(Path.Combine(dir, "none.pem"), "", ""), TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        Assert.Contains("error loading mqtt certificate files", bad.Message);
        bad = await Assert.ThrowsAnyAsync<RuleGoException>(() => MqttClientWrapper.ConnectAsync(Cfg("", Path.Combine(dir, "c.pem"), Path.Combine(dir, "none.pem")), TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        Assert.Contains("error loading mqtt certificate files", bad.Message);
        // Valid files get as far as connecting (and fail there, since nothing listens on port 1).
        var connect = await Assert.ThrowsAnyAsync<Exception>(() => MqttClientWrapper.ConnectAsync(Cfg(Path.Combine(dir, "ca.pem"), Path.Combine(dir, "c.pem"), Path.Combine(dir, "k.pem")), TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        Assert.DoesNotContain("certificate files", connect.Message);
        Assert.Equal(("127.0.0.1", 8883, true), MqttClientWrapper.ParseServer("ssl://127.0.0.1"));
        Assert.Equal(("broker", 1883, false), MqttClientWrapper.ParseServer("broker"));
        Directory.Delete(dir, true);
    }

    /// <summary>ref_node_test.go: static and templated targetId parsing.</summary>
    [Fact]
    public async Task RefNode_TargetIds()
    {
        void Init(string target) => new Components.Common.RefNode().Init(T.Config(), new() { ["targetId"] = target });
        Init("chain01:node01");
        Init("node01");
        Init("${metadata.c}:${metadata.n}");
        Assert.ThrowsAny<RuleGoException>(() => Init("a:b:c"));
        Assert.ThrowsAny<RuleGoException>(() => Init(":node01"));
        Assert.ThrowsAny<RuleGoException>(() => Init("chain01:"));
        T.New("ref_chain_a", T.Chain("ref_chain_a", [T.Js("node_x")], []));
        var e = T.New("ref_main", T.Chain("ref_main", ["""{"id":"r","type":"ref","configuration":{"targetId":"${metadata.c}:${metadata.n}"}}"""], []));
        var r = await T.Run(e, T.Msg("T", "{}", T.Md(("c", "ref_chain_a"), ("n", "node_x"))));
        Assert.Equal(("Success", "node_x"), (r.Relation, r.Msg.GetData()));
        r = await T.Run(e, T.Msg("T", "{}", T.Md(("c", "ref_chain_a"), ("n", ""))));
        Assert.Equal("Failure", r.Relation);
        T.Del("ref_main");
        T.Del("ref_chain_a");
    }

    /// <summary>template_test.go include/fileExists cases, which the recorded replay cannot reuse (the Go run's temp files are gone).</summary>
    [Fact]
    public async Task El_IncludeFileExistsAndRemote()
    {
        var dir = Directory.CreateTempSubdirectory("rulego-incl").FullName;
        var file = Path.Combine(dir, "test.txt");
        File.WriteAllText(file, "Hello, World!");
        Directory.CreateDirectory(Path.Combine(dir, "templates"));
        var sub = Path.Combine(dir, "templates", "t.txt");
        File.WriteAllText(sub, "Template Content");
        Dict env = new() { ["f"] = file, ["s"] = sub, ["name"] = "Test", ["suffix"] = "end" };
        string Run(string t, Func<string, string>? inc = null) => Template.Create(t, inc).ExecuteAsString(env);
        Assert.Equal("Hello, World!", Run("${include(f)}"));
        Assert.Equal("prefix/Hello, World!/suffix", Run("prefix/${include(f)}/suffix"));
        Assert.Equal("Hello, World!: Test", Run("${include(f)}: ${name}"));
        Assert.Equal("Template Content", Run("${include(s)}"));
        Assert.Equal("Hello, World!-end", Run("${include(f) + \"-\" + suffix}"));
        Assert.Equal("HELLO, WORLD!", Run("${upper(include(f))}"));
        Assert.Equal("Hello, World!/Test/Template Content", Run("${include(f)}/${name}/${include(s)}"));
        Assert.Equal("Hello ", Run("Hello ${include(\"nonexistent.md\")}"));
        Assert.Equal("[Content of custom.txt]: Test", Run("${include(\"custom.txt\")}: ${name}", p => $"[Content of {p}]"));
        Assert.Equal("yes", Run("${fileExists(f) ? \"yes\" : \"no\"}"));
        Assert.Equal("yes", Run("${fileExists(\"" + dir.Replace("\\", "\\\\") + "\") ? \"yes\" : \"no\"}"));
        Assert.Equal("no", Run("${fileExists(f + \".missing\") ? \"yes\" : \"no\"}"));

        var port = RuleGo.Tests.Endpoints.Net.Port();
        var hits = 0;
        using var http = new System.Net.HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/");
        http.Start();
        _ = Task.Run(async () =>
        {
            while (http.IsListening)
            {
                System.Net.HttpListenerContext c;
                try { c = await http.GetContextAsync(); } catch { return; }
                Interlocked.Increment(ref hits);
                c.Response.StatusCode = c.Request.Url!.AbsolutePath == "/missing" ? 404 : 200;
                if (c.Response.StatusCode == 200) await c.Response.OutputStream.WriteAsync("REMOTE"u8.ToArray());
                c.Response.Close();
            }
        }, TestContext.Current.CancellationToken);
        var b = $"http://127.0.0.1:{port}";
        env["url"] = b + "/ok";
        Assert.Equal("REMOTE", Run("${include(url)}"));
        Assert.Equal("pre-REMOTE-post", Run("pre-${include(url)}-post"));
        Assert.Equal(1, hits); // cached
        env["url"] = b + "/missing";
        Assert.Equal("", Run("${include(url)}"));
        env["url"] = "http://127.0.0.1:1/unreachable";
        Assert.Equal("", Run("${include(url)}"));
        http.Stop();
        Directory.Delete(dir, true);
        await Task.CompletedTask;
    }

    /// <summary>Go TestNewTemplate, TestNotTemplate(Methods), TestAnyTemplate(Methods), TestExprTemplate_ExecuteFn,
    /// TestMixedTemplate_Execute_NoVars, TestMixedTemplateExecuteFnBranches, TestExprTemplateEdgeBranches.</summary>
    [Fact]
    public void El_TemplateKinds_ExecuteFn_EdgeBranches()
    {
        Assert.IsType<ExprTemplate>(Template.Create("${user.Name}"));
        Assert.IsType<ExprTemplate>(Template.Create("  ${user.Age}  "));
        Assert.IsType<ExprTemplate>(Template.Create("${user.Name + ' - ' + user.Email}"));
        foreach (var mixed in (string[])["${metadata.prefix}_${metadata.suffix}", "Hello ${user.Name}!", "prefix_${id}_suffix", "${user.name}_test"])
            Assert.IsType<MixedTemplate>(Template.Create(mixed));
        Assert.IsType<LiteralTemplate>(Template.Create("static content"));
        Assert.IsType<LiteralTemplate>(Template.Create(""));
        Assert.IsType<AnyTemplate>(Template.Create(123));

        var calls = 0;
        IReadOnlyDictionary<string, object?> Data() { calls++; return new Dict { ["a"] = 1, ["b"] = 2, ["num"] = 7 }; }
        var lit = Template.Create("raw");
        Assert.Equal(("raw", "raw", "raw", false), (lit.Execute(null), lit.ExecuteFn(Data), lit.ExecuteAsString(null), lit.HasVar));
        var any = Template.Create(42);
        Assert.Equal((42, 42, "42", false), (any.Execute(null), any.ExecuteFn(Data), any.ExecuteAsString(null), any.HasVar));
        Assert.Equal(0, calls); // no variables: the data is never built
        Assert.Equal(3L, Convert.ToInt64(new ExprTemplate("${a + b}").ExecuteFn(Data)));
        Assert.Equal(2L, Convert.ToInt64(new ExprTemplate("${1 + 1}").ExecuteFn(null)));
        var mixed2 = new MixedTemplate("n=${num}");
        Assert.Equal(("n=7", "n=7"), (mixed2.ExecuteFn(Data), mixed2.ExecuteFnAsString(Data)));
        Assert.Equal(3, calls);
        var noVars = new MixedTemplate("plain text");
        Assert.False(noVars.HasVar);
        Assert.Equal("plain text", noVars.Execute(null));

        Assert.Equal("pre-${unclosed", new MixedTemplate("pre-${unclosed").Execute(null)); // an unclosed placeholder passes through
        var broken = new MixedTemplate("user/${user..id}");
        Assert.Equal(("", ""), (broken.ExecuteAsString(null), broken.ExecuteFnAsString(null)));
        Assert.Equal(2L, Convert.ToInt64(new ExprTemplate("1+1").Execute(null)));
        Assert.Equal("", new ExprTemplate("unknownFn()").ExecuteAsString(null));
        Assert.Equal("ok", new ExprTemplate("a\\").Execute(new Dict { ["a"] = "ok" })); // a trailing backslash is dropped
    }

    [Fact]
    public void El_MatchGo()
    {
        var diffs = new List<string>();
        foreach (var r in El.Where(r => (string)r["kind"]! != "refs"))
        {
            var tmpl = (string)r["tmpl"]!;
            string got, want = (string)r["err"]! is { Length: > 0 } ? "ERR" : GoJson.Serialize(r["out"]);
            try
            {
                var env = r["data"] as Dict ?? [];
                got = GoJson.Serialize(((string)r["kind"]! == "ExprTemplate" ? new ExprTemplate(tmpl) : (Template)new MixedTemplate(tmpl)).Execute(env));
            }
            catch (RuleGoException) { got = "ERR"; }
            // Files and servers of the Go test run are gone.
            if (got != want && !tmpl.Contains("include") && !tmpl.Contains("fileExists") && !tmpl.Contains("file:")) diffs.Add($"{tmpl} {GoJson.Serialize(r["data"])}\n  go : {want} {r["err"]}\n  net: {got}");
        }
        Assert.True(diffs.Count == 0, $"{diffs.Count}:\n{string.Join('\n', diffs)}");
    }
}

[CollectionDefinition(nameof(GlobalStateTests), DisableParallelization = true)]
public sealed class GlobalStateDefinition;

/// <summary>Tests that replace process-wide state; they run alone so no other test sees the replacement.</summary>
[Collection(nameof(GlobalStateTests))]
public class GlobalStateTests
{
    private sealed class MemStorage : IFileStorage
    {
        public readonly Dictionary<string, byte[]> Files = [];
        public string FailOn = "";
        public string Name => "mem";
        public byte[] Get(string path) => Files.TryGetValue(path, out var d) ? d : throw new FileNotFoundException(path);
        public void Save(string path, byte[] data) { if (path == FailOn) throw new IOException("fail"); Files[path] = data; }
        public void SaveAppend(string path, byte[] data) => Save(path, [.. Files.GetValueOrDefault(path, []), .. data]);
        public void Delete(string path) => Files.Remove(path);
        public List<string> GetFilePaths(string pattern, params string[] excluded) => ["mem://a"];
        public bool IsExist(string path) => Files.ContainsKey(path);
        public void CreateDirs(string path) { }
    }

    [Fact]
    public void Fs_SetGetStorage()
    {
        var orig = Fs.Storage;
        var mem = new MemStorage();
        try
        {
            Fs.Storage = mem;
            Assert.Same(mem, Fs.Storage);
            Fs.Save("k", "v"u8.ToArray());
            Assert.Equal("v"u8.ToArray(), Fs.Load("k"));
            Assert.Null(Fs.Load("missing"));
            Assert.Equal(["mem://a"], Fs.GetFilePaths("any"));
            Fs.CreateDirs("d");
            Assert.True(Fs.Exists("k"));
            Fs.Append("k", "w"u8.ToArray());
            Assert.Equal("vw"u8.ToArray(), mem.Files["k"]);
            mem.FailOn = "bad";
            Assert.ThrowsAny<IOException>(() => Fs.Save("bad", "v"u8.ToArray()));
            Assert.Throws<ArgumentNullException>(() => Fs.Storage = null!);
        }
        finally { Fs.Storage = orig; }
        Assert.Same(LocalFileStorage.Default, Fs.Storage);
    }
}
