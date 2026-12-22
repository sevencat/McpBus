using System.Text.Json;
using McpBus.Server;
using McpBus.Shared;

namespace McpBus.Desktop;

/// <summary>
/// 桌面壳的数据门面：缺省进程内启动 <see cref="McpBusHost"/>（127.0.0.1:5188）并直接调用 <see cref="McpBusHost.Bus"/>；
/// 指定 <c>--attach &lt;url&gt;</c> 时改用 <see cref="RemoteDeskClient"/> 连接远程 Server，不启动本地内置宿主。
/// 单进程内调用不加 token 校验；Proxy / 外部客户端走 HTTP + token。
/// </summary>
public sealed class McpDeskState : IAsyncDisposable
{
    private McpBusHost? _host;
    private RemoteDeskClient? _remote;
    private string? _token;
    private readonly List<string> _log = new();

    public McpBusHost? Host => _host;

    /// <summary>是否以 --attach 连接远程 Server。</summary>
    public bool Attached => _remote is not null;

    public bool Running => _host is not null || _remote is not null;

    public string Url => _remote?.Url ?? _host?.Url ?? $"http://{DeskEnv.Host}:{DeskEnv.Port}";

    public string DataDir => DeskEnv.DataDir;

    public string? Token => _host?.Token ?? _token;

    public IReadOnlyList<string> LogLines => _log;

    public IReadOnlyList<WorkspaceDto> Workspaces { get; private set; } = Array.Empty<WorkspaceDto>();

    public IReadOnlyList<WorkspaceStatsDto> Stats { get; private set; } = Array.Empty<WorkspaceStatsDto>();

    public IssueBriefDto? ActiveIssue { get; private set; }

    public event Action? Changed;

    public McpDeskState()
    {
        Changed += () => DeskRootComponent.Last?.Invalidate();
    }

    public async Task StartAsync(string? attachUrl = null, string? token = null)
    {
        var attach = attachUrl ?? DeskEnv.AttachUrl;
        var tok = token ?? DeskEnv.Token;
        if (!string.IsNullOrWhiteSpace(attach))
        {
            _token = tok;
            _remote = new RemoteDeskClient(attach, tok);
            await _remote.VerifyAsync().ConfigureAwait(false);
            AddLog($"已连接远程 Server: {_remote.Url}");
            Refresh();
            return;
        }

        var config = new ServerConfig
        {
            Host = DeskEnv.Host,
            Port = DeskEnv.Port,
            DataDir = DeskEnv.DataDir,
            WorkspacePath = "",
        };

        _host = McpBusHost.Build(config);
        await _host.StartAsync().ConfigureAwait(false);
        AddLog($"内嵌 Server 已启动: {_host.Url}");
        Refresh();
    }

    public void AddLog(string text)
    {
        _log.Add($"[{DateTime.Now:HH:mm:ss}] {text}");
        if (_log.Count > 200) _log.RemoveRange(0, _log.Count - 200);
        Changed?.Invoke();
    }

    public void Refresh()
    {
        if (_remote is not null)
        {
            try
            {
                var status = Task.Run(() => _remote.GetAsync("/api/status")).GetAwaiter().GetResult();
                using (status)
                {
                    if (!TryEnvelope(status, out var data, out var error))
                    {
                        AddLog("刷新失败: " + (error ?? "远程状态不可用"));
                        return;
                    }
                    var parsed = JsonSerializer.Deserialize<StatusData>(data.GetRawText());
                    Workspaces = parsed?.Workspaces ?? [];
                    Stats = parsed?.Stats ?? [];
                }
                ActiveIssue = null;
            }
            catch (Exception error)
            {
                AddLog("刷新失败: " + error.Message);
                return;
            }
            Changed?.Invoke();
            return;
        }

        if (_host is null)
        {
            Workspaces = Array.Empty<WorkspaceDto>();
            Stats = Array.Empty<WorkspaceStatsDto>();
            ActiveIssue = null;
            Changed?.Invoke();
            return;
        }

        try
        {
            var status = _host.Bus.Status();
            if (status.Data is StatusData data)
            {
                Workspaces = data.Workspaces;
                Stats = data.Stats;
            }

            ActiveIssue = null;
            foreach (var w in Workspaces)
            {
                var active = _host.Tasks.GetActiveIssue(w.Path);
                if (active is not null)
                {
                    ActiveIssue = IssueBriefDto.From(active);
                    break;
                }
            }
        }
        catch (Exception error)
        {
            AddLog("刷新失败: " + error.Message);
            return;
        }

        Changed?.Invoke();
    }

    /// <summary>新增工作区（目录存在即可，会自动创建 .bdsharp）。</summary>
    public string AddWorkspace(string path)
    {
        if (_remote is not null)
        {
            var (ok, data, error) = RemotePost("/api/workspaces", new { path });
            if (!ok) return error ?? "添加失败";
            AddLog("已添加工作区: " + path);
            Refresh();
            return $"已添加工作区: {path}";
        }
        if (_host is null) return "Server 未启动";
        var envelope = _host.Bus.AddWorkspace(path);
        if (!envelope.Ok) return envelope.Error?.Message ?? "添加失败";
        AddLog("已添加工作区: " + path);
        Refresh();
        return $"已添加工作区: {path}";
    }

    /// <summary>创建一个任务并刷新。</summary>
    public string CreateTask(string title, string description = "")
    {
        if (string.IsNullOrWhiteSpace(title)) return "标题不能为空";
        var ws = Workspaces.FirstOrDefault();
        if (ws is null) return "请先添加一个工作区";

        if (_remote is not null)
        {
            var (ok, _, error) = RemotePost("/api/issues/create", new
            {
                workspacePath = ws.Path, title = title.Trim(), description, priority = 2, type = "task"
            });
            if (!ok) return error ?? "创建失败";
            AddLog($"[{ws.Project}] 新建任务: {title.Trim()}");
            Refresh();
            return $"已创建: {title.Trim()}";
        }
        if (_host is null) return "Server 未启动";

        var envelope = _host.Bus.CreateTask(ws.Path, title.Trim(), description, priority: 2, type: "task", parentId: null, dependsOn: null);
        if (!envelope.Ok) return envelope.Error?.Message ?? "创建失败";
        AddLog($"[{ws.Project}] 新建任务: {title.Trim()}");
        Refresh();
        return $"已创建: {title.Trim()}";
    }

    /// <summary>领取下一个可执行任务并刷新。</summary>
    public string NextTask()
    {
        var ws = Workspaces.FirstOrDefault();
        if (ws is null) return "请先添加一个工作区";

        if (_remote is not null)
        {
            var (ok, data, error) = RemotePost("/api/issues/next", new
            {
                workspacePath = ws.Path, conversationId = ""
            });
            if (!ok)
            {
                AddLog("领任务: " + (error ?? "没有可领取的任务"));
                return error ?? "没有可领取的任务";
            }
            var issue = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("issue", out var i)
                ? JsonSerializer.Deserialize<IssueBriefDto>(i.GetRawText()) : null;
            AddLog(issue is null ? "领任务: 没有可领取的任务" : $"[{ws.Project}] 领取: {issue.Id} {issue.Title}");
            Refresh();
            return issue is null ? "没有可领取的任务" : $"已领取 {issue.Id} {issue.Title}";
        }
        if (_host is null) return "Server 未启动";

        var envelope = _host.Bus.GetNextTask(ws.Path);
        if (!envelope.Ok)
        {
            var msg = envelope.Error?.Message ?? "没有可领取的任务";
            AddLog("领任务: " + msg);
            return msg;
        }

        var next = envelope.Data as NextTaskData;
        var nextIssue = next?.Issue;
        if (nextIssue is not null) AddLog($"[{ws.Project}] 领取: {nextIssue.Id} {nextIssue.Title}");
        Refresh();
        return nextIssue is null ? "没有可领取的任务" : $"已领取 {nextIssue.Id} {nextIssue.Title}";
    }

    /// <summary>演示用：写入一条示例任务，方便 --uicheck 截图有内容可看（仅本地宿主）。</summary>
    public void SeedDemoIfEmpty()
    {
        if (_host is null || _remote is not null || Workspaces.Count == 0) return;
        try
        {
            var ws = Workspaces[0];
            var stats = _host.Tasks.GetStats(ws.Path);
            if (stats.Total > 0) return;
            _host.Bus.CreateTask(ws.Path, "示例任务：把 bds 包装成 MCP", "由 McpBus.Desktop 演示种子创建", 2, "task", null, null);
            _host.Bus.CreateTask(ws.Path, "示例任务：QA 门禁与关单", "演示关单需要 QA verdict", 2, "task", null, null);
            Refresh();
        }
        catch (Exception error)
        {
            AddLog("种子失败: " + error.Message);
        }
    }

    private (bool Ok, JsonElement Data, string? Error) RemotePost(string path, object body)
    {
        using var doc = Task.Run(() => _remote!.PostAsync(path, body)).GetAwaiter().GetResult();
        var ok = TryEnvelope(doc, out var data, out var error);
        return (ok, data.ValueKind == JsonValueKind.Undefined ? default : data.Clone(), error);
    }

    private static bool TryEnvelope(JsonDocument doc, out JsonElement data, out string? error)
    {
        var root = doc.RootElement;
        data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) ? d : default;
        error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var e) &&
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m)
            ? m.GetString() : null;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out var ok) && ok.GetBoolean();
    }

    public async ValueTask DisposeAsync()
    {
        if (_remote is not null)
        {
            await _remote.DisposeAsync().ConfigureAwait(false);
            _remote = null;
        }
        if (_host is not null)
        {
            try { await _host.DisposeAsync().ConfigureAwait(false); } catch { }
            _host = null;
        }
    }
}
