namespace RuleGo.Types;

public static class RelationTypes
{
    public const string Success = "Success", Failure = "Failure", True = "True", False = "False", Stream = "Stream";
    /// <summary>Given to DoOnEnd by a node that stops to wait for an outside trigger; an empty relation means the same. Never used on a connection.</summary>
    public const string Suspend = "Suspend";
    public const string Default = "Default";
    public const string DefaultRelationTypeKey = "defaultRelationType";
}

public static class FlowTypes { public const string In = "IN", Out = "OUT", Log = "Log"; }

public static class ScriptTypes
{
    public const string All = "", Js = "Js", Lua = "Lua", Python = "Python", AiTool = "AiTool";
    public const string FuncSeparator = "#";
}

public static class Keys
{
    public const string Id = "id", Ts = "ts", Data = "data", Msg = "msg", Metadata = "metadata", MsgType = "msgType", DataType = "dataType";
    public const string CallbackOnRuleChainCompleted = "onRuleChainCompleted", CallbackOnNodeCompleted = "onNodeCompleted", CallbackDebug = "onDebug";
    public const string Global = "global", Vars = "vars", Secrets = "secrets", RuleChain = "ruleChain";
    public const string LogHandler = "logHandler", LogEvents = "logEvents", LogEventChainEnd = "chainEnd", MsgTypeLog = "log";
    public const string EndpointTypePrefix = "endpoint/", RefPrefix = "ref://", NamespaceSeparator = ":";
    public const string NodeTypeEnd = "end";
    public const string IsInitNetResource = "$initNetResource", ChainCtx = "$chainCtx", SelfDefinition = "$selfDefinition";
    public const string RuleChainDefinition = "$ruleChainDefinition", SessionKey = "sessionKey", SessionTtl = "sessionTTL";
    public const string StreamCompleted = "stream_completed", StreamStart = "stream_start", ValueTrue = "true";
    public const string DebugMode = "_debugMode", SkipTellNext = "_skipTellNext";
    public const string TriggerSource = "_triggerSource", TriggerSourceEndpoint = "endpoint";
    public const string AdditionalInfoRunLogMode = "runLogMode";
    public const string ErrorMsg = "errorMsg", FromChainId = "fromChainId", FromNodeId = "fromNodeId";
    public const string McpToolProvider = "mcp_tool_provider";
}

public static class RunLogModes { public const string Off = "off", Summary = "summary", Detail = "detail"; }

public static class ComponentKinds { public const string Dynamic = "dc", Native = "nc", Endpoint = "ec"; }

public enum ComponentType { Node, Chain, Endpoint }

public enum NodeStatus { None, Connected, Reconnecting, Disconnected }

public readonly record struct StatusInfo(NodeStatus Status, string Message = "");

public static class DataTypes { public const string Json = "JSON", Text = "TEXT", Binary = "BINARY"; }
