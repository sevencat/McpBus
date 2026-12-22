using System.Text.Json;

namespace McpBus.Shared;

/// <summary>工具参数解析（反序列化失败按空对象处理，由业务层报参数缺失）。</summary>
public static class Arg
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static T Parse<T>(JsonElement? element) where T : new()
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object) return new T();
        try
        {
            return element.Value.Deserialize<T>(Options) ?? new T();
        }
        catch (JsonException)
        {
            return new T();
        }
    }

    public static NextTaskArgs NextTask(JsonElement? e) => Parse<NextTaskArgs>(e);
    public static ShowTaskArgs ShowTask(JsonElement? e) => Parse<ShowTaskArgs>(e);
    public static DelegateTestingArgs Delegate(JsonElement? e) => Parse<DelegateTestingArgs>(e);
    public static CloseTaskArgs Close(JsonElement? e) => Parse<CloseTaskArgs>(e);
    public static CreateTaskArgs Create(JsonElement? e) => Parse<CreateTaskArgs>(e);
    public static AddCommentArgs Comment(JsonElement? e) => Parse<AddCommentArgs>(e);
    public static StatusArgs Status(JsonElement? e) => Parse<StatusArgs>(e);
}
