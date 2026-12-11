#:package Microsoft.CodeAnalysis.CSharp
// Operator mutation testing for one source file, a small stand-in for Stryker.NET (whose Microsoft.Testing.Platform
// runner is still in preview and was too slow here to finish even a few hundred mutants).
//
// Each mutant changes one operator token: == and !=, < and <=, > and >=, && and ||, + and -, * and /, a ! removed,
// true and false. For each one the file is rewritten, the test project rebuilt, and the given test classes run. A
// failing (or timed-out) run kills the mutant; a passing run means it survived, i.e. no test noticed the change.
// Mutants that do not compile are skipped. The original file is restored after every mutant and on exit.
//
// Usage: dotnet run tools/mutate.cs -- <source file> <test project> <test class filter>... [--lines 10-80]
using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

if (args.Length < 3) { Console.Error.WriteLine("usage: mutate.cs <source file> <test project> <test class filter>... [--lines a-b]"); return 2; }
var file = Path.GetFullPath(args[0]);
var project = args[1];
var (filters, lines) = Arguments(args[2..]);
var original = File.ReadAllText(file);
var backup = Path.Combine(Path.GetTempPath(), Path.GetFileName(file) + ".mutate-backup");
File.WriteAllText(backup, original);
Console.CancelKeyPress += (_, _) => File.WriteAllText(file, original);

var mutants = Mutant.In(original, file).Where(m => lines is null || (m.Line >= lines.Value.From && m.Line <= lines.Value.To)).ToList();
Console.WriteLine($"{mutants.Count} mutants in {Path.GetRelativePath(Environment.CurrentDirectory, file)}");
int killed = 0, survived = 0, skipped = 0;
try
{
    foreach (var m in mutants)
    {
        File.WriteAllText(file, m.Apply(original));
        var outcome = !Run("dotnet", $"build {project} -v q -nologo", 300) ? "skip"
            : Run("dotnet", $"test --project {project} --no-build -- {string.Join(' ', filters.Select(f => $"--filter-class '{f}'"))}", 180) ? "SURVIVED" : "killed";
        File.WriteAllText(file, original);
        if (outcome == "skip") skipped++; else if (outcome == "killed") killed++; else survived++;
        Console.WriteLine($"{outcome,-8} line {m.Line,4}: {m.Description}");
    }
}
finally
{
    File.WriteAllText(file, original);
    Run("dotnet", $"build {project} -v q -nologo", 300);
}
var tested = killed + survived;
Console.WriteLine($"{killed} killed, {survived} survived, {skipped} did not compile; score {(tested > 0 ? 100.0 * killed / tested : 0):F1}%");
return 0;

static (List<string> Filters, (int From, int To)? Lines) Arguments(string[] args)
{
    List<string> filters = [];
    (int, int)? lines = null;
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--lines" && args[++i].Split('-') is [var a, var b]) lines = (int.Parse(a), int.Parse(b));
        else filters.Add(args[i]);
    }
    return (filters, lines);
}

/// <summary>Runs a command quietly; true when it exits 0 within the time limit.</summary>
static bool Run(string exe, string arguments, int seconds)
{
    var psi = new ProcessStartInfo("bash", ["-c", $"{exe} {arguments} > /dev/null 2>&1"]);
    using var p = Process.Start(psi)!;
    if (p.WaitForExit(TimeSpan.FromSeconds(seconds))) return p.ExitCode == 0;
    p.Kill(true);
    return false;
}

sealed record Mutant(int Start, int Length, string Replacement, int Line, string Description)
{
    private static readonly Dictionary<SyntaxKind, string> Swaps = new()
    {
        [SyntaxKind.EqualsEqualsToken] = "!=", [SyntaxKind.ExclamationEqualsToken] = "==",
        [SyntaxKind.LessThanToken] = "<=", [SyntaxKind.LessThanEqualsToken] = "<",
        [SyntaxKind.GreaterThanToken] = ">=", [SyntaxKind.GreaterThanEqualsToken] = ">",
        [SyntaxKind.AmpersandAmpersandToken] = "||", [SyntaxKind.BarBarToken] = "&&",
        [SyntaxKind.PlusToken] = "-", [SyntaxKind.MinusToken] = "+",
        [SyntaxKind.AsteriskToken] = "/", [SyntaxKind.SlashToken] = "*",
    };

    public string Apply(string source) => source[..Start] + Replacement + source[(Start + Length)..];

    /// <summary>Operators of binary expressions, logical nots and boolean literals; generics and patterns are left alone.</summary>
    public static IEnumerable<Mutant> In(string source, string path)
    {
        var root = CSharpSyntaxTree.ParseText(source, path: path).GetRoot();
        foreach (var node in root.DescendantNodes())
        {
            var mutant = node switch
            {
                BinaryExpressionSyntax b when Swaps.TryGetValue(b.OperatorToken.Kind(), out var to) => Of(b.OperatorToken, to),
                PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } n => Of(n.OperatorToken, ""),
                LiteralExpressionSyntax { RawKind: (int)SyntaxKind.TrueLiteralExpression } t => Of(t.Token, "false"),
                LiteralExpressionSyntax { RawKind: (int)SyntaxKind.FalseLiteralExpression } f => Of(f.Token, "true"),
                _ => null,
            };
            if (mutant is not null) yield return mutant;
        }
    }

    private static Mutant Of(SyntaxToken token, string to)
    {
        var line = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var parent = token.Parent!.ToString();
        var context = parent.Length > 70 ? parent[..70] + "…" : parent;
        return new(token.SpanStart, token.Span.Length, to, line, $"'{token.Text}' -> '{to}' in {context.ReplaceLineEndings(" ")}");
    }
}
