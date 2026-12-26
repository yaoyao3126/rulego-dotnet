using System.Text.RegularExpressions;
namespace RuleGo.Types;

/// <summary>What a scope is resolved from: the chain's vars (instance vars merged in) and the metadata of the message being processed.</summary>
public sealed record StateQuery(IReadOnlyDictionary<string, string> Vars, IReadOnlyDictionary<string, string> Metadata);

/// <summary>
/// Feeds a host-named expression scope (<see cref="Config.StateScopes"/>) from state the host keeps, such as an in-memory
/// snapshot. How the entity is found in the query is up to the implementation.
/// </summary>
public interface IStateProvider
{
    /// <summary>
    /// Runs each time a node builds its expression environment, so it must be an in-memory lookup. Null means an empty scope,
    /// whose keys read as null. The map is shared by every node that handles the message: publish a new one instead of changing it.
    /// </summary>
    IReadOnlyDictionary<string, object?>? Get(Context ctx, StateQuery query);
}

/// <summary>A rule context that can resolve the scopes for the message it is processing. Script engines need it: they see the arguments, not the message.</summary>
public interface IStateScopeSource { Dict StateScopes(); }

public static partial class StateScopeName
{
    /// <summary>The variables the engine puts in every environment. A scope of that name would change what existing chains mean.</summary>
    private static readonly HashSet<string> BuiltIn =
        [Keys.Global, Keys.Vars, Keys.Id, Keys.Ts, Keys.Data, Keys.Msg, Keys.Metadata, Keys.MsgType, Keys.DataType];

    private static readonly HashSet<string> JsReserved =
    [
        "await", "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum",
        "export", "extends", "false", "finally", "for", "function", "if", "implements", "import", "in", "instanceof", "interface",
        "let", "new", "null", "package", "private", "protected", "public", "return", "static", "super", "switch", "this", "throw",
        "true", "try", "typeof", "undefined", "var", "void", "while", "with", "yield",
    ];

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex Identifier { get; }

    /// <summary>Throws unless expressions and scripts can use the name as a bare variable that shadows nothing built in.</summary>
    public static void Validate(string name)
    {
        if (name.Length == 0) throw new RuleGoException("state scope name is empty");
        if (!Identifier.IsMatch(name)) throw new RuleGoException($"state scope name \"{name}\" must be an identifier");
        if (JsReserved.Contains(name)) throw new RuleGoException($"state scope name \"{name}\" is a JavaScript reserved word");
        if (BuiltIn.Contains(name)) throw new RuleGoException($"state scope name \"{name}\" conflicts with built-in env key");
    }

    /// <summary>The check on a whole configuration, for scopes put in the dictionary directly.</summary>
    internal static void ValidateAll(Config config)
    {
        foreach (var (name, provider) in config.StateScopes ?? [])
        {
            Validate(name);
            if (provider is null) throw new RuleGoException($"state scope \"{name}\" has no provider");
        }
    }
}
