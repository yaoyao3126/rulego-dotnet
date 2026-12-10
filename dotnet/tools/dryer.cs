#:package Microsoft.CodeAnalysis.CSharp
// Near-duplicate functions in the C# sources, the .NET counterpart of unclebob/dryer (which has no C# support).
//
// Each function's tokens are normalized: identifiers become ID and literals become LIT, keywords and punctuation stay.
// Two functions are compared by 2 × LCS / (|a| + |b|) over those tokens, so renamed copies (type-2 clones) score 1.0.
// Functions shorter than --min-tokens are skipped: one-line members are alike by nature, not by copying.
// RAW is the same measure with identifiers and literals kept: real copies score high on both, while two functions
// that merely share a shape (a try/catch around one call, say) score high only on the normalized one.
//
// Usage: dotnet run tools/dryer.cs -- [--threshold 0.8] [--min-tokens 40] [--gate] <source dir>...
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var options = Options.Parse(args);
var functions = options.SourceDirs
    .SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
    .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin"))
    .SelectMany(Function.In)
    .Where(f => f.Tokens.Length >= options.MinTokens)
    .ToList();

var pairs = Clones.Find(functions, options.Threshold).OrderByDescending(p => p.Similarity).ToList();
Console.WriteLine($"{"SIM",5} {"RAW",5}  PAIR");
foreach (var (a, b, similarity) in pairs)
    Console.WriteLine($"{similarity,5:F2} {Clones.Similarity(a.Raw, b.Raw),5:F2}  {a.Name} {Where(a)}  ~  {b.Name} {Where(b)}  ({a.Tokens.Length}/{b.Tokens.Length} tokens)");
Console.WriteLine($"{functions.Count} functions of {options.MinTokens}+ tokens, {pairs.Count} pairs at similarity >= {options.Threshold:F2}");
return options.Gate && pairs.Count > 0 ? 1 : 0;

static string Where(Function f) => $"{Path.GetRelativePath(Environment.CurrentDirectory, f.File)}:{f.Line}";

sealed record Options(double Threshold, int MinTokens, bool Gate, IReadOnlyList<string> SourceDirs)
{
    public static Options Parse(string[] args)
    {
        double threshold = 0.8;
        int minTokens = 40;
        var gate = false;
        List<string> dirs = [];
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--threshold": threshold = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--min-tokens": minTokens = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--gate": gate = true; break;
                default: dirs.Add(Path.GetFullPath(args[i])); break;
            }
        }
        if (dirs.Count == 0) throw new ArgumentException("usage: dryer.cs [--threshold 0.8] [--min-tokens 40] [--gate] <source dir>...");
        return new(threshold, minTokens, gate, dirs);
    }
}

sealed record Function(string Name, string File, int Line, string[] Tokens, string[] Raw)
{
    /// <summary>Methods, constructors, accessors, operators and local functions, each with its normalized body tokens.</summary>
    public static IEnumerable<Function> In(string file)
    {
        var root = CSharpSyntaxTree.ParseText(System.IO.File.ReadAllText(file), path: file).GetRoot();
        foreach (var node in root.DescendantNodes())
        {
            if (Body(node) is not { } body) continue;
            var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var tokens = body.DescendantTokens().ToArray();
            yield return new(NameOf(node), file, line, [.. tokens.Select(Normalize)], [.. tokens.Select(t => t.Text)]);
        }
    }

    private static SyntaxNode? Body(SyntaxNode node) => node switch
    {
        BaseMethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
        AccessorDeclarationSyntax a => (SyntaxNode?)a.Body ?? a.ExpressionBody,
        LocalFunctionStatementSyntax l => (SyntaxNode?)l.Body ?? l.ExpressionBody,
        _ => null,
    };

    private static string NameOf(SyntaxNode node)
    {
        var type = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "";
        var own = node switch
        {
            MethodDeclarationSyntax m => m.Identifier.Text,
            ConstructorDeclarationSyntax => ".ctor",
            OperatorDeclarationSyntax o => "op_" + o.OperatorToken.Text,
            AccessorDeclarationSyntax a => (a.Parent?.Parent as PropertyDeclarationSyntax)?.Identifier.Text + "." + a.Keyword.Text,
            LocalFunctionStatementSyntax l => l.Identifier.Text,
            _ => node.Kind().ToString(),
        };
        return $"{type}.{own}";
    }

    private static string Normalize(SyntaxToken t) => t.Kind() switch
    {
        SyntaxKind.IdentifierToken => "ID",
        SyntaxKind.StringLiteralToken or SyntaxKind.NumericLiteralToken or SyntaxKind.CharacterLiteralToken
            or SyntaxKind.InterpolatedStringTextToken or SyntaxKind.SingleLineRawStringLiteralToken
            or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.Utf8StringLiteralToken => "LIT",
        _ => t.Text,
    };
}

static class Clones
{
    /// <summary>
    /// Pairs at or above the threshold. Two cheap bounds come first: the shorter function must be at least
    /// threshold × the longer, and the token bags must overlap enough, since LCS can never exceed the bag overlap.
    /// </summary>
    public static IEnumerable<(Function A, Function B, double Similarity)> Find(List<Function> functions, double threshold)
    {
        var bags = functions.Select(f => f.Tokens.GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count())).ToArray();
        var order = Enumerable.Range(0, functions.Count).OrderBy(i => functions[i].Tokens.Length).ToArray();
        for (var x = 0; x < order.Length; x++)
        {
            var i = order[x];
            for (var y = x + 1; y < order.Length; y++)
            {
                var j = order[y];
                var (a, b) = (functions[i].Tokens, functions[j].Tokens);
                if (a.Length < threshold * b.Length) break; // sorted by length: every later one is longer still
                if (Bound(Overlap(bags[i], bags[j]), a.Length, b.Length) < threshold) continue;
                var s = Bound(Lcs(a, b), a.Length, b.Length);
                if (s >= threshold) yield return (functions[i], functions[j], s);
            }
        }
    }

    public static double Similarity(string[] a, string[] b) => Bound(Lcs(a, b), a.Length, b.Length);

    private static double Bound(int common, int a, int b) => 2.0 * common / (a + b);

    private static int Overlap(Dictionary<string, int> a, Dictionary<string, int> b) =>
        a.Sum(p => b.TryGetValue(p.Key, out var n) ? Math.Min(p.Value, n) : 0);

    private static int Lcs(string[] a, string[] b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        foreach (var t in a)
        {
            for (var j = 1; j <= b.Length; j++)
                cur[j] = t == b[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], cur[j - 1]);
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
