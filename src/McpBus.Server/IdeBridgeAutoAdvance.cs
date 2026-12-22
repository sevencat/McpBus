using System.Text.Json.Nodes;
using McpBus.Shared;

namespace McpBus.Server;

/// <summary>
/// 把 M6 <see cref="IdeBridgeHub"/> 上报的 IDE 实例/会话/消息事件适配为 <see cref="IAutoAdvanceIde"/>（设计 §6.5 / §8.6）：
/// 自动推进从 Hub 快照读取会话状态，经 <c>prompt/submit</c> 下发任务指令；
/// 远程形态下由 Proxy --ide-bridge 轮询请求落到本机 IDE，不直接连命名管道。
/// </summary>
public sealed class IdeBridgeAutoAdvance(IdeBridgeHub hub, TimeProvider? timeProvider = null) : IAutoAdvanceIde
{
    private readonly IdeBridgeHub _hub = hub;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public IReadOnlyList<IdeSessionSnapshot> SnapshotSessions()
    {
        var instances = _hub.Instances().Where(i => i.Alive && !string.IsNullOrWhiteSpace(i.Cwd))
            .ToDictionary(i => i.Pid);
        if (instances.Count == 0) return [];

        var lastEventAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var evt in _hub.Events(null, 200))
        {
            if (string.IsNullOrEmpty(evt.ConversationId)) continue;
            if (!DateTimeOffset.TryParse(evt.Ts, out var ts)) ts = DateTimeOffset.UtcNow;
            var key = Key(evt.InstancePid, evt.ConversationId);
            if (!lastEventAt.TryGetValue(key, out var prev) || ts > prev) lastEventAt[key] = ts;
        }

        var result = new List<IdeSessionSnapshot>();
        foreach (var conversation in _hub.Conversations(null))
        {
            if (!instances.TryGetValue(conversation.InstancePid, out var instance)) continue;
            lastEventAt.TryGetValue(Key(conversation.InstancePid, conversation.ConversationId), out var eventAt);
            result.Add(IdeSessionStateParser.Parse(conversation.InstancePid, conversation.ConversationId,
                instance.Cwd, conversation.Activity, conversation.State, eventAt, _time));
        }
        return result;
    }

    public async Task SendPromptAsync(IdeSessionSnapshot session, string prompt, CancellationToken cancellationToken = default)
    {
        await _hub.SendAsync(session.InstancePid, "prompt/submit", new JsonObject
        {
            ["conversationId"] = session.ConversationId,
            ["prompt"] = prompt
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string Key(int pid, string conversationId) => pid + "\u0000" + conversationId;
}
