namespace RuleGo.Utils;

public interface IParentProvider { IReadOnlyList<RuleNodeId>? GetParentNodeIds(RuleNodeId id); }

/// <summary>Lowest common ancestors over the (possibly multi-parent) chain graph.</summary>
public sealed class LcaCalculator(IParentProvider provider)
{
    private readonly ConcurrentDictionary<RuleNodeId, RuleNodeId> _cache = new();

    public int CacheSize => _cache.Count;
    public void ClearCache() => _cache.Clear();

    public RuleNodeId? GetLca(RuleNodeId nodeId)
    {
        if (_cache.TryGetValue(nodeId, out var cached)) return cached;
        if (provider.GetParentNodeIds(nodeId) is not { Count: > 0 } parents) return null;
        var result = parents.Count == 1 ? SingleParent(parents[0]) : MultipleParents(parents);
        if (result is { } r) _cache[nodeId] = r;
        return result;
    }

    public RuleNodeId? GetLcaOfNodes(IReadOnlyList<RuleNodeId> nodeIds)
    {
        if (nodeIds.Count == 0) return null;
        if (nodeIds.Count == 1) return provider.GetParentNodeIds(nodeIds[0]) is { Count: > 0 } p ? p[0] : nodeIds[0];
        var sets = nodeIds.Select(n => new HashSet<RuleNodeId>(AncestorsByLevel(n).SelectMany(l => l)) { n }).ToList();
        var common = sets[0].Where(a => sets.Skip(1).All(s => s.Contains(a))).ToList();
        if (common.Count == 0) return null;
        foreach (var c in common)
            if (!common.Any(o => o != c && IsAncestor(c, o))) return c;
        return common[0];
    }

    private RuleNodeId SingleParent(RuleNodeId parent) => AncestorsByLevel(parent) is { Count: > 0 } levels ? levels[^1][0] : parent;

    private RuleNodeId? MultipleParents(IReadOnlyList<RuleNodeId> parents)
    {
        foreach (var c in parents)
            if (parents.All(n => n.Id == c.Id || IsAncestor(c, n))) return c;
        var levels = parents.Select(p =>
        {
            var m = new Dictionary<RuleNodeId, int> { [p] = 0 };
            foreach (var (i, level) in AncestorsByLevel(p).Index())
                foreach (var a in level) m[a] = i + 1;
            return m;
        }).ToList();
        RuleNodeId? best = null;
        var min = int.MaxValue;
        foreach (var a in levels[0].Keys)
        {
            if (!levels.TrueForAll(l => l.ContainsKey(a))) continue;
            var level = levels.Min(l => l[a]);
            if (level < min) (best, min) = (a, level);
        }
        return best;
    }

    private List<List<RuleNodeId>> AncestorsByLevel(RuleNodeId nodeId)
    {
        var result = new List<List<RuleNodeId>>();
        var visited = new HashSet<RuleNodeId> { nodeId };
        List<RuleNodeId> current = [nodeId];
        while (current.Count > 0)
        {
            var next = new List<RuleNodeId>();
            foreach (var n in current)
                foreach (var p in provider.GetParentNodeIds(n) ?? [])
                    if (visited.Add(p)) next.Add(p);
            if (next.Count > 0) result.Add(next);
            current = next;
        }
        return result;
    }

    /// <summary>True when <paramref name="ancestor"/> is a strict ancestor of <paramref name="descendant"/>; a node is not its own ancestor.</summary>
    public bool IsAncestor(RuleNodeId ancestor, RuleNodeId descendant) =>
        ancestor.Id != descendant.Id && AncestorsByLevel(descendant).Any(l => l.Any(a => a.Id == ancestor.Id));
}
