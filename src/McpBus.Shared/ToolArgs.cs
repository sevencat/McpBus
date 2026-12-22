using System.Text.Json.Serialization;
using McpBus.Issues;
namespace McpBus.Shared;

/// <summary>工具入参 DTO（Proxy 与 Server 的 <c>/mcp</c> 共用）。</summary>
public sealed class NextTaskArgs
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; set; }
    [JsonPropertyName("conversationId")] public string? ConversationId { get; set; }
}

public sealed class ShowTaskArgs
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; set; }
    [JsonPropertyName("issueId")] public string? IssueId { get; set; }
}

public sealed class DelegateTestingArgs
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; set; }
    [JsonPropertyName("featureSummary")] public string? FeatureSummary { get; set; }
    [JsonPropertyName("changedFiles")] public List<string>? ChangedFiles { get; set; }
    [JsonPropertyName("conversationId")] public string? ConversationId { get; set; }
    [JsonPropertyName("issueId")] public string? IssueId { get; set; }
}

public sealed class CloseTaskArgs
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; set; }
    [JsonPropertyName("issueId")] public string? IssueId { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("conversationId")] public string? ConversationId { get; set; }
}

public sealed class CreateTaskArgs
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("priority")] public int? Priority { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("parentId")] public string? ParentId { get; set; }
    [JsonPropertyName("dependsOn")] public List<string>? DependsOn { get; set; }
}

public sealed class AddCommentArgs
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; set; }
    [JsonPropertyName("issueId")] public string? IssueId { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
}

public sealed class StatusArgs
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; set; }
}

