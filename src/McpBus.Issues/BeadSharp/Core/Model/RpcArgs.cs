using System.Text.Json.Serialization;

namespace BeadSharp.Core.Model;

public sealed class EmptyArg
{
}

public sealed class IdArg
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
}

public sealed class IdListArg
{
    [JsonPropertyName("ids")] public List<string> Ids { get; set; } = new();
}

public sealed class KeyValueArg
{
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("value")] public string Value { get; set; } = "";
}

public sealed class DependencyQueryArg
{
    [JsonPropertyName("issue_id")] public string? IssueId { get; set; }
    [JsonPropertyName("depends_on_id")] public string? DependsOnId { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
}

public sealed class DependencyRemoveArg
{
    [JsonPropertyName("issue_id")] public string IssueId { get; set; } = "";
    [JsonPropertyName("depends_on_id")] public string DependsOnId { get; set; } = "";
    [JsonPropertyName("type")] public string? Type { get; set; }
}

public sealed class LabelListArg
{
    [JsonPropertyName("issue_id")] public string IssueId { get; set; } = "";
    [JsonPropertyName("labels")] public List<string> Labels { get; set; } = new();
}

public sealed class LabelArg
{
    [JsonPropertyName("issue_id")] public string IssueId { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
}

public sealed class IssueIdArg
{
    [JsonPropertyName("issue_id")] public string? IssueId { get; set; }
}

public sealed class EventsQueryArg
{
    [JsonPropertyName("since")] public long Since { get; set; }
    [JsonPropertyName("limit")] public int Limit { get; set; }
}

public sealed class RevisionAppendArg
{
    [JsonPropertyName("issue_id")] public string IssueId { get; set; } = "";
    [JsonPropertyName("actor")] public string Actor { get; set; } = "";
    [JsonPropertyName("snapshot")] public string Snapshot { get; set; } = "";
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";
}

public sealed class RevisionQueryArg
{
    [JsonPropertyName("issue_id")] public string IssueId { get; set; } = "";
    [JsonPropertyName("limit")] public int Limit { get; set; }
}

public sealed class SqlArg
{
    [JsonPropertyName("sql")] public string Sql { get; set; } = "";
}

public sealed class RawRowArg
{
    [JsonPropertyName("rows")] public List<Dictionary<string, string>> Rows { get; set; } = new();
}
