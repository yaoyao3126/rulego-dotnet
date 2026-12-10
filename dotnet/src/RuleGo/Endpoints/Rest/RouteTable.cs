using Microsoft.AspNetCore.Http;
namespace RuleGo.Endpoints.Rest;

internal delegate Task RouteHandler(HttpContext http, IReadOnlyDictionary<string, string> args);

/// <summary>Immutable-after-build route tree with :param and *catchall segments. Static segments win over parameters.</summary>
internal sealed class RouteTable
{
    private sealed class Node
    {
        public readonly Dictionary<string, Node> Static = new(StringComparer.Ordinal);
        public Node? Param, CatchAll;
        public string Name = "";
        public readonly Dictionary<string, RouteHandler> Handlers = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Node _root = new();

    public void Add(string method, string path, RouteHandler handler)
    {
        if (!path.StartsWith('/')) throw new RuleGoException($"path must begin with '/' in path '{path}'");
        var n = _root;
        foreach (var seg in path[1..].Split('/'))
        {
            n = Child(n, seg, path);
            if (seg.StartsWith('*')) break; // a catch-all takes the rest of the path
        }
        if (!n.Handlers.TryAdd(method, handler)) throw new RuleGoException($"a handle is already registered for path '{path}'");
    }

    /// <summary>The node for one segment, created when new: ":name" a parameter, "*name" a catch-all, else static.</summary>
    private static Node Child(Node n, string seg, string path)
    {
        if (seg.StartsWith(':')) return Named(n.Param ??= new(), seg[1..], path);
        if (seg.StartsWith('*')) return Named(n.CatchAll ??= new(), seg[1..], null);
        return n.Static.TryGetValue(seg, out var s) ? s : n.Static[seg] = new();
    }

    /// <summary>Names a wildcard node; two parameter routes may not name the same position differently.</summary>
    private static Node Named(Node wildcard, string name, string? path)
    {
        if (path is not null && wildcard.Name.Length > 0 && wildcard.Name != name)
            throw new RuleGoException($"':{name}' in new path '{path}' conflicts with existing wildcard ':{wildcard.Name}'");
        wildcard.Name = name;
        return wildcard;
    }

    public (RouteHandler? Handler, Dictionary<string, string> Args, string[] Allowed) Match(string method, string path)
    {
        var args = new Dictionary<string, string>();
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var h = Find(_root, path.Length > 0 ? path[1..].Split('/') : [""], 0, method, args, allowed);
        return (h, args, [.. allowed]);
    }

    private static RouteHandler? Find(Node n, string[] segs, int i, string method, Dictionary<string, string> args, HashSet<string> allowed)
    {
        if (i == segs.Length) return Handler(n, method, allowed);
        if (n.Static.TryGetValue(segs[i], out var s) && Find(s, segs, i + 1, method, args, allowed) is { } a) return a;
        return FindParam(n, segs, i, method, args, allowed) ?? FindCatchAll(n, segs, i, method, allowed, args);
    }

    /// <summary>The node's handler for the method; when it has none, its other methods are recorded as allowed.</summary>
    private static RouteHandler? Handler(Node n, string method, HashSet<string> allowed)
    {
        if (n.Handlers.TryGetValue(method, out var h)) return h;
        allowed.UnionWith(n.Handlers.Keys);
        return null;
    }

    /// <summary>A non-empty segment binds the parameter, unbound again when the rest of the path does not match.</summary>
    private static RouteHandler? FindParam(Node n, string[] segs, int i, string method, Dictionary<string, string> args, HashSet<string> allowed)
    {
        if (n.Param is not { } p || segs[i].Length == 0) return null;
        args[p.Name] = segs[i];
        if (Find(p, segs, i + 1, method, args, allowed) is { } h) return h;
        args.Remove(p.Name);
        return null;
    }

    /// <summary>A catch-all binds the remaining segments, with a leading slash.</summary>
    private static RouteHandler? FindCatchAll(Node n, string[] segs, int i, string method, HashSet<string> allowed, Dictionary<string, string> args)
    {
        if (n.CatchAll is not { } c || Handler(c, method, allowed) is not { } h) return null;
        args[c.Name] = "/" + string.Join('/', segs[i..]);
        return h;
    }
}
