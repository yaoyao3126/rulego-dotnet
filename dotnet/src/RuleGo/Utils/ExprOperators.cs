using System.Text.RegularExpressions;
namespace RuleGo.Utils;

/// <summary>A parsed expression: its evaluator, its static kind ("" when unknown), and whether it is the nil literal
/// or a string literal (a constant <c>matches</c> pattern is compiled once).</summary>
internal readonly record struct ExprNode(ExprProgram.Eval Eval, string Kind = "", bool IsNil = false, string? Literal = null);

/// <summary>expr-lang's binary operators: the static type check on operand kinds, and the evaluator.</summary>
internal static class ExprOperators
{
    private delegate ExprNode Build(ExprNode a, ExprNode b, Func<string, RuleGoException> fail);

    /// <param name="AcceptsNil">Whether a nil literal operand is allowed (==, !=, ??, in).</param>
    private sealed record Operator(Func<string, string, bool> Accepts, Build Build, bool AcceptsNil = false);

    private static bool Number(string k) => k is "" or "int" or "float64";
    private static bool Of(string k, string want) => k.Length == 0 || k == want;
    private static bool Numbers(string a, string b) => Number(a) && Number(b);
    private static bool Ints(string a, string b) => Of(a, "int") && Of(b, "int");
    private static bool Strings(string a, string b) => Of(a, "string") && Of(b, "string");
    private static bool Bools(string a, string b) => Of(a, "bool") && Of(b, "bool");
    private static bool NumbersOrStrings(string a, string b) => Numbers(a, b) || Strings(a, b);
    private static bool Comparable(string a, string b) => a.Length == 0 || b.Length == 0 || a == b || Numbers(a, b);
    private static bool AnyKinds(string a, string b) => true;

    private static readonly Dictionary<string, Operator> Table = new(StringComparer.Ordinal)
    {
        ["+"] = new(NumbersOrStrings, (a, b, _) => Arith(a, b, "+")),
        ["-"] = new(Numbers, (a, b, _) => Arith(a, b, "-")),
        ["*"] = new(Numbers, (a, b, _) => Arith(a, b, "*")),
        ["%"] = new(Ints, (a, b, _) => Arith(a, b, "%")),
        ["/"] = new(Numbers, (a, b, _) => Floats(a, b, (x, y) => x / y)),
        ["**"] = new(Numbers, (a, b, _) => Floats(a, b, Math.Pow)),
        ["^"] = new(Numbers, (a, b, _) => Floats(a, b, Math.Pow)),
        [".."] = new(Ints, (a, b, _) => Values(a, b, (x, y) => ExprRuntime.Range(x, y), "array")),
        ["&&"] = new(Bools, (a, b, _) => And(a, b)),
        ["and"] = new(Bools, (a, b, _) => And(a, b)),
        ["||"] = new(Bools, (a, b, _) => Or(a, b)),
        ["or"] = new(Bools, (a, b, _) => Or(a, b)),
        ["=="] = new(Comparable, (a, b, _) => Values(a, b, (x, y) => ExprRuntime.Equal(x, y), "bool"), AcceptsNil: true),
        ["!="] = new(Comparable, (a, b, _) => Values(a, b, (x, y) => !ExprRuntime.Equal(x, y), "bool"), AcceptsNil: true),
        ["<"] = new(NumbersOrStrings, (a, b, _) => Compare(a, b, "<", c => c < 0)),
        [">"] = new(NumbersOrStrings, (a, b, _) => Compare(a, b, ">", c => c > 0)),
        ["<="] = new(NumbersOrStrings, (a, b, _) => Compare(a, b, "<=", c => c <= 0)),
        [">="] = new(NumbersOrStrings, (a, b, _) => Compare(a, b, ">=", c => c >= 0)),
        ["contains"] = new(Strings, (a, b, _) => Text(a, b, "contains", (x, y) => x.Contains(y, StringComparison.Ordinal))),
        ["startsWith"] = new(Strings, (a, b, _) => Text(a, b, "startsWith", (x, y) => x.StartsWith(y, StringComparison.Ordinal))),
        ["endsWith"] = new(Strings, (a, b, _) => Text(a, b, "endsWith", (x, y) => x.EndsWith(y, StringComparison.Ordinal))),
        ["matches"] = new(Strings, Matches),
        ["??"] = new(AnyKinds, (a, b, _) => new(s => a.Eval(s) ?? b.Eval(s)), AcceptsNil: true),
        ["in"] = new(AnyKinds, (a, b, _) => Values(a, b, (x, y) => ExprRuntime.In(x, y), "bool"), AcceptsNil: true),
    };

    /// <summary>The node for "a op b", or the compile error expr-lang reports for mismatched kinds.</summary>
    public static ExprNode Make(string op, ExprNode a, ExprNode b, Func<string, RuleGoException> fail)
    {
        if (!Table.TryGetValue(op, out var o)) throw fail($"unknown operator ({op})");
        var ok = a.IsNil || b.IsNil ? o.AcceptsNil : o.Accepts(a.Kind, b.Kind);
        if (!ok) throw fail($"invalid operation: {op} (mismatched types {KindName(a)} and {KindName(b)})");
        return o.Build(a, b, fail);
    }

    private static string KindName(ExprNode n) => n.IsNil ? "nil" : n.Kind.Length == 0 ? "unknown" : n.Kind;

    private static ExprNode Values(ExprNode a, ExprNode b, Func<object?, object?, object?> f, string kind = "") =>
        new(s => f(a.Eval(s), b.Eval(s)), kind);

    /// <summary>+ - * %: string when either side is, int when both are, float64 when either is.</summary>
    private static ExprNode Arith(ExprNode a, ExprNode b, string op) => Values(a, b, (x, y) => ExprRuntime.Arith(x, y, op), ArithKind(a.Kind, b.Kind));

    private static string ArithKind(string a, string b)
    {
        if (a == "string" || b == "string") return "string";
        if (a == "int" && b == "int") return "int";
        return a == "float64" || b == "float64" ? "float64" : "";
    }

    private static ExprNode Floats(ExprNode a, ExprNode b, Func<double, double, double> f) =>
        Values(a, b, (x, y) => f(ExprRuntime.ToFloat(x), ExprRuntime.ToFloat(y)), "float64");

    private static ExprNode Compare(ExprNode a, ExprNode b, string op, Func<int, bool> holds) =>
        Values(a, b, (x, y) => holds(ExprRuntime.Compare(x, y, op)), "bool");

    private static bool Bool(object? v) => v is bool x ? x : throw new RuleGoException($"interface conversion: interface {{}} is {ExprRuntime.TypeName(v)}, not bool");

    private static string Str(object? v) => v as string ?? throw new RuleGoException($"interface conversion: interface {{}} is {ExprRuntime.TypeName(v)}, not string");

    /// <summary>and/or evaluate the right side only when needed.</summary>
    private static ExprNode And(ExprNode a, ExprNode b) => new(s => Bool(a.Eval(s)) && Bool(b.Eval(s)), "bool");

    private static ExprNode Or(ExprNode a, ExprNode b) => new(s => Bool(a.Eval(s)) || Bool(b.Eval(s)), "bool");

    private static ExprNode Text(ExprNode a, ExprNode b, string op, Func<string, string, bool> test) =>
        Values(a, b, (x, y) => test(Str(x), Str(y)), "bool");

    /// <summary>A literal pattern is compiled once, and a bad one is a compile error.</summary>
    private static ExprNode Matches(ExprNode a, ExprNode b, Func<string, RuleGoException> fail)
    {
        if (b.Literal is not { } pattern)
            return Values(a, b, (x, y) => Regex.IsMatch(Str(x), Str(y), RegexOptions.CultureInvariant), "bool");
        Regex re;
        try { re = new Regex(pattern, RegexOptions.CultureInvariant); }
        catch (ArgumentException e) { throw fail("error parsing regexp: " + e.Message); }
        return new(s => re.IsMatch(Str(a.Eval(s))), "bool");
    }
}
