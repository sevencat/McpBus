using System.Text.Json.Serialization;
using BeadSharp.Core.Model;

namespace BeadSharp.Core.Json;

/// <summary>Body of <c>POST /v1/session</c>: the same account the CLI uses over HTTP Basic.</summary>
public sealed class WebSessionRequest
{
    [JsonPropertyName("user")] public string User { get; set; } = "";
    [JsonPropertyName("password")] public string Password { get; set; } = "";
}

/// <summary>Login state for the web UI (<c>POST/GET /v1/session</c>).</summary>
public sealed class WebSessionDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("user")] public string User { get; set; } = "";
    [JsonPropertyName("open")] public bool Open { get; set; }
    [JsonPropertyName("projects")] public List<string> Projects { get; set; } = new();
    [JsonPropertyName("error")] public string? Error { get; set; }
}

/// <summary>Everything the tree panel needs: one flat issue list, parents resolved from dependencies.</summary>
public sealed class WebBoardDto
{
    [JsonPropertyName("issues")] public List<Issue> Issues { get; set; } = new();
    [JsonPropertyName("total")] public int Total { get; set; }
    [JsonPropertyName("version")] public string Version { get; set; } = "";
}

/// <summary>Right-hand detail panel: issue, comments and the recorded revisions.</summary>
public sealed class WebIssueDetailDto
{
    [JsonPropertyName("issue")] public Issue? Issue { get; set; }
    [JsonPropertyName("comments")] public List<Comment> Comments { get; set; } = new();
    [JsonPropertyName("history")] public List<HistoryEntry> History { get; set; } = new();
    [JsonPropertyName("children")] public List<Issue> Children { get; set; } = new();
}

/// <summary>One project as shown in the header selector.</summary>
public sealed class WebProjectDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("database")] public string Database { get; set; } = "";
    [JsonPropertyName("issues")] public int Issues { get; set; }
}

public sealed class WebProjectsDto
{
    [JsonPropertyName("projects")] public List<WebProjectDto> Projects { get; set; } = new();
}

public sealed class WebCommentRequest
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";
}

/// <summary>Body of <c>POST /v1/ui/issues</c>; mapped onto <see cref="CreateRequest"/> by the server.</summary>
public sealed class WebCreateRequest
{
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("priority")] public int? Priority { get; set; }
    [JsonPropertyName("assignee")] public string? Assignee { get; set; }
    [JsonPropertyName("parent")] public string? Parent { get; set; }
    [JsonPropertyName("labels")] public List<string>? Labels { get; set; }

    public CreateRequest ToCreateRequest() => new()
    {
        Title = Title,
        Description = Description,
        Type = Type,
        Priority = Priority,
        Assignee = Assignee,
        Parent = Parent,
        Labels = Labels ?? new List<string>()
    };
}

public sealed class WebCloseRequest
{
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

public sealed class WebOkDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; } = true;
    [JsonPropertyName("error")] public string? Error { get; set; }
}
