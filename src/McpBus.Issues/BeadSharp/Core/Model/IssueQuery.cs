using System.Text.Json.Serialization;

namespace BeadSharp.Core.Model;

/// <summary>Filter/sort/window for issue queries. Shared by CLI, server and store.</summary>
public sealed class IssueQuery
{
    [JsonPropertyName("statuses")] public List<string>? Statuses { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("exclude_types")] public List<string>? ExcludeTypes { get; set; }
    [JsonPropertyName("labels")] public List<string>? Labels { get; set; }
    [JsonPropertyName("label_any")] public List<string>? LabelAny { get; set; }
    [JsonPropertyName("exclude_labels")] public List<string>? ExcludeLabels { get; set; }
    [JsonPropertyName("no_labels")] public bool? NoLabels { get; set; }
    [JsonPropertyName("assignee")] public string? Assignee { get; set; }
    [JsonPropertyName("no_assignee")] public bool? NoAssignee { get; set; }
    [JsonPropertyName("priority")] public int? Priority { get; set; }
    [JsonPropertyName("priority_min")] public int? PriorityMin { get; set; }
    [JsonPropertyName("priority_max")] public int? PriorityMax { get; set; }
    [JsonPropertyName("parent")] public string? Parent { get; set; }
    [JsonPropertyName("no_parent")] public bool? NoParent { get; set; }
    [JsonPropertyName("ids")] public List<string>? Ids { get; set; }
    [JsonPropertyName("title_contains")] public string? TitleContains { get; set; }
    [JsonPropertyName("desc_contains")] public string? DescriptionContains { get; set; }
    [JsonPropertyName("notes_contains")] public string? NotesContains { get; set; }
    [JsonPropertyName("empty_description")] public bool? EmptyDescription { get; set; }
    [JsonPropertyName("external_ref")] public string? ExternalRef { get; set; }
    [JsonPropertyName("metadata_key")] public string? MetadataKey { get; set; }
    [JsonPropertyName("created_after")] public string? CreatedAfter { get; set; }
    [JsonPropertyName("created_before")] public string? CreatedBefore { get; set; }
    [JsonPropertyName("updated_after")] public string? UpdatedAfter { get; set; }
    [JsonPropertyName("updated_before")] public string? UpdatedBefore { get; set; }
    [JsonPropertyName("closed_after")] public string? ClosedAfter { get; set; }
    [JsonPropertyName("closed_before")] public string? ClosedBefore { get; set; }
    [JsonPropertyName("deferred")] public bool? Deferred { get; set; }
    [JsonPropertyName("overdue")] public bool? Overdue { get; set; }
    [JsonPropertyName("pinned")] public bool? Pinned { get; set; }
    [JsonPropertyName("no_pinned")] public bool? NoPinned { get; set; }
    [JsonPropertyName("ready")] public bool? Ready { get; set; }
    [JsonPropertyName("blocked")] public bool? Blocked { get; set; }
    [JsonPropertyName("all")] public bool All { get; set; }
    [JsonPropertyName("include_ephemeral")] public bool IncludeEphemeral { get; set; }
    [JsonPropertyName("include_templates")] public bool IncludeTemplates { get; set; }
    [JsonPropertyName("closed_shown")] public bool? IncludeClosed { get; set; }
    [JsonPropertyName("sort")] public string? Sort { get; set; }
    [JsonPropertyName("reverse")] public bool Reverse { get; set; }
    [JsonPropertyName("limit")] public int Limit { get; set; } = 50;
    [JsonPropertyName("offset")] public int Offset { get; set; }
    [JsonPropertyName("include_comments")] public bool IncludeComments { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }

    public IssueQuery Clone() => (IssueQuery)MemberwiseClone();

    public static IssueQuery ById(string id) => new() { Ids = [id], Limit = 1, All = true, IncludeClosed = true };
}
