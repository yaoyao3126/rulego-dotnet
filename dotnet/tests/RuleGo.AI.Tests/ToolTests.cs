using RuleGo.AI.Tools.Builtin;
namespace RuleGo.AI.Tests;

public sealed class ToolTests
{
    private static string Args(object o) => GoJson.Serialize(o);

    [Fact]
    public async Task WriteReadEdit_RoundTrip()
    {
        var dir = T.TempDir();
        var c = WriteToolConfig.Default(); c.WorkDir = dir;
        var write = new WriteTool(c);
        var rc = ReadToolConfig.Default(); rc.WorkDir = dir;
        var read = new ReadTool(rc);
        var ec = EditToolConfig.Default(); ec.WorkDir = dir;
        var edit = new EditTool(ec);
        var ctx = Context.Background;

        var w = await write.InvokeAsync(ctx, Args(new Dict { ["path"] = "a.txt", ["content"] = "one\ntwo\nthree\n", ["mode"] = "create" }));
        Assert.Contains("a.txt", w);
        Assert.Equal("one\ntwo\nthree\n", await File.ReadAllTextAsync(Path.Combine(dir, "a.txt"), T.Ct));
        var again = await write.InvokeAsync(ctx, Args(new Dict { ["path"] = "a.txt", ["content"] = "x", ["mode"] = "create" }));
        Assert.Contains("exist", again, StringComparison.OrdinalIgnoreCase);

        var r = await read.InvokeAsync(ctx, Args(new Dict { ["path"] = "a.txt" }));
        Assert.Contains("two", r);
        var search = await read.InvokeAsync(ctx, Args(new Dict { ["operation"] = "search", ["path"] = ".", ["query"] = "thr" }));
        Assert.Contains("three", search);
        var list = await read.InvokeAsync(ctx, Args(new Dict { ["operation"] = "list", ["path"] = "." }));
        Assert.Contains("a.txt", list);

        var e = await edit.InvokeAsync(ctx, Args(new Dict { ["operation"] = "search", ["path"] = "a.txt", ["search"] = "two", ["replace"] = "TWO" }));
        Assert.StartsWith("Success: Replaced 1 occurrence(s) in a.txt", e);
        Assert.Equal("one\nTWO\nthree\n", await File.ReadAllTextAsync(Path.Combine(dir, "a.txt"), T.Ct));
        Assert.StartsWith("No matches found for search string", await edit.InvokeAsync(ctx, Args(new Dict { ["operation"] = "search", ["path"] = "a.txt", ["search"] = "zzz", ["replace"] = "y" })));
        var del = await edit.InvokeAsync(ctx, Args(new Dict { ["operation"] = "delete", ["path"] = "a.txt", ["delete_lines"] = new List<object?> { 1L } }));
        Assert.StartsWith("Success: Deleted 1 line(s) from a.txt", del);
        Assert.StartsWith("Success: Restored a.txt to version v1", await edit.InvokeAsync(ctx, Args(new Dict { ["operation"] = "restore", ["path"] = "a.txt", ["version"] = 1 })));
        Assert.Equal("one\ntwo\nthree\n", await File.ReadAllTextAsync(Path.Combine(dir, "a.txt"), T.Ct));
    }

    [Fact]
    public async Task Paths_OutsideWorkDir_Refused()
    {
        var dir = T.TempDir();
        var c = WriteToolConfig.Default(); c.WorkDir = dir;
        var ex = await Assert.ThrowsAnyAsync<RuleGoException>(() => new WriteTool(c).InvokeAsync(Context.Background, Args(new Dict { ["path"] = "../escape.txt", ["content"] = "x" })));
        Assert.Contains("path escapes allowed directory", ex.Message);
        Assert.False(File.Exists(Path.Combine(dir, "..", "escape.txt")));
    }

    [Fact]
    public async Task GlobAndGrep_FindFiles()
    {
        var dir = T.TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        await File.WriteAllTextAsync(Path.Combine(dir, "sub", "x.go"), "package main\nfunc Hello() {}\n", T.Ct);
        await File.WriteAllTextAsync(Path.Combine(dir, "y.txt"), "nothing\n", T.Ct);
        var gc = GlobToolConfig.Default(); gc.WorkDir = dir;
        var glob = await new GlobTool(gc).InvokeAsync(Context.Background, Args(new Dict { ["pattern"] = "**/*.go" }));
        Assert.Contains("x.go", glob);
        Assert.DoesNotContain("y.txt", glob);
        var rc = GrepToolConfig.Default(); rc.WorkDir = dir;
        var grep = await new GrepTool(rc).InvokeAsync(Context.Background, Args(new Dict { ["pattern"] = "func \\w+", ["output_mode"] = "content" }));
        Assert.Contains("Hello", grep);
        Assert.DoesNotContain("nothing", grep);
    }

    [Fact]
    public async Task Bash_RunsAndDenies()
    {
        var dir = T.TempDir();
        var bc = BashToolConfig.Default(); bc.WorkDir = dir;
        var bash = new BashTool(bc);
        var ok = await bash.InvokeAsync(Context.Background, Args(new Dict { ["command"] = "echo hi && pwd" }));
        Assert.Contains("hi", ok);
        Assert.Contains(Path.GetFileName(dir), ok);
        bc.Mode = "deny"; bc.Deny = ["rm"];
        var denied = await new BashTool(bc).InvokeAsync(Context.Background, Args(new Dict { ["command"] = "rm -rf x" }));
        Assert.DoesNotContain("hi", denied);
        Assert.NotEmpty(denied);
    }
}
