using System.Text.Json.Serialization;

namespace BeadSharp.Core.Model;

/// <summary>Directed edge: <see cref="IssueId"/> depends on <see cref="DependsOnId"/>.</summary>
public sealed class Dependency
{
    [JsonPropertyName("issue_id")] public string IssueId { get; set; } = "";
    [JsonPropertyName("depends_on_id")] public string DependsOnId { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = DepTypes.Blocks;
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("created_by")] public string CreatedBy { get; set; } = "";
    [JsonPropertyName("metadata")] public string Metadata { get; set; } = "";

    public Dependency Clone() => (Dependency)MemberwiseClone();
}

public static class DepTypes
{
    public const string Blocks = "blocks";
    public const string ParentChild = "parent-child";
    public const string Related = "related";
    public const string DiscoveredFrom = "discovered-from";
    public const string ConditionalBlocks = "conditional-blocks";
    public const string WaitsFor = "waits-for";
    public const string RelatesTo = "relates-to";
    public const string Duplicates = "duplicates";
    public const string Supersedes = "supersedes";
    public const string Tracks = "tracks";
    public const string Until = "until";
    public const string CausedBy = "caused-by";
    public const string Validates = "validates";

    public static readonly string[] All =
    [
        Blocks, ParentChild, ConditionalBlocks, WaitsFor, Related, DiscoveredFrom,
        "replies-to", RelatesTo, Duplicates, Supersedes, "authored-by", "assigned-to",
        "approved-by", "attests", Tracks, Until, CausedBy, Validates, "delegated-from"
    ];

    /// <summary>Edge types that keep the source issue out of <c>ready</c> until the target closes.</summary>
    public static readonly string[] Blocking = [Blocks, ConditionalBlocks, WaitsFor];

    public static string Normalize(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return Blocks;
        var t = type.Trim().ToLowerInvariant().Replace('_', '-');
        return t switch
        {
            "blocked-by" or "depends-on" or "dependson" or "block" or "blocker" => Blocks,
            "parent" or "parentchild" or "parent/child" or "child" => ParentChild,
            "relate" or "relates" or "relates-to" or "related" => Related,
            "discovered" or "discovered-from" or "discoveredfrom" => DiscoveredFrom,
            "duplicate" => Duplicates,
            "supersede" => Supersedes,
            "track" => Tracks,
            _ => t
        };
    }

    public static bool IsBlocking(string type) =>
        Blocking.Contains(type, StringComparer.OrdinalIgnoreCase);

    public static bool IsKnown(string type) =>
        All.Contains(type, StringComparer.OrdinalIgnoreCase);
}
