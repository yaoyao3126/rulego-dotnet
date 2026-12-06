namespace RuleGo.Engine;

public sealed class JsonParser : IParser
{
    public RuleChain DecodeRuleChain(string dsl) => GoJson.Deserialize<RuleChain>(dsl);
    public RuleNode DecodeRuleNode(string dsl) => GoJson.Deserialize<RuleNode>(dsl);
    public string EncodeRuleChain(RuleChain def) => GoJson.Serialize(def, indent: true);
    public string EncodeRuleNode(RuleNode def) => GoJson.Serialize(def, indent: true);
}
