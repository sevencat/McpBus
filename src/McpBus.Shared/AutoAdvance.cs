using System.Text.Json;
using System.Text.Json.Nodes;
using BeadSharp.Core.Model;

namespace McpBus.Shared;

/// <summary>自动推进模式（设计 §6.5-6）：默认 on = auto。</summary>
public static class AutoAdvanceModes
{
    public const string Off = "off";
    public const string Suggest = "suggest";
    public const string Auto = "auto";

    public static string Normalize(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "0" or "false" or "no" or Off => Off,
        "suggest" or "hint" => Suggest,
        _ => Auto
    };
}

/// <summary>
/// IDE 会话快照：由 IDE 状态/消息事件解析而来，供自动推进条件判定（设计 §6.5-2）。
/// 条件：<c>!inflight</c>、无 pending permission、无 pendingQuestion、无 error、
/// 最后一条消息为 assistant（不是用户）、连续空闲 ≥ 阈值秒。
/// </summary>
public sealed record IdeSessionSnapshot(
    int InstancePid,
    string ConversationId,
    string? Cwd,
    bool Inflight,
    int PendingPermissions,
    bool PendingQuestion,
    string? Error,
    string LastMessageRole,
    double IdleSeconds,
    string? Activity = null)
{
    public bool IsEligible(int minIdleSeconds) =>
        !Inflight &&
        PendingPermissions == 0 &&
        !PendingQuestion &&
        string.IsNullOrWhiteSpace(Error) &&
        string.Equals(LastMessageRole, "assistant", StringComparison.OrdinalIgnoreCase) &&
        IdleSeconds >= minIdleSeconds;

    public string IneligibleReason(int minIdleSeconds)
    {
        if (Inflight) return "SESSION_INFLIGHT";
        if (PendingPermissions > 0) return "PENDING_PERMISSION";
        if (PendingQuestion) return "PENDING_QUESTION";
        if (!string.IsNullOrWhiteSpace(Error)) return "SESSION_ERROR";
        if (!string.Equals(LastMessageRole, "assistant", StringComparison.OrdinalIgnoreCase)) return "LAST_MESSAGE_NOT_ASSISTANT";
        if (IdleSeconds < minIdleSeconds) return $"IDLE_TOO_SHORT({IdleSeconds:0.#}<{minIdleSeconds})";
        return "";
    }
}

/// <summary>
/// 把 IDE 上报的 <c>conversation/state</c>（或消息事件携带的 state）解析为 <see cref="IdeSessionSnapshot"/>。
/// 与 <see cref="BlockerService.IngestStateAsync"/> 的 pendingPermissions/pendingQuestion/error 语义保持一致。
/// </summary>
public static class IdeSessionStateParser
{
    private static readonly string[] BusyActivities =
    ["working", "busy", "coding", "running", "inflight", "thinking", "executing", "generating"];

    public static IdeSessionSnapshot Parse(int instancePid, string conversationId, string? cwd, string? activity,
        JsonNode? state, DateTimeOffset? lastEventAt = null, TimeProvider? timeProvider = null)
    {
        var root = state as JsonObject;
        if (root is not null && root["state"] is JsonObject nestedState) root = nestedState;
        if (root is not null && root["snapshot"]?["state"] is JsonObject snapshotState) root = snapshotState;
        root ??= new JsonObject();

        var inflight = AnyBool(root, "inflight", "isInflight", "busy", "running")
            || Contains(BusyActivities, Str(root, "activity"))
            || Contains(BusyActivities, Str(root, "status"))
            || Contains(BusyActivities, activity);

        var pendingPermissions = root["pendingPermissions"] is JsonArray permissions
            ? permissions.Count
            : root["pendingPermission"] is not null ? 1 : 0;

        var pendingQuestion = (root["pendingQuestion"] is not null &&
                               (root["pendingQuestion"] is not JsonValue qv || qv.GetValueKind() != JsonValueKind.String ||
                                !string.IsNullOrWhiteSpace(qv.GetValue<string>())))
            || (root["pendingQuestions"] is JsonArray questions && questions.Count > 0);

        var error = Str(root, "error")
            ?? Str(root, "lastError")
            ?? (root["error"] is JsonObject errorObj ? Str(errorObj, "message") : null);

        var lastMessageRole = Str(root, "lastMessageRole")
            ?? Str(root, "lastRole")
            ?? RoleOf(root["lastMessage"])
            ?? RoleOf(LastOf(root["messages"] as JsonArray))
            ?? "";

        var idleSeconds = AnyDouble(root, "idleSeconds", "idleSec", "idle")
            ?? IdleFromTimestamp(root, lastEventAt, timeProvider ?? TimeProvider.System);

        return new IdeSessionSnapshot(instancePid, conversationId, cwd, inflight, pendingPermissions,
            pendingQuestion, error, lastMessageRole, Math.Max(0, idleSeconds ?? 0), activity);
    }

    private static double? IdleFromTimestamp(JsonObject root, DateTimeOffset? lastEventAt, TimeProvider timeProvider)
    {
        var ts = ParseTimestamp(Str(root, "lastActivityAt", "lastMessageAt", "updatedAt", "timestamp"))
            ?? ParseTimestamp(Str(root["lastMessage"], "timestamp", "createdAt", "at"))
            ?? ParseTimestamp(Str(LastOf(root["messages"] as JsonArray), "timestamp", "createdAt", "at"))
            ?? lastEventAt;
        if (ts is null) return null;
        return (timeProvider.GetUtcNow() - ts.Value).TotalSeconds;
    }

    private static DateTimeOffset? ParseTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (DateTimeOffset.TryParse(raw, out var parsed)) return parsed;
        if (long.TryParse(raw, out var ms))
        {
            // 兼容秒级与毫秒级 Unix 时间戳。
            return ms > 100_000_000_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : DateTimeOffset.FromUnixTimeSeconds(ms);
        }
        return null;
    }

    private static string? RoleOf(JsonNode? message)
    {
        if (message is not JsonObject obj) return null;
        return Str(obj, "role")
            ?? Str(obj["message"], "role")
            ?? Str(obj["data"], "role");
    }

    private static JsonNode? LastOf(JsonArray? array) =>
        array is { Count: > 0 } ? array[^1] : null;

    private static bool AnyBool(JsonObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b) return true;
        }
        return false;
    }

    private static double? AnyDouble(JsonObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj[name] is JsonValue v && v.TryGetValue<double>(out var d)) return d;
        }
        return null;
    }

    private static string? Str(JsonNode? node, params string[] names)
    {
        if (node is not JsonObject obj) return null;
        foreach (var name in names)
        {
            if (obj[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)) return s;
        }
        return null;
    }

    private static bool Contains(string[] options, string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        options.Any(o => string.Equals(o, value.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>自动推进的 IDE 侧抽象（由 IdeBridgeHub 适配；单测用假管道实现）。</summary>
public interface IAutoAdvanceIde
{
    IReadOnlyList<IdeSessionSnapshot> SnapshotSessions();
    Task SendPromptAsync(IdeSessionSnapshot session, string prompt, CancellationToken cancellationToken = default);
}

public sealed class AutoAdvanceOptions
{
    public const string DefaultPromptTemplate =
        "领取并执行任务 {id} {title}（已认领为 in_progress）；完成后必须调用 delegate_testing 并通过后再 beads_close_task";

    /// <summary>巡检周期；≤0 表示不启动后台 tick（仅手动触发）。</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>连续空闲阈值（秒，设计 §6.5-2）。</summary>
    public int IdleSeconds { get; set; } = 20;
    /// <summary>推送给 IDE 的任务指令模板，支持 {id}/{issueId}/{title}/{workspace}/{runId}/{conversationId}。</summary>
    public string PromptTemplate { get; set; } = DefaultPromptTemplate;
    /// <summary>自动领取的任务 actor 标记。</summary>
    public string Actor { get; set; } = "mcpbus-auto-advance";
    /// <summary>同会话冷却秒数（设计 §6.5-5，默认 45）。</summary>
    public int CooldownSeconds { get; set; } = 45;
    /// <summary>每小时最多自动推送次数（设计 §6.5-5，默认 10）。</summary>
    public int HourlyLimit { get; set; } = 10;
    /// <summary>同一批 ready 任务推送多少次仍无状态变化则停止（默认 3）。</summary>
    public int RepeatLimit { get; set; } = 3;
    /// <summary>保护触发日志最大保留条数。</summary>
    public int ProtectionLogCapacity { get; set; } = 200;
    /// <summary>时间源（单测可注入假时钟）。</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
}

/// <summary>
/// M5 自动推进调度器（设计 §6.5 第 1~5 步）：
/// 默认每 5 秒评估所有在线 IDE 会话；满足条件时定位工作区 .bdsharp、取 ready、claim + 建 Run、
/// 通过 IDE 管道 <c>prompt/submit</c> 推送任务指令。模式 off/suggest/auto（默认 auto/on）。
/// 保护策略：同会话冷却、每小时限额、重复停止、重入保护、用户手动发送 Forget、写锁/Blocker 暂停。
/// </summary>
public sealed class AutoAdvanceScheduler : IDisposable
{
    private sealed class SessionProtectionState
    {
        public DateTimeOffset LastPushAt;
        public TimeSpan PausedTotal;
        public DateTimeOffset? BlockerSince;
        public string? ReadySignature;
        public int RepeatCount;
        public readonly Queue<DateTimeOffset> PushTimes = new();
    }

    private readonly BusService _bus;
    private readonly IAutoAdvanceIde _ide;
    private readonly object _protectionGate = new();
    private readonly Dictionary<string, SessionProtectionState> _sessions = new(StringComparer.Ordinal);
    private readonly Queue<AutoAdvanceProtectionEventDto> _log = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private int _ticking;
    private int _disposed;

    public AutoAdvanceScheduler(BusService bus, IAutoAdvanceIde ide, AutoAdvanceOptions? options = null)
    {
        _bus = bus;
        _ide = ide;
        Options = options ?? new AutoAdvanceOptions();
    }

    public AutoAdvanceOptions Options { get; }

    /// <summary>当前模式（持久化在 settings 表，掉电保留）。</summary>
    public string Mode
    {
        get => _bus.GetAutoAdvanceMode();
        set => _bus.SetAutoAdvanceMode(value);
    }

    /// <summary>用户手动发送或会话有人工消息时重置该会话的冷却/重复计数（保留每小时硬上限）。</summary>
    public void Forget(int instancePid, string? conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return;
        lock (_protectionGate)
        {
            if (_sessions.Remove(Key(instancePid, conversationId), out var state))
            {
                state.LastPushAt = default;
                state.PausedTotal = TimeSpan.Zero;
                state.BlockerSince = null;
                state.ReadySignature = null;
                state.RepeatCount = 0;
            }
        }
        LogProtection("FORGET", instancePid, conversationId, null, "用户手动发送，重置冷却与重复计数");
    }

    public void Forget(string conversationId) => Forget(0, conversationId);

    /// <summary>最近的保护触发日志（按时间倒序）。</summary>
    public IReadOnlyList<AutoAdvanceProtectionEventDto> RecentProtectionEvents(int limit = 50)
    {
        lock (_protectionGate) return [.. _log.Reverse().Take(Math.Clamp(limit, 1, Options.ProtectionLogCapacity))];
    }

    /// <summary>供 /api/orchestrate/protection 展示当前保护参数、Desk autoContinue 开关与触发日志。</summary>
    public AutoAdvanceProtectionData ProtectionSnapshot() => new()
    {
        CooldownSeconds = Options.CooldownSeconds,
        HourlyLimit = Options.HourlyLimit,
        RepeatLimit = Options.RepeatLimit,
        DeskAutoContinue = _bus.GetDeskAutoContinue(),
        Events = [.. RecentProtectionEvents(Options.ProtectionLogCapacity)]
    };

    private void LogProtection(string reason, int pid, string? conversationId, string? workspace, string detail)
    {
        var evt = new AutoAdvanceProtectionEventDto
        {
            At = DateTimeOffset.UtcNow.ToString("O"),
            InstancePid = pid,
            ConversationId = conversationId ?? "",
            Workspace = workspace,
            Reason = reason,
            Detail = detail
        };
        lock (_protectionGate)
        {
            _log.Enqueue(evt);
            while (_log.Count > Math.Max(1, Options.ProtectionLogCapacity)) _log.Dequeue();
        }
    }

    private void PauseSession(string key, DateTimeOffset now)
    {
        lock (_protectionGate)
        {
            var state = GetState(key);
            // 阻塞项可能在两次 tick 之间产生：保守起见从上次推送时刻起暂停计时，
            // 避免把用户处理审批的时间误算进会话冷却。
            state.BlockerSince ??= state.LastPushAt != default && state.LastPushAt < now ? state.LastPushAt : now;
        }
    }

    private void ResumeSession(string key, DateTimeOffset now)
    {
        lock (_protectionGate)
        {
            var state = GetState(key);
            if (state.BlockerSince is { } since)
            {
                state.PausedTotal += now - since;
                state.BlockerSince = null;
            }
        }
    }

    private string? CheckProtection(string key, string workspace, string signature, DateTimeOffset now)
    {
        lock (_protectionGate)
        {
            var state = GetState(key);
            PruneHourly(state, now);
            var effectiveElapsed = (now - state.LastPushAt) - state.PausedTotal;
            if (Options.CooldownSeconds > 0 && state.LastPushAt != default &&
                effectiveElapsed < TimeSpan.FromSeconds(Options.CooldownSeconds))
            {
                var remain = TimeSpan.FromSeconds(Options.CooldownSeconds) - effectiveElapsed;
                return $"COOLDOWN({remain.TotalSeconds:0.#}s)";
            }
            if (Options.HourlyLimit > 0 && state.PushTimes.Count >= Options.HourlyLimit)
                return $"HOURLY_LIMIT({state.PushTimes.Count}/{Options.HourlyLimit})";
            if (Options.RepeatLimit > 0 && state.RepeatCount >= Options.RepeatLimit &&
                string.Equals(state.ReadySignature, signature, StringComparison.Ordinal))
            {
                return $"REPEAT_LIMIT_REACHED({state.RepeatCount}/{Options.RepeatLimit})";
            }
            return null;
        }
    }

    private void RecordPush(string key, string workspace, string readySignature, DateTimeOffset now)
    {
        lock (_protectionGate)
        {
            var state = GetState(key);
            PruneHourly(state, now);
            state.PushTimes.Enqueue(now);
            state.LastPushAt = now;
            state.PausedTotal = TimeSpan.Zero;
            state.BlockerSince = null;
            if (string.Equals(state.ReadySignature, readySignature, StringComparison.Ordinal))
                state.RepeatCount++;
            else
            {
                state.ReadySignature = readySignature;
                state.RepeatCount = 1;
            }
        }
    }

    private SessionProtectionState GetState(string key)
    {
        if (!_sessions.TryGetValue(key, out var state)) _sessions[key] = state = new SessionProtectionState();
        return state;
    }

    private static void PruneHourly(SessionProtectionState state, DateTimeOffset now)
    {
        var cutoff = now.AddHours(-1);
        while (state.PushTimes.Count > 0 && state.PushTimes.Peek() <= cutoff) state.PushTimes.Dequeue();
    }

    private static string Key(int pid, string conversationId) => pid + "\u0000" + conversationId;

    /// <summary>ready 集合 signature：本次推送前的 ready id 排序串；集合变化即解除重复停止。</summary>
    public static string ComputeReadySignature(IReadOnlyList<Issue> ready) =>
        string.Join(",", ready.Select(i => i.Id).OrderBy(id => id, StringComparer.Ordinal));

    /// <summary>启动后台 5 秒巡检；TickInterval ≤ 0 时不启动。</summary>
    public void Start()
    {
        if (Options.TickInterval <= TimeSpan.Zero || _loop is not null || _stop.IsCancellationRequested) return;
        _loop = Task.Run(() => RunLoopAsync(_stop.Token), _stop.Token);
    }

    public void Stop()
    {
        if (!_stop.IsCancellationRequested) _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }

    /// <summary>执行一轮评估（后台 tick 与 /api/orchestrate/advance 共用）。重入时直接返回跳过。</summary>
    public async Task<OrchestrateTickData> TickAsync(string? workspaceFilter = null, CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _ticking, 1, 0) != 0)
        {
            LogProtection("REENTRANT_TICK_SKIPPED", 0, "", null, "同一 tick 重入，跳过本次入队");
            return new OrchestrateTickData
            {
                Paused = true, Mode = Mode, Note = "REENTRANT_TICK_SKIPPED",
                RanAt = DateTimeOffset.UtcNow.ToString("O")
            };
        }
        try
        {
            return await TickCoreAsync(workspaceFilter, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    private async Task<OrchestrateTickData> TickCoreAsync(string? workspaceFilter, CancellationToken cancellationToken)
    {
        var mode = Mode;
        var data = new OrchestrateTickData
        {
            Mode = mode,
            RanAt = DateTimeOffset.UtcNow.ToString("O")
        };

        if (mode == AutoAdvanceModes.Off)
        {
            data.Paused = true;
            data.Note = "AUTO_ADVANCE_OFF: 自动推进已关闭";
            return data;
        }

        var paused = _bus.IsOrchestrationPaused();
        if (paused)
        {
            data.Paused = true;
            data.Note = "ORCHESTRATE_PAUSED: 自动推进已全局暂停";
            return data;
        }

        var blockerCount = _bus.Blockers?.ActiveCount(workspaceFilter) ?? 0;
        if (blockerCount > 0)
        {
            var blockedAt = Options.TimeProvider.GetUtcNow();
            foreach (var s in _ide.SnapshotSessions())
            {
                var ws = _bus.ResolveWorkspaceRoot(s.Cwd);
                PauseSession(Key(s.InstancePid, s.ConversationId), blockedAt);
                LogProtection("BLOCKER_PENDING", s.InstancePid, s.ConversationId, ws,
                    "会话存在待处理审批/提问/报错，暂停计时且不自动推进");
                data.Skipped.Add(Skip(s, ws, "BLOCKER_PENDING"));
            }
            data.Paused = true;
            data.Note = $"BLOCKER_PENDING: {blockerCount} 个待处理审批/提问/报错，暂停 Run 进展计时且不触发自动推进";
            return data;
        }

        var filter = string.IsNullOrWhiteSpace(workspaceFilter) ? null : McpBusStore.NormalizePath(workspaceFilter);
        if (filter is not null && _bus.IsOrchestrationPaused(filter))
        {
            data.Paused = true;
            data.Note = "ORCHESTRATE_PAUSED: 该工作区自动推进已暂停";
            return data;
        }

        var sessions = _ide.SnapshotSessions();
        var now = Options.TimeProvider.GetUtcNow();
        foreach (var session in sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            data.Evaluated++;
            var root = _bus.ResolveWorkspaceRoot(session.Cwd);
            var key = Key(session.InstancePid, session.ConversationId);
            if (filter is not null && !string.Equals(root, filter, StringComparison.OrdinalIgnoreCase))
            {
                data.Skipped.Add(Skip(session, root, "WORKSPACE_FILTER"));
                continue;
            }

            var ineligible = session.IneligibleReason(Options.IdleSeconds);
            if (ineligible.Length > 0)
            {
                data.Skipped.Add(Skip(session, root, ineligible));
                continue;
            }

            if (string.IsNullOrEmpty(root))
            {
                data.Skipped.Add(Skip(session, null, "WORKSPACE_UNKNOWN"));
                continue;
            }

            if (!_bus.Store.IsRegistered(root))
                _bus.AddWorkspace(root);

            if (_bus.IsOrchestrationPaused(root))
            {
                data.Skipped.Add(Skip(session, root, "WORKSPACE_PAUSED"));
                continue;
            }

            if (_bus.Blockers?.HasActiveForWorkspace(root) == true ||
                _bus.Blockers?.HasActiveForConversation(session.ConversationId) == true)
            {
                // 有 Blocker 时暂停冷却/重复计时，不触发自动推进（§6.6）。
                PauseSession(key, now);
                LogProtection("BLOCKER_PENDING", session.InstancePid, session.ConversationId, root,
                    "会话存在待处理审批/提问/报错，暂停计时且不自动推进");
                data.Skipped.Add(Skip(session, root, "BLOCKER_PENDING"));
                continue;
            }
            ResumeSession(key, now);

            if (_bus.WorkspaceGate.IsBusy(root))
            {
                LogProtection("WORKSPACE_LOCKED", session.InstancePid, session.ConversationId, root,
                    "其他会话/QA 占用该工作区写锁，跳过自动推进认领");
                data.Skipped.Add(Skip(session, root, "WORKSPACE_LOCKED"));
                continue;
            }

            // 同工作区/会话已有进行中 Run 不重复推（自动领取与模型 beads_get_next_task 共用唯一性约束）。
            var activeRun = _bus.Store.ListRuns(root, limit: 100).FirstOrDefault(r => RunStates.IsActive(r.State));
            if (activeRun is not null)
            {
                data.Skipped.Add(Skip(session, root, "ACTIVE_RUN"));
                continue;
            }

            if (mode == AutoAdvanceModes.Suggest)
            {
                var ready = _bus.ReadyTasks(root, 1);
                if (ready.Count == 0)
                {
                    data.Skipped.Add(Skip(session, root, "NO_READY_TASK"));
                    continue;
                }
                data.Suggestions.Add(new AutoAdvanceActionData
                {
                    InstancePid = session.InstancePid,
                    ConversationId = session.ConversationId,
                    Workspace = root,
                    IssueId = ready[0].Id,
                    Title = ready[0].Title,
                    Prompt = $"可领取任务 {ready[0].Id} {ready[0].Title}（suggest 模式不自动认领/推送）"
                });
                continue;
            }

            var signature = ComputeReadySignature(_bus.ReadyTasks(root, 100));
            var protection = CheckProtection(key, root, signature, now);
            if (protection is not null)
            {
                var reason = protection.Split('(')[0];
                LogProtection(reason, session.InstancePid, session.ConversationId, root, protection);
                data.Skipped.Add(Skip(session, root, protection));
                continue;
            }

            // claim + 建 Run：复用 BusService.GetNextTask 的写锁保护与 CreateRun 唯一性约束。
            var envelope = _bus.GetNextTask(root, session.ConversationId, Options.Actor);
            if (!envelope.Ok)
            {
                var code = envelope.Error?.Code ?? "ADVANCE_FAILED";
                data.Skipped.Add(Skip(session, root, code == ErrorCodes.NoReadyTask ? "NO_READY_TASK" : code));
                continue;
            }

            var next = (NextTaskData)envelope.Data!;
            var prompt = RenderPrompt(Options.PromptTemplate, next.Issue, root, next.RunId, session);
            try
            {
                await _ide.SendPromptAsync(session, prompt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                data.Skipped.Add(Skip(session, root, $"PUSH_FAILED: {ex.Message}"));
                continue;
            }

            RecordPush(key, root, signature, now);
            data.Pushed.Add(new AutoAdvanceActionData
            {
                InstancePid = session.InstancePid,
                ConversationId = session.ConversationId,
                Workspace = root,
                IssueId = next.Issue?.Id,
                Title = next.Issue?.Title,
                RunId = next.RunId,
                Prompt = prompt
            });
        }

        data.Note = data.Paused
            ? data.Note
            : $"评估 {data.Evaluated} 个会话，推送 {data.Pushed.Count} 条，建议 {data.Suggestions.Count} 条";
        return data;
    }

    private static AutoAdvanceSkipData Skip(IdeSessionSnapshot session, string? root, string reason) => new()
    {
        InstancePid = session.InstancePid,
        ConversationId = session.ConversationId,
        Workspace = root,
        Reason = reason
    };

    /// <summary>渲染任务指令模板；未知占位符原样保留，不抛格式化异常。</summary>
    public static string RenderPrompt(string template, IssueBriefDto? issue, string? workspace, string? runId,
        IdeSessionSnapshot session)
    {
        var text = string.IsNullOrWhiteSpace(template) ? AutoAdvanceOptions.DefaultPromptTemplate : template;
        return text
            .Replace("{id}", issue?.Id ?? "", StringComparison.Ordinal)
            .Replace("{issueId}", issue?.Id ?? "", StringComparison.Ordinal)
            .Replace("{title}", issue?.Title ?? "", StringComparison.Ordinal)
            .Replace("{workspace}", workspace ?? "", StringComparison.Ordinal)
            .Replace("{runId}", runId ?? "", StringComparison.Ordinal)
            .Replace("{conversationId}", session.ConversationId ?? "", StringComparison.Ordinal);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Options.TickInterval);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
                await TickAsync(null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // 单轮巡检异常不影响后续 tick。
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        _stop.Dispose();
    }
}
