#:package Microsoft.CodeAnalysis.CSharp
// CRAP score per function for the C# sources, the .NET counterpart of unclebob/crapper (which has no C# support).
//
//   CRAP = CC² × (1 − coverage)³ + CC
//
// CC is the cyclomatic complexity measured from the source with Roslyn. Coverage is the share of a function's coverable
// lines that ran, taken from one or more Cobertura reports (several reports are merged line by line). A function is a
// method, constructor, accessor, operator or local function; lambdas count toward the function that contains them.
//
// Usage: dotnet run tools/crap.cs -- [--threshold 10] [--gate] [--all] <source dir>... -- <cobertura.xml>...
// tools/metrics.sh runs the tests with coverage and then this tool.
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var options = Options.Parse(args);
var hits = Coverage.Load(options.Reports);
var rows = options.SourceDirs
    .SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
    .Where(file => !Path.GetRelativePath(Environment.CurrentDirectory, file).Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin"))
    .SelectMany(file => Functions.In(file, hits))
    .OrderByDescending(r => r.Crap)
    .ToList();

var shown = options.All ? rows : rows.Where(r => r.Crap >= options.Threshold).ToList();
Console.WriteLine($"{"CRAP",7} {"CC",4} {"COV",5}  FUNCTION");
foreach (var r in shown)
    Console.WriteLine($"{r.Crap,7:F1} {r.Complexity,4} {r.Coverage,5:P0}  {r.Name}  {Path.GetRelativePath(Environment.CurrentDirectory, r.File)}:{r.Line}");
var over = rows.Count(r => r.Crap >= options.Threshold);
Console.WriteLine($"{rows.Count} functions, {over} at CRAP >= {options.Threshold}, max {(rows.Count > 0 ? rows[0].Crap : 0):F1}");
return options.Gate && over > 0 ? 1 : 0;

sealed record Options(double Threshold, bool Gate, bool All, IReadOnlyList<string> SourceDirs, IReadOnlyList<string> Reports)
{
    public static Options Parse(string[] args)
    {
        double threshold = 10;
        bool gate = false, all = false, reports = false;
        List<string> dirs = [], files = [];
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--threshold": threshold = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--gate": gate = true; break;
                case "--all": all = true; break;
                case "--": reports = true; break;
                default: (reports ? files : dirs).Add(Path.GetFullPath(args[i])); break;
            }
        }
        if (dirs.Count == 0 || files.Count == 0)
            throw new ArgumentException("usage: crap.cs [--threshold N] [--gate] [--all] <source dir>... -- <cobertura.xml>...");
        return new(threshold, gate, all, dirs, files);
    }
}

/// <summary>Hit counts per file and line, merged over every report (a line counts as run if any report ran it).</summary>
static class Coverage
{
    public static Dictionary<string, Dictionary<int, int>> Load(IEnumerable<string> reports)
    {
        var merged = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
        foreach (var report in reports)
        {
            foreach (var cls in XDocument.Load(report).Descendants("class"))
            {
                var file = Path.GetFullPath((string?)cls.Attribute("filename") ?? "");
                var lines = merged.TryGetValue(file, out var l) ? l : merged[file] = [];
                foreach (var line in cls.Descendants("line"))
                {
                    var number = (int)line.Attribute("number")!;
                    var count = (int)line.Attribute("hits")!;
                    lines[number] = Math.Max(count, lines.GetValueOrDefault(number));
                }
            }
        }
        return merged;
    }
}

sealed record Function(string Name, string File, int Line, int Complexity, double Coverage)
{
    public double Crap => Complexity * Complexity * Math.Pow(1 - Coverage, 3) + Complexity;
}

static class Functions
{
    public static IEnumerable<Function> In(string file, Dictionary<string, Dictionary<int, int>> hits)
    {
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
        var lineHits = hits.GetValueOrDefault(file) ?? [];
        foreach (var unit in tree.GetRoot().DescendantNodes().Where(IsFunction))
        {
            var span = tree.GetLineSpan(unit.Span);
            var nested = unit.DescendantNodes().OfType<LocalFunctionStatementSyntax>()
                .Select(n => tree.GetLineSpan(n.Span)).ToList();
            var coverable = Enumerable.Range(span.StartLinePosition.Line + 1, span.EndLinePosition.Line - span.StartLinePosition.Line + 1)
                .Where(n => lineHits.ContainsKey(n) && !nested.Any(s => n > s.StartLinePosition.Line && n <= s.EndLinePosition.Line + 1))
                .ToList();
            var coverage = coverable.Count == 0 ? 1.0 : coverable.Count(n => lineHits[n] > 0) / (double)coverable.Count;
            yield return new(NameOf(unit), file, span.StartLinePosition.Line + 1, Complexity(unit), coverage);
        }
    }

    static bool IsFunction(SyntaxNode n) => n is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax
        || n is PropertyDeclarationSyntax { ExpressionBody: not null } or IndexerDeclarationSyntax { ExpressionBody: not null };

    /// <summary>1 + one per decision: branches, loops, case labels and arms, catches, short-circuit and null-coalescing operators.</summary>
    static int Complexity(SyntaxNode unit) => 1 + unit.DescendantNodesAndTokens(n => n == unit || n is not LocalFunctionStatementSyntax)
        .Count(x => x.Kind() switch
        {
            SyntaxKind.IfStatement or SyntaxKind.WhileStatement or SyntaxKind.DoStatement or SyntaxKind.ForStatement
                or SyntaxKind.ForEachStatement or SyntaxKind.ForEachVariableStatement or SyntaxKind.CatchClause
                or SyntaxKind.ConditionalExpression or SyntaxKind.CaseSwitchLabel or SyntaxKind.CasePatternSwitchLabel
                or SyntaxKind.AmpersandAmpersandToken or SyntaxKind.BarBarToken or SyntaxKind.QuestionQuestionToken
                or SyntaxKind.QuestionQuestionEqualsToken or SyntaxKind.AndPattern or SyntaxKind.OrPattern => true,
            SyntaxKind.SwitchExpressionArm => ((SwitchExpressionArmSyntax)x.AsNode()!).Pattern is not DiscardPatternSyntax,
            _ => false,
        });

    static string NameOf(SyntaxNode unit)
    {
        var own = unit switch
        {
            MethodDeclarationSyntax m => m.Identifier.Text,
            ConstructorDeclarationSyntax c => c.Modifiers.Any(SyntaxKind.StaticKeyword) ? ".cctor" : ".ctor",
            DestructorDeclarationSyntax => "Finalize",
            OperatorDeclarationSyntax o => "op " + o.OperatorToken.Text,
            ConversionOperatorDeclarationSyntax c => "op " + c.Type,
            AccessorDeclarationSyntax a => $"{MemberName(a.Parent!.Parent!)}.{a.Keyword.Text}",
            LocalFunctionStatementSyntax f => f.Identifier.Text,
            PropertyDeclarationSyntax p => p.Identifier.Text + ".get",
            IndexerDeclarationSyntax => "this[].get",
            _ => unit.Kind().ToString(),
        };
        var owners = unit.Ancestors().Select(a => a switch
        {
            BaseTypeDeclarationSyntax t => t.Identifier.Text,
            DelegateDeclarationSyntax d => d.Identifier.Text,
            LocalFunctionStatementSyntax f => f.Identifier.Text,
            BaseMethodDeclarationSyntax m when unit is LocalFunctionStatementSyntax => NameOf(m).Split('.').Last(),
            _ => null,
        }).OfType<string>().Reverse();
        return string.Join('.', owners.Append(own));
    }

    static string MemberName(SyntaxNode member) => member switch
    {
        PropertyDeclarationSyntax p => p.Identifier.Text,
        EventDeclarationSyntax e => e.Identifier.Text,
        IndexerDeclarationSyntax => "this[]",
        _ => member.Kind().ToString(),
    };
}
