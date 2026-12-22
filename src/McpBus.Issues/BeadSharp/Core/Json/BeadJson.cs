using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BeadSharp.Core.Model;

namespace BeadSharp.Core.Json;

public sealed class ErrorDto
{
    [JsonPropertyName("error")] public string Error { get; set; } = "";
    [JsonPropertyName("code")] public string Code { get; set; } = "error";
}

public sealed class CountResult
{
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("groups")] public List<CountBucket>? Groups { get; set; }
}

public sealed class ConfigValueDto
{
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("value")] public string Value { get; set; } = "";
}

public sealed class ListConfigDto
{
    [JsonPropertyName("config")] public Dictionary<string, string> Config { get; set; } = new();
}

public sealed class VersionDto
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("bd_compat")] public string BdCompat { get; set; } = "";
}

/// <summary>
/// One status as bd reports it in <c>statuses --json</c>. The category is what clients group by
/// (kanban columns, "is this done?"), so it has to be present, not inferred from the name.
/// </summary>
public sealed class StatusDefDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "active";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("icon")] public string Icon { get; set; } = "○";
}

/// <summary>One issue type as bd reports it in <c>types --json</c>.</summary>
public sealed class TypeDefDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
}

public sealed class StatusesDto
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("built_in_statuses")] public List<StatusDefDto> BuiltIn { get; set; } = new();
    [JsonPropertyName("custom_statuses")] public List<StatusDefDto> Custom { get; set; } = new();
    [JsonPropertyName("statuses")] public List<StatusDefDto> All { get; set; } = new();
}

public sealed class TypesDto
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("core_types")] public List<TypeDefDto> Core { get; set; } = new();
    [JsonPropertyName("custom_types")] public List<TypeDefDto> Custom { get; set; } = new();
    [JsonPropertyName("system_types")] public List<TypeDefDto> System { get; set; } = new();
    [JsonPropertyName("types")] public List<TypeDefDto> All { get; set; } = new();
}

public sealed class RpcRequest
{
    [JsonPropertyName("op")] public string Op { get; set; } = "";
    [JsonPropertyName("project")] public string Project { get; set; } = "";
    [JsonPropertyName("args")] public JsonElement Args { get; set; }
}

public sealed class RpcResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("result")] public JsonElement? Result { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Issue))]
[JsonSerializable(typeof(List<Issue>))]
[JsonSerializable(typeof(Dependency))]
[JsonSerializable(typeof(List<Dependency>))]
[JsonSerializable(typeof(Comment))]
[JsonSerializable(typeof(List<Comment>))]
[JsonSerializable(typeof(BeadEvent))]
[JsonSerializable(typeof(List<BeadEvent>))]
[JsonSerializable(typeof(IssueRevision))]
[JsonSerializable(typeof(List<IssueRevision>))]
[JsonSerializable(typeof(IssueQuery))]
[JsonSerializable(typeof(CreateRequest))]
[JsonSerializable(typeof(UpdateRequest))]
[JsonSerializable(typeof(StatsResult))]
[JsonSerializable(typeof(StatsSummary))]
[JsonSerializable(typeof(ContextResult))]
[JsonSerializable(typeof(CountResult))]
[JsonSerializable(typeof(CountBucket))]
[JsonSerializable(typeof(ConfigValueDto))]
[JsonSerializable(typeof(ListConfigDto))]
[JsonSerializable(typeof(VersionDto))]
[JsonSerializable(typeof(StatusesDto))]
[JsonSerializable(typeof(TypesDto))]
[JsonSerializable(typeof(StatusDefDto))]
[JsonSerializable(typeof(List<StatusDefDto>))]
[JsonSerializable(typeof(TypeDefDto))]
[JsonSerializable(typeof(List<TypeDefDto>))]
[JsonSerializable(typeof(ErrorDto))]
[JsonSerializable(typeof(HistoryEntry))]
[JsonSerializable(typeof(List<HistoryEntry>))]
[JsonSerializable(typeof(AgentSnippetDto))]
[JsonSerializable(typeof(AgentRecipeDto))]
[JsonSerializable(typeof(List<AgentRecipeDto>))]
[JsonSerializable(typeof(Auth.UsersFile))]
[JsonSerializable(typeof(Auth.UserRecord))]
[JsonSerializable(typeof(List<Auth.UserRecord>))]
[JsonSerializable(typeof(RpcRequest))]
[JsonSerializable(typeof(RpcResponse))]
[JsonSerializable(typeof(WebSessionRequest))]
[JsonSerializable(typeof(WebSessionDto))]
[JsonSerializable(typeof(WebBoardDto))]
[JsonSerializable(typeof(WebIssueDetailDto))]
[JsonSerializable(typeof(WebProjectDto))]
[JsonSerializable(typeof(WebProjectsDto))]
[JsonSerializable(typeof(WebCommentRequest))]
[JsonSerializable(typeof(WebCreateRequest))]
[JsonSerializable(typeof(WebCloseRequest))]
[JsonSerializable(typeof(WebOkDto))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(EmptyArg))]
[JsonSerializable(typeof(IdArg))]
[JsonSerializable(typeof(IdListArg))]
[JsonSerializable(typeof(KeyValueArg))]
[JsonSerializable(typeof(DependencyQueryArg))]
[JsonSerializable(typeof(DependencyRemoveArg))]
[JsonSerializable(typeof(LabelListArg))]
[JsonSerializable(typeof(LabelArg))]
[JsonSerializable(typeof(IssueIdArg))]
[JsonSerializable(typeof(EventsQueryArg))]
[JsonSerializable(typeof(RevisionAppendArg))]
[JsonSerializable(typeof(RevisionQueryArg))]
[JsonSerializable(typeof(SqlArg))]
[JsonSerializable(typeof(RawRowArg))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(long?))]
[JsonSerializable(typeof(bool?))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(List<Dictionary<string, string>>))]
public partial class BeadJsonContext : JsonSerializerContext
{
}

public static class BeadJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        };
        options.TypeInfoResolverChain.Insert(0, BeadJsonContext.Default);
        options.MakeReadOnly();
        return options;
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Info<T>());

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize(json, Info<T>());

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Info<T>());

    public static T? FromElement<T>(JsonElement element) => element.Deserialize(Info<T>());

    /// <summary>Source-generated metadata for <typeparamref name="T"/>; never reflection based.</summary>
    public static JsonTypeInfo<T> Info<T>() =>
        (JsonTypeInfo<T>)(BeadJsonContext.Default.GetTypeInfo(typeof(T))
                          ?? throw new InvalidOperationException($"type {typeof(T)} is not registered in BeadJsonContext"));
}
