namespace RuleGo.Tests.Types;

/// <summary>The rest of api/types/msg_test.go.</summary>
public class MsgMoreTests
{
    [Fact]
    public void Properties()
    {
        var p = new Metadata();
        p.PutValue("k1", "v1");
        p.PutValue("", "ignored");
        Assert.True(p.Has("k1") && !p.Has("missing"));
        Assert.Equal(("v1", ""), (p.GetValue("k1"), p.GetValue("missing")));
        Assert.Equal("v1", Assert.Single(p.Values()).Value);
        Assert.Equal(0, Metadata.From((Metadata?)null).Count);
        var src = new Dictionary<string, string> { ["a"] = "1" };
        var built = Metadata.From(src);
        built.PutValue("b", "2");
        Assert.Single(src);
        Assert.Equal("1", built.Copy().GetValue("a"));
    }

    [Fact]
    public void Metadata_DeleteClearIterationUnique()
    {
        var md = T.Md(("a", "1"), ("b", "2"));
        md.Delete("a");
        md.Delete("missing");
        Assert.Equal((false, 1), (md.Has("a"), md.Count));
        var shared = T.Md(("a", "1"));
        var copied = shared.Copy();
        copied.Delete("a");
        Assert.True(shared.Has("a") && !copied.Has("a"));
        copied.PutValue("b", "2");
        Assert.False(shared.Has("b"));
        Assert.Equal("1", T.Md(("x", "1")).ReadOnlyValues()["x"]);
        // A read-only view is not changed by later writes.
        var live = T.Md(("x", "1"));
        var view = live.ReadOnlyValues();
        live.PutValue("x", "2");
        Assert.Equal(("1", "2"), (view["x"], live.GetValue("x")));
        var seen = 0;
        T.Md(("a", "1"), ("b", "2")).ForEach((_, _) => { seen++; return false; });
        Assert.Equal(1, seen);
        var cleared = T.Md(("a", "1"));
        cleared.Clear();
        Assert.Equal(0, cleared.Count);
    }

    [Fact]
    public void Msg_AccessorsAndEmptyMessage()
    {
        var msg = RuleMsg.New(1000, "T1", DataTypes.Text, null, "d");
        (msg.Id, msg.Ts, msg.Type, msg.DataType) = ("id-1", 2000, "T2", DataTypes.Json);
        Assert.Equal(("id-1", 2000L, "T2", "JSON"), (msg.Id, msg.Ts, msg.Type, msg.DataType));
        var md = new Metadata();
        msg.Metadata = md;
        Assert.Same(md, msg.Metadata);
        msg.Metadata = null!;
        Assert.Equal(0, msg.Metadata.Count);
        var empty = new RuleMsg();
        Assert.Equal("", empty.GetData());
        Assert.Empty(empty.GetBytes());
        Assert.Empty((Dict)empty.GetJsonData()!);
        empty.SetData("s");
        Assert.Equal("s", empty.GetData());
        empty.Data = null;
        empty.SetBytes("b"u8.ToArray());
        Assert.Equal("b", empty.GetData());
        Assert.NotNull(empty.GetSharedData());
        Assert.Equal("data", SharedData.FromText("data").ToString());
    }

    [Fact]
    public void Msg_ApiCompatibility_And_Errors()
    {
        var text = RuleMsg.New(0, "S", DataTypes.Text, new Metadata(), "string data");
        Assert.Equal("string data", text.GetData());
        var bytes = RuleMsg.FromBytes(0, "B", DataTypes.Binary, new Metadata(), "byte data"u8.ToArray());
        Assert.Equal(("byte data", "byte data"), (Encoding.UTF8.GetString(bytes.GetBytes()), bytes.GetData()));
        text.SetBytes("byte data"u8.ToArray());
        Assert.Equal("byte data", Encoding.UTF8.GetString(text.GetBytes()));
        var json = RuleMsg.FromJson("""{"key": "value"}"""u8.ToArray());
        Assert.Equal(("JSON", """{"key": "value"}"""), (json.DataType, json.GetData()));
        Assert.NotEmpty(json.Id);

        Assert.ThrowsAny<RuleGoException>(() => T.Msg("E", "invalid json {").GetJsonData());
        Assert.Empty((Dict)T.Msg("E", "").GetJsonData()!);
        var sd = SharedData.FromText("""{"invalid": json}""", DataTypes.Json);
        Assert.ThrowsAny<RuleGoException>(() => sd.GetJsonData());
        sd.Set("""{"valid": "json"}""");
        Assert.Equal("json", ((Dict)sd.GetJsonData()!)["valid"]);
    }

    [Fact]
    public async Task Copies_AreIsolated_UnderConcurrency()
    {
        var large = string.Concat(Enumerable.Repeat("Large data test ", 1000));
        var md = new Metadata();
        for (var i = 0; i < 50; i++) md.PutValue($"key{i}", $"value{i}");
        var original = RuleMsg.New(0, "MEMORY_TEST", DataTypes.Json, md, large);
        var copies = Enumerable.Range(0, 100).Select(_ => original.Copy()).ToArray();
        Assert.All(copies, c => Assert.Equal((large, 50), (c.GetData(), c.Metadata.Count)));
        for (var i = 0; i < 10; i++) { copies[i].SetData($"modified {i}"); copies[i].Metadata.PutValue("modified", "true"); }
        Assert.Equal(large, original.GetData());
        Assert.False(original.Metadata.Has("modified"));
        for (var i = 10; i < 20; i++) Assert.False(copies[i].Metadata.Has("modified"));

        var msg = RuleMsg.New(0, "C", DataTypes.Json, new Metadata(), "Concurrent Test Data");
        var shared = msg.GetSharedData();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() =>
        {
            var c = shared.Copy();
            var b = c.GetMutableBytes();
            b[0] = (byte)('A' + i);
            c.SetBytes(b);
            return c.Get();
        })));
        Assert.Equal("Concurrent Test Data", msg.GetData());
        for (var i = 0; i < 10; i++) Assert.Equal((char)('A' + i) + "oncurrent Test Data", results[i]);
        var baseJson = RuleMsg.FromJson("""{"temperature": 25.5, "humidity": 60}""");
        await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(() =>
        {
            var c = baseJson.Copy();
            for (var j = 0; j < 5; j++)
            {
                if (i % 6 == 0) { var d = $$"""{"temperature": {{i}}, "humidity": 70}"""; c.SetData(d); Assert.Equal(d, c.GetData()); }
                Assert.IsType<Dict>(c.GetJsonData());
            }
        })));
        Assert.Equal(25.5, ((Dict)baseJson.GetJsonData()!)["temperature"]);
    }

    [Fact]
    public void HopBudget_CountsAndStaysOutOfJson()
    {
        var msg = T.Msg("T", "{}");
        Assert.Equal(0, msg.Hops);
        for (var i = 0; i < 5; i++) Assert.Equal((false, false), msg.BumpHops(5));
        Assert.Equal((true, true), msg.BumpHops(5));
        Assert.Equal((true, false), msg.BumpHops(5));
        Assert.Equal(7, msg.Hops);
        var original = T.Msg("T", "{}");
        for (var i = 0; i < 3; i++) original.BumpHops(100);
        var copy = original.Copy();
        copy.BumpHops(100);
        copy.BumpHops(100);
        Assert.Equal(5, original.Hops);
        Assert.DoesNotContain("hop", GoJson.Serialize(original), StringComparison.OrdinalIgnoreCase);
    }
}
