using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpBus.Shared;

/// <summary>
/// 阻塞项（审批 / 提问 / 报错）流转与自动放行（设计 §6.6 / §10.3）：
/// 默认全部人工处理；auto_approve 默认关闭，仅显式白名单中的只读命令/工具可自动放行，写操作永不默认放行。
/// </summary>
public sealed class BlockerService
{
    public const string AutoApproveKey = "auto_approve.rules";
    public const string PermissionKind = "permission";
    public const string QuestionKind = "question";
    public const string ErrorKind = "error";

    private static readonly string[] DenyMarkers =
    [
        "git commit", "git push", "git merge", "git rebase", "git reset", "git clean", "git checkout",
        "rm ", "del ", "rd /", "rmdir", "move ", "copy ", "mv ", "cp ", ">", ">>", "sudo",
        "dotnet build", "dotnet publish", "dotnet clean", "npm install", "yarn add", "pip install",
        "write_file", "edit_file", "delete_file", "apply_patch", "replace_in_file"
    ];

    private readonly McpBusStore _store;
    private readonly AlertHub _alerts;

    /// <summary>自动放行时把 permission/respond 发回 IDE；返回 true 表示 IDE 已接受。</summary>
    public Func<BlockerDto, string, Task<bool>>? AutoApproveSink { get; set; }

    public BlockerService(McpBusStore store, AlertHub alerts)
    {
        _store = store;
        _alerts = alerts;
    }

    public AutoApproveRules GetRules()
    {
        var raw = _store.GetSetting(AutoApproveKey);
        if (string.IsNullOrWhiteSpace(raw)) return new AutoApproveRules();
        try
        {
            return JsonSerializer.Deserialize<AutoApproveRules>(raw) ?? new AutoApproveRules();
        }
        catch (JsonException)
        {
            return new AutoApproveRules();
        }
    }

    public void SetRules(AutoApproveRules rules)
    {
        _store.SetSetting(AutoApproveKey, JsonSerializer.Serialize(rules));
    }

    public List<BlockerDto> Active(string? workspace = null, int? instancePid = null,
        bool includeResolved = false, int limit = 100) =>
        [.. _store.ListBlockers(workspace, includeResolved, limit)
            .Where(b => instancePid is null || b.InstancePid == instancePid.Value)];

    public int ActiveCount(string? workspace = null) => _store.CountActiveBlockers(workspace);

    public bool HasActiveForWorkspace(string? workspace = null) => _store.HasActiveBlockers(workspace);

    public bool HasActiveForConversation(string conversationId) =>
        _store.HasActiveBlockerForConversation(conversationId);

    public bool Resolve(string requestId, string resolution, string? optionId = null)
    {
        var ok = _store.ResolveBlocker(requestId, resolution, optionId);
        if (ok) _alerts.Publish("blocker.resolved", new { requestId, resolution });
        return ok;
    }

    /// <summary>解析 IDE 推来的 conversation/state（或 conversation/messages 的 snapshot.state），落成 Blocker。</summary>
    public async Task<List<BlockerDto>> IngestStateAsync(int instancePid, string conversationId,
        JsonNode? payload, string? workspace = null)
    {
        if (payload is not JsonObject root) return [];
        var state = root["state"] as JsonObject
            ?? root["snapshot"]?["state"] as JsonObject
            ?? root;
        var rules = GetRules();
        var produced = new List<BlockerDto>();
        var now = DateTimeOffset.UtcNow.ToString("O");

        if (state["pendingPermissions"] is JsonArray permissions)
        {
            foreach (var item in permissions)
            {
                if (item is not JsonObject card) continue;
                var requestId = card["requestId"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(requestId)) continue;

                var detail = card["detail"]?.GetValue<string>()
                    ?? card["command"]?.GetValue<string>()
                    ?? card["title"]?.GetValue<string>()
                    ?? "需要确认";
                var tool = card["tool"]?.GetValue<string>() ?? GuessTool(detail);
                var allowOption = FindAllowOption(card["options"] as JsonArray);

                var blocker = new BlockerDto
                {
                    Kind = PermissionKind, InstancePid = instancePid, ConversationId = conversationId,
                    RequestId = requestId, Tool = tool, Detail = detail, Text = card["title"]?.GetValue<string>() ?? detail,
                    Workspace = workspace ?? "", Status = "pending", CreatedAt = now
                };

                if (ShouldAutoApprove(rules, tool, detail, allowOption))
                {
                    blocker.Status = "auto_approved";
                    blocker.Resolution = "auto_approve";
                    blocker.OptionId = allowOption;
                    blocker.ResolvedAt = now;
                    _store.UpsertBlocker(blocker);
                    var accepted = AutoApproveSink is not null
                        ? await AutoApproveSink(blocker, allowOption).ConfigureAwait(false)
                        : false;
                    _store.AppendAudit($"permission:auto_approve:{tool}", accepted,
                        accepted ? null : "auto_approve 已匹配但未成功送达 IDE",
                        conversationId, workspace);
                    if (!accepted)
                    {
                        blocker.Status = "pending";
                        blocker.Resolution = "";
                        blocker.ResolvedAt = "";
                        _store.UpsertBlocker(blocker);
                        _alerts.Publish("blocker.permission", blocker);
                    }
                }
                else
                {
                    _store.UpsertBlocker(blocker);
                    _alerts.Publish("blocker.permission", blocker);
                }
                produced.Add(blocker);
            }
        }

        if (state["pendingQuestion"] is JsonObject question)
        {
            var requestId = question["requestId"]?.GetValue<string>() ?? "";
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                var blocker = new BlockerDto
                {
                    Kind = QuestionKind, InstancePid = instancePid, ConversationId = conversationId,
                    RequestId = requestId, Tool = "question",
                    Text = question["title"]?.GetValue<string>() ?? "需要回答问题",
                    Detail = question["questions"]?.ToJsonString() ?? "",
                    Workspace = workspace ?? "", Status = "pending", CreatedAt = now
                };
                _store.UpsertBlocker(blocker);
                _alerts.Publish("blocker.question", blocker);
                produced.Add(blocker);
            }
        }

        if (state["error"] is JsonNode errorNode && errorNode.GetValueKind() != JsonValueKind.Null)
        {
            var text = ParseError(errorNode);
            if (!string.IsNullOrWhiteSpace(text))
            {
                var existing = _store.ListBlockers(workspace, includeResolved: false)
                    .FirstOrDefault(b => b.Kind == ErrorKind && b.ConversationId == conversationId);
                var blocker = existing ?? new BlockerDto
                {
                    Kind = ErrorKind, InstancePid = instancePid, ConversationId = conversationId,
                    Workspace = workspace ?? "", Status = "pending", CreatedAt = now
                };
                blocker.Text = text;
                blocker.Detail = text.Contains("context", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("上下文", StringComparison.Ordinal)
                    ? "上下文超限：建议压缩上下文或新开会话"
                    : text;
                _store.UpsertBlocker(blocker);
                if (existing is null) _alerts.Publish("blocker.error", blocker);
                produced.Add(blocker);
            }
        }

        return produced;
    }

    /// <summary>白名单判定：必须显式启用且在白名单中，且不含任何写操作特征。</summary>
    public static bool ShouldAutoApprove(AutoApproveRules rules, string tool, string detail, string allowOptionId)
    {
        if (!rules.Enabled || string.IsNullOrWhiteSpace(allowOptionId)) return false;
        var combined = $"{tool} {detail}";
        if (HasWriteMarker(combined)) return false;
        if (!string.IsNullOrWhiteSpace(tool) &&
            rules.Tools.Any(t => string.Equals(t.Trim(), tool.Trim(), StringComparison.OrdinalIgnoreCase)))
            return true;
        var normalized = detail.Trim();
        if (string.IsNullOrEmpty(normalized)) return false;
        return rules.Commands.Any(cmd =>
        {
            var c = cmd.Trim();
            if (c.Length == 0) return false;
            if (!normalized.StartsWith(c, StringComparison.OrdinalIgnoreCase)) return false;
            var rest = normalized[c.Length..];
            return rest.Length == 0 || char.IsWhiteSpace(rest[0]);
        });
    }

    private static bool HasWriteMarker(string text)
    {
        var normalized = " " + text.ToLowerInvariant().Replace('\r', ' ').Replace('\n', ' ');
        return DenyMarkers.Any(m => normalized.Contains(m, StringComparison.Ordinal));
    }

    private static string GuessTool(string detail)
    {
        var d = detail.TrimStart();
        if (d.StartsWith("dotnet ", StringComparison.OrdinalIgnoreCase) ||
            d.StartsWith("git status", StringComparison.OrdinalIgnoreCase) ||
            d.StartsWith("git diff", StringComparison.OrdinalIgnoreCase) ||
            d.StartsWith("bds ", StringComparison.OrdinalIgnoreCase)) return "command";
        if (d.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            d.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "url";
        return "tool";
    }

    private static string FindAllowOption(JsonArray? options)
    {
        if (options is null) return "";
        foreach (var item in options)
        {
            if (item is not JsonObject o) continue;
            var id = o["id"]?.GetValue<string>() ?? "";
            var label = o["label"]?.GetValue<string>() ?? "";
            var kind = o["kind"]?.GetValue<string>() ?? "";
            var text = $"{id} {label} {kind}".ToLowerInvariant();
            if (text.Contains("deny") || text.Contains("reject") || text.Contains("拒绝")) continue;
            if (text.Contains("allow") || text.Contains("approve") || text.Contains("yes") ||
                text.Contains("允许") || text.Contains("同意")) return id;
        }
        return "";
    }

    private static string ParseError(JsonNode node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var msg)) return msg;
        if (node is JsonObject obj)
        {
            var message = obj["message"]?.GetValue<string>() ?? "";
            var code = obj["code"]?.ToString() ?? "";
            return string.IsNullOrEmpty(code) ? message : $"{message}（code {code}）";
        }
        return node.ToJsonString();
    }
}
