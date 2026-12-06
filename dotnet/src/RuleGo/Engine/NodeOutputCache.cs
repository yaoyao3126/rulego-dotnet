namespace RuleGo.Engine;

/// <summary>Keeps outputs of nodes that other nodes reference, for one message execution.</summary>
public sealed class NodeOutputCache
{
    private readonly ConcurrentDictionary<string, RuleMsg> _outputs = new();
    private readonly ConcurrentDictionary<string, bool> _cacheable = new();

    public void StoreNodeOutput(string nodeId, RuleMsg msg) { if (nodeId.Length > 0 && IsNodeCacheable(nodeId)) _outputs[nodeId] = msg.Copy(); }
    public void SetCacheableNodes(IEnumerable<string> ids) { foreach (var id in ids) _cacheable[id] = true; }
    public bool IsNodeCacheable(string id) => _cacheable.ContainsKey(id);
    public void AddCacheableNode(string id) => _cacheable[id] = true;
    public void RemoveCacheableNode(string id) => _cacheable.TryRemove(id, out _);
    public RuleMsg? GetNodeRuleMsg(string id) => _outputs.GetValueOrDefault(id);
    public bool HasOutputs => !_outputs.IsEmpty;
    public void Clear() { _outputs.Clear(); _cacheable.Clear(); }
}
