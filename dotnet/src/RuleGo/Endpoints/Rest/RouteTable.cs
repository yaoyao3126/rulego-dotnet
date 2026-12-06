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
            if (seg.StartsWith(':')) { n = n.Param ??= new(); if (n.Name.Length > 0 && n.Name != seg[1..]) throw new RuleGoException($"'{seg}' in new path '{path}' conflicts with existing wildcard ':{n.Name}'"); n.Name = seg[1..]; }
            else if (seg.StartsWith('*')) { n = n.CatchAll ??= new(); n.Name = seg[1..]; break; }
            else n = n.Static.TryGetValue(seg, out var s) ? s : n.Static[seg] = new();
        }
        if (!n.Handlers.TryAdd(method, handler)) throw new RuleGoException($"a handle is already registered for path '{path}'");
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
        if (i == segs.Length)
        {
            if (n.Handlers.TryGetValue(method, out var h)) return h;
            allowed.UnionWith(n.Handlers.Keys);
            return null;
        }
        if (n.Static.TryGetValue(segs[i], out var s) && Find(s, segs, i + 1, method, args, allowed) is { } a) return a;
        if (n.Param is { } p && segs[i].Length > 0)
        {
            args[p.Name] = segs[i];
            if (Find(p, segs, i + 1, method, args, allowed) is { } b) return b;
            args.Remove(p.Name);
        }
        if (n.CatchAll is { } c)
        {
            if (c.Handlers.TryGetValue(method, out var h)) { args[c.Name] = "/" + string.Join('/', segs[i..]); return h; }
            allowed.UnionWith(c.Handlers.Keys);
        }
        return null;
    }
}
