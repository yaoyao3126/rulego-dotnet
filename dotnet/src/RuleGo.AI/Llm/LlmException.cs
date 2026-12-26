using System.Net;
namespace RuleGo.AI.Llm;

/// <summary>A model service failure. <see cref="Status"/> is the HTTP status, 0 for transport errors.</summary>
public class LlmException(string message, int status = 0, Exception? inner = null) : RuleGoException(message, inner)
{
    public int Status { get; } = status;

    /// <summary>Transport errors, timeouts, 429 and 5xx are worth retrying; other 4xx are not.</summary>
    public bool Retryable => Status == 0 || Status == (int)HttpStatusCode.TooManyRequests || Status >= 500;

    /// <summary>A 4xx that may be about what was sent: not one about the key, the address, the rate or a timeout.</summary>
    public bool RejectsContent => Status is >= 400 and < 500 and not (401 or 403 or 404 or 408 or 429);

    /// <summary>Whether an exception from a model call may succeed when repeated (Go agent.IsRetryableError).</summary>
    public static bool IsRetryable(Exception e) => e switch
    {
        LlmException l => l.Retryable,
        AgentException a => a.Retryable || a.Code is AgentErrorCode.LlmRateLimit or AgentErrorCode.LlmTimeout or AgentErrorCode.ServiceUnavailable,
        HttpRequestException or IOException or TimeoutException => true,
        TaskCanceledException { InnerException: TimeoutException } => true,
        _ => e.Message.Contains("rate limit", StringComparison.Ordinal) || e.Message.Contains("Too Many Requests", StringComparison.Ordinal)
            || e.Message.Contains("timeout", StringComparison.Ordinal) || e.Message.Contains("unexpected EOF", StringComparison.Ordinal),
    };
}

public enum AgentErrorCode
{
    Success = 0,
    InvalidInput = 10001, MissingParameter = 10002, InvalidFormat = 10003, EmptyInput = 10004, InvalidConfig = 10005,
    LlmCallFailed = 20001, LlmTimeout = 20002, LlmRateLimit = 20003, LlmInvalidResponse = 20004, LlmContextTooLong = 20005, LlmNotAvailable = 20006,
    ToolNotFound = 30001, ToolExecutionFail = 30002, ToolTimeout = 30003, ToolInvalidInput = 30004, ToolNotRegistered = 30005,
    StorageConnectFail = 40001, StorageQueryFail = 40002, StorageWriteFail = 40003, StorageNotFound = 40004,
    InternalError = 50001, NotImplemented = 50002, ServiceUnavailable = 50003, UnknownError = 50004,
}

/// <summary>A structured agent error (Go errors.AgentError): "[code/Name] message: cause".</summary>
public sealed class AgentException(AgentErrorCode code, string message, Exception? cause = null, bool retryable = false)
    : RuleGoException(cause is null ? $"[{(int)code}/{code}] {message}" : $"[{(int)code}/{code}] {message}: {cause.Message}", cause)
{
    public AgentErrorCode Code { get; } = code;
    public string Detail { get; } = message;
    public bool Retryable { get; } = retryable;

    public static AgentErrorCode CodeOf(Exception e) => e is AgentException a ? a.Code : e.InnerException is { } i ? CodeOf(i) : AgentErrorCode.UnknownError;
}
