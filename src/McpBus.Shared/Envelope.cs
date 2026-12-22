using System.Text.Json.Serialization;

namespace McpBus.Shared;

/// <summary>统一响应信封：<c>{ok, data?, error?:{code,message,retryable}}</c>（设计 §8.2）。</summary>
public sealed record Envelope(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("data")] object? Data = null,
    [property: JsonPropertyName("error")] ApiError? Error = null)
{
    public static Envelope Success(object? data) => new(true, data, null);
    public static Envelope Fail(ApiError error) => new(false, null, error);
    public static Envelope Fail(string code, string message, bool retryable = false) =>
        new(false, null, new ApiError(code, message, retryable));
}

public sealed record ApiError(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("retryable")] bool Retryable = false);

/// <summary>错误码（设计 §8.2）；字符串与工具返回保持一致。</summary>
public static class ErrorCodes
{
    public const string WorkspaceUnknown = "WORKSPACE_UNKNOWN";
    public const string NoReadyTask = "NO_READY_TASK";
    public const string NoActiveRun = "NO_ACTIVE_RUN";
    public const string GateNotVerified = "GATE_NOT_VERIFIED";
    public const string StaleVerdict = "STALE_VERDICT";
    public const string QaBusy = "QA_BUSY";
    public const string QaTimeout = "QA_TIMEOUT";
    public const string QaError = "QA_ERROR";
    public const string QaUnavailable = "QA_UNAVAILABLE";
    public const string QaViolation = "QA_VIOLATION";
    public const string RunBlocked = "RUN_BLOCKED";
    public const string IdeOffline = "IDE_OFFLINE";
    public const string ConversationNotFound = "CONVERSATION_NOT_FOUND";
    public const string IssuesError = "ISSUES_ERROR";
    public const string RouteNoMatch = "ROUTE_NO_MATCH";
    public const string InvalidArgument = "INVALID_ARGUMENT";
    public const string Unauthorized = "UNAUTHORIZED";
}
