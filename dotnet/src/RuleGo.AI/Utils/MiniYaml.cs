namespace RuleGo.AI.Utils;

/// <summary>
/// The YAML subset found in intents files and SKILL.md front matter: block maps and sequences, plain and quoted scalars,
/// flow sequences [a, b], literal (|) and folded (&gt;) blocks, comments. Maps become <see cref="Dict"/>, sequences
/// <see cref="List{T}"/> of object; true/false, integers and decimals are typed, null and ~ are null.
/// </summary>
public static class MiniYaml
{
    private sealed record Line(int Indent, string Text, int Number);

    public static object? Parse(string text)
    {
        var lines = new List<Line>();
        var raw = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < raw.Length; i++)
        {
            var l = raw[i];
            var trimmed = l.TrimStart(' ');
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed is "---" or "...") { lines.Add(new(-1, l, i)); continue; }
            lines.Add(new(l.Length - trimmed.Length, StripComment(trimmed), i));
        }
        var pos = 0;
        return ParseBlock(lines, ref pos, NextIndent(lines, 0));
    }

    private static int NextIndent(List<Line> lines, int from)
    {
        for (var i = from; i < lines.Count; i++) if (lines[i].Indent >= 0) return lines[i].Indent;
        return 0;
    }

    private static object? ParseBlock(List<Line> lines, ref int pos, int indent)
    {
        while (pos < lines.Count && lines[pos].Indent < 0) pos++;
        if (pos >= lines.Count) return null;
        return lines[pos].Text.StartsWith("- ", StringComparison.Ordinal) || lines[pos].Text == "-"
            ? ParseSequence(lines, ref pos, indent)
            : ParseMap(lines, ref pos, indent);
    }

    private static List<object?> ParseSequence(List<Line> lines, ref int pos, int indent)
    {
        var list = new List<object?>();
        while (Skip(lines, ref pos) && lines[pos].Indent == indent && (lines[pos].Text.StartsWith("- ", StringComparison.Ordinal) || lines[pos].Text == "-"))
        {
            var rest = lines[pos].Text.Length > 1 ? lines[pos].Text[2..].TrimStart() : "";
            var itemIndent = indent + (lines[pos].Text.Length - rest.Length);
            if (rest.Length == 0) { pos++; list.Add(Skip(lines, ref pos) && lines[pos].Indent > indent ? ParseBlock(lines, ref pos, lines[pos].Indent) : null); continue; }
            if (KeyOf(rest) is not null)
            {
                // "- key: value" starts a map whose other keys sit at the column of "key".
                lines[pos] = new(itemIndent, rest, lines[pos].Number);
                list.Add(ParseMap(lines, ref pos, itemIndent));
                continue;
            }
            pos++;
            list.Add(Scalar(rest));
        }
        return list;
    }

    private static Dict ParseMap(List<Line> lines, ref int pos, int indent)
    {
        var map = new Dict();
        while (Skip(lines, ref pos) && lines[pos].Indent == indent)
        {
            var line = lines[pos];
            if (KeyOf(line.Text) is not { } key) throw new RuleGoException($"yaml: line {line.Number + 1}: expected 'key: value'");
            var value = line.Text[(line.Text.IndexOf(':', key.Length) + 1)..].Trim();
            pos++;
            if (value is "|" or "|-" or "|+" or ">" or ">-" or ">+") { map[Unquote(key)] = BlockScalar(lines, ref pos, indent, value); continue; }
            if (value.Length > 0) { map[Unquote(key)] = Scalar(value); continue; }
            if (Skip(lines, ref pos) && (lines[pos].Indent > indent || (lines[pos].Indent == indent && lines[pos].Text.StartsWith('-'))))
                map[Unquote(key)] = ParseBlock(lines, ref pos, lines[pos].Indent);
            else map[Unquote(key)] = null;
        }
        return map;
    }

    private static bool Skip(List<Line> lines, ref int pos)
    {
        while (pos < lines.Count && lines[pos].Indent < 0) pos++;
        return pos < lines.Count;
    }

    private static string BlockScalar(List<Line> lines, ref int pos, int parentIndent, string style)
    {
        var raw = new List<string>();
        var blockIndent = -1;
        var rawLines = lines;
        while (pos < rawLines.Count)
        {
            var l = rawLines[pos];
            if (l.Indent < 0) { raw.Add(""); pos++; continue; }
            if (l.Indent <= parentIndent) break;
            if (blockIndent < 0) blockIndent = l.Indent;
            raw.Add(new string(' ', Math.Max(0, l.Indent - blockIndent)) + l.Text);
            pos++;
        }
        while (raw.Count > 0 && raw[^1].Length == 0) raw.RemoveAt(raw.Count - 1);
        var body = style[0] == '|' ? string.Join('\n', raw) : Fold(raw);
        return style.EndsWith('-') ? body : body + "\n";
    }

    private static string Fold(List<string> raw)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < raw.Count; i++)
        {
            if (raw[i].Length == 0) { sb.Append('\n'); continue; }
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append(' ');
            sb.Append(raw[i]);
        }
        return sb.ToString();
    }

    /// <summary>The key of "key: value" or "key:", quoted keys included; null when the line is not a map entry.</summary>
    private static string? KeyOf(string text)
    {
        if (text.Length == 0 || text[0] is '[' or '{') return null;
        if (text[0] is '"' or '\'')
        {
            var close = text.IndexOf(text[0], 1);
            return close > 0 && close + 1 < text.Length && text[close + 1] == ':' ? text[..(close + 1)] : null;
        }
        var i = text.IndexOf(':', StringComparison.Ordinal);
        while (i >= 0 && i + 1 < text.Length && text[i + 1] != ' ') i = text.IndexOf(':', i + 1);
        return i > 0 ? text[..i].TrimEnd() : null;
    }

    private static string StripComment(string text)
    {
        char quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'' && (i == 0 || text[i - 1] is ' ' or ':' or '[' or ',' or '-')) quote = c;
            else if (c == '#' && i > 0 && text[i - 1] == ' ') return text[..i].TrimEnd();
        }
        return text.TrimEnd();
    }

    private static string Unquote(string s) =>
        s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? Unescape(s[1..^1])
        : s.Length >= 2 && s[0] == '\'' && s[^1] == '\'' ? s[1..^1].Replace("''", "'", StringComparison.Ordinal) : s;

    private static string Unescape(string s) =>
        s.Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\t", "\t", StringComparison.Ordinal)
         .Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);

    private static object? Scalar(string s)
    {
        if (s.Length >= 2 && s[0] == '[' && s[^1] == ']') return SplitFlow(s[1..^1]).Select(Scalar).ToList();
        if (s[0] is '"' or '\'') return Unquote(s);
        return s switch
        {
            "null" or "~" or "Null" or "NULL" => null,
            "true" or "True" or "TRUE" => true,
            "false" or "False" or "FALSE" => false,
            _ when long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
            _ when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && s.Any(char.IsDigit) => d,
            _ => s,
        };
    }

    private static IEnumerable<string> SplitFlow(string s)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        char quote = '\0';
        foreach (var c in s)
        {
            if (quote != '\0') { sb.Append(c); if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; sb.Append(c); continue; }
            if (c == ',') { parts.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(c);
        }
        if (sb.ToString().Trim() is { Length: > 0 } last) parts.Add(last);
        return parts.Where(p => p.Length > 0);
    }

    /// <summary>Splits "---\nfront matter\n---\nbody" into its parsed front matter and the body; no front matter gives an empty map.</summary>
    public static (Dict FrontMatter, string Body) FrontMatter(string text)
    {
        var t = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!t.StartsWith("---\n", StringComparison.Ordinal)) return ([], text);
        var end = t.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0) return ([], text);
        var after = t.IndexOf('\n', end + 4);
        var body = after < 0 ? "" : t[(after + 1)..];
        return (Parse(t[4..(end + 1)]) as Dict ?? [], body);
    }
}
