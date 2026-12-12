using RuleGo.Engine;
using RuleGo.Endpoints;
namespace RuleGo.AI;

/// <summary>
/// Registers the AI module (Go: importing rulego-components-ai/all): the ai/* nodes, the builtin agent tools, the MCP server
/// endpoint and the openaiStreamingResponse processor. Safe to call more than once.
/// </summary>
public static class AiComponents
{
    private static readonly Lock Gate = new();
    private static bool _done;

    public static IReadOnlyList<INode> Nodes() =>
    [
        new Action.TextGenerateNode(), new Action.GenerateImageNode(), new Agent.ReactAgentNode(), new Intent.IntentNode(),
        new Intent.LocalIntentNode(), new Jev.JevNode(), new Jev.JevFilterNode(), new Mcp.McpClientNode(),
    ];

    public static void Register(RuleComponentRegistry? registry = null, EndpointRegistry? endpoints = null)
    {
        lock (Gate)
        {
            if (_done && registry is null && endpoints is null) return;
            var r = registry ?? RuleComponentRegistry.Default;
            foreach (var n in Nodes())
            {
                try { r.Register(n); }
                catch (RuleGoException) { }
            }
            try { (endpoints ?? EndpointRegistry.Default).Register(new Endpoints.McpServerEndpoint()); }
            catch (RuleGoException) { }
            Tools.Builtin.BashTool.RegisterDefault();
            Tools.Builtin.ReadTool.RegisterDefault();
            Tools.Builtin.WriteTool.RegisterDefault();
            Tools.Builtin.EditTool.RegisterDefault();
            Tools.Builtin.GlobTool.RegisterDefault();
            Tools.Builtin.GrepTool.RegisterDefault();
            Tools.Builtin.SkillTool.RegisterDefault();
            Mcp.McpTools.RegisterDefault();
            Tools.Browser.BrowserUseTool.RegisterDefault();
            Processors.OpenAiStreaming.Register();
            _done = true;
        }
    }
}
