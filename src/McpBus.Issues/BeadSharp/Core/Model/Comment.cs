using System.Text.Json.Serialization;

namespace BeadSharp.Core.Model;

public sealed class Comment
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("issue_id")] public string IssueId { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";

    public Comment Clone() => (Comment)MemberwiseClone();
}

/// <summary>Append-only journal record, one line per mutation.</summary>
public sealed class BeadEvent
{
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("issue_id")] public string IssueId { get; set; } = "";
    [JsonPropertyName("actor")] public string Actor { get; set; } = "";
    [JsonPropertyName("payload")] public string Payload { get; set; } = "";
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";
}

/// <summary>One stored revision of an issue, produced by <c>history</c>.</summary>
public sealed class IssueRevision
{
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("actor")] public string Actor { get; set; } = "";
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("snapshot")] public string Snapshot { get; set; } = "";
}
