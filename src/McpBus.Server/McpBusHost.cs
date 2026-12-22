using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeadSharp.Core.Auth;
using BeadSharp.Core.Json;
using BeadSharp.Core.Rpc;
using BeadSharp.Core.Storage.Sqlite;
using BeadSharp.Core.Support;
using BeadSharp.Server;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using McpBus.Executors;
using McpBus.Issues;
using McpBus.Router;
using McpBus.Shared;

namespace McpBus.Server;

public sealed class ServerConfig
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5188;
    public string DataDir { get; set; } = "";
    public string? Token { get; set; }
    public string WorkspacePath { get; set; } = "";
    public bool AllowUnregistered { get; set; }
    public string QaRunner { get; set; } = "codebuddy";
    public string QaCommand { get; set; } = "";
    public List<string> QaArgs { get; set; } = new();
    /// <summary>真实执行器 CLI 路径（缺省 codebuddy / cline 从 PATH 解析）。</summary>
    public string QaExePath { get; set; } = "";
    /// <summary>插在执行器参数之前的包装参数（如 Windows cmd.exe /c script.cmd）。</summary>
    public List<string> QaWrapperArgs { get; set; } = new();
    /// <summary>注入 QA 执行器子进程的环境变量。</summary>
    public Dictionary<string, string> QaEnvOverrides { get; set; } = new(StringComparer.Ordinal);
    public int QaTimeoutSeconds { get; set; } = 300;
    /// <summary>内嵌 bds-server 的 X-Api-Key；为空时不启用 api key 认证。</summary>
    public string? BdsApiKey { get; set; }
    /// <summary>内嵌 bds-server 的 users.json 路径（PBKDF2 账号）；缺省 DataDir/users.json。</summary>
    public string? BdsUsersPath { get; set; }
    /// <summary>鉴权模式：token（默认）/ none（仅 loopback 允许）。</summary>
    public string AuthMode { get; set; } = "token";
    /// <summary>可选 TLS PEM 证书与私钥（设计 §4.2：远程建议 HTTPS）。</summary>
    public string? CertPath { get; set; }
    public string? CertKeyPath { get; set; }
    /// <summary>自动推进巡检周期（秒，默认 5；≤0 关闭后台 tick，仅手动触发）。</summary>
    public int AutoAdvanceTickSeconds { get; set; } = 5;
    /// <summary>自动推进会话空闲阈值（秒，默认 20）。</summary>
    public int AutoAdvanceIdleSeconds { get; set; } = 20;
    /// <summary>自动推进任务指令模板（空则使用默认模板）。</summary>
    public string AutoAdvancePromptTemplate { get; set; } = "";
    /// <summary>同会话冷却秒数（默认 45）。</summary>
    public int AutoAdvanceCooldownSeconds { get; set; } = 45;
    /// <summary>每小时最多推送次数（默认 10）。</summary>
    public int AutoAdvanceHourlyLimit { get; set; } = 10;
    /// <summary>同一批 ready 任务重复推送上限（默认 3）。</summary>
    public int AutoAdvanceRepeatLimit { get; set; } = 3;
    public string Scheme => CertPath is not null ? "https" : "http";
    public string URL => $"{Scheme}://{Host}:{Port}";

    public static ServerConfig Default(string? dataDir = null)
    {
        var dir = dataDir ?? ServerToken.AppDataDir();
        return new ServerConfig { DataDir = dir };
    }
}

/// <summary>
/// McpBus.Server 宿主（设计 §8.1）：同时挂载
/// ① 内嵌 bds-server 既有端点（/health、/v1/context、/v1/projects、/v1/rpc、/ui，<see cref="BeadEndpoints"/>）、
/// ② McpBus REST（/api/*）、③ MCP 透传入口（POST /mcp，JSON-RPC over HTTP）。
/// </summary>
public sealed class McpBusHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ProjectRegistry _registry;
    private readonly UserStore _users;
    private readonly ServerAuthorizer _authorizer;
    private readonly SessionTokens _sessions = new();
    private readonly McpBusStore _store;
    private readonly FileTaskService _tasks;
    private readonly BusService _bus;
    private readonly McpProtocol _protocol;
    private readonly ServerConfig _config;
    private readonly McpConfigStore _mcpConfig;
    private readonly UpstreamPool _upstreams;
    private readonly McpRouter _mcpRouter;
    private readonly IdeBridgeHub _ideBridge;
    private readonly AutoAdvanceScheduler _autoAdvance;
    private readonly BlockerService _blockers;
    private readonly ServerLock? _lock;
    private readonly string _token;

    private McpBusHost(WebApplication app, ServerConfig config, McpBusStore store, FileTaskService tasks,
        BusService bus, ProjectRegistry registry, UserStore users, ServerAuthorizer authorizer,
        McpConfigStore mcpConfig, UpstreamPool upstreams, McpRouter mcpRouter, McpProtocol protocol,
        IdeBridgeHub ideBridge, AutoAdvanceScheduler autoAdvance, BlockerService blockers, ServerLock serverLock, string token)
    {
        _app = app;
        _config = config;
        _store = store;
        _tasks = tasks;
        _bus = bus;
        _registry = registry;
        _users = users;
        _authorizer = authorizer;
        _mcpConfig = mcpConfig;
        _upstreams = upstreams;
        _mcpRouter = mcpRouter;
        _protocol = protocol;
        _ideBridge = ideBridge;
        _autoAdvance = autoAdvance;
        _blockers = blockers;
        _lock = serverLock;
        _token = token;
    }

    public string Url => _config.URL;
    public McpConfigStore McpConfig => _mcpConfig;
    public UpstreamPool Upstreams => _upstreams;
    public McpRouter McpRouter => _mcpRouter;
    public IdeBridgeHub IdeBridge => _ideBridge;
    public AutoAdvanceScheduler AutoAdvance => _autoAdvance;
    public BlockerService Blockers => _blockers;
    public string Token => _token;
    public string DataDir => _config.DataDir;
    public BusService Bus => _bus;
    public ProjectRegistry Registry => _registry;
    public McpBusStore Store => _store;
    public FileTaskService Tasks => _tasks;
    public ServerAuthorizer Authorizer => _authorizer;
    public UserStore Users => _users;

    public static McpBusHost Build(ServerConfig config, Action<IServiceCollection>? configureServices = null)
    {
        var cliError = ServerCli.Validate(new ServerCliOptions
        {
            Host = config.Host, Port = config.Port, DataDir = config.DataDir,
            Auth = config.AuthMode, CertPath = config.CertPath, CertKeyPath = config.CertKeyPath
        });
        if (cliError is not null) throw new InvalidOperationException(cliError);

        Directory.CreateDirectory(config.DataDir);
        config.DataDir = Path.GetFullPath(config.DataDir);
        // M4：启动时解析并校验 servers.json / rules.json，失败直接拒绝启动（fail fast，不做静默降级）。
        var mcpConfig = McpConfigStore.Load(config.DataDir);
        var token = config.AuthMode == "none" && ServerCli.IsLoopback(config.Host)
            ? ""
            : ServerToken.LoadOrCreate(config.DataDir, config.Token);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.WebHost.UseUrls(config.URL);
        if (config.CertPath is not null && config.CertKeyPath is not null)
        {
            using var pem = System.Security.Cryptography.X509Certificates.X509Certificate2
                .CreateFromPemFile(config.CertPath, config.CertKeyPath);
            // Windows Schannel 无法直接使用 PEM 解析出的临时私钥，需经 PFX 往返生成带持久私钥上下文的证书。
            var pfx = pem.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx);
            var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader
                .LoadPkcs12(pfx, null, System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.Exportable);
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureKestrel(o => o.ConfigureHttpsDefaults(h => h.ServerCertificate = cert));
        }
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, BeadJsonContext.Default);
        });
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        var store = new McpBusStore(Path.Combine(config.DataDir, "mcpbus.db"));

        // M2 重启恢复（设计 §6.1 / §6.4）：先按 MCPBUS_JOB 记录杀残留执行器进程树，再把未完成 Run 置 INTERRUPTED。
        QaProcessCleanup.KillOrphans(store);
        store.InterruptRunningOnStartup();

        // 一份数据、两个入口（§8.4）：内嵌 bds-server 的 ProjectRegistry 与 ITaskService 共享同一 IStore。
        var registry = new ProjectRegistry(config.DataDir, Array.Empty<string>(), allowCreate: true);
        var tasks = new FileTaskService(registry);
        IQaRunner runner = CreateRunner(config, store);
        var bus = new BusService(tasks, store, runner, config.DataDir, config.AllowUnregistered, config.WorkspacePath)
        {
            QaMcpConfigProvider = new QaMcpConfigGenerator(mcpConfig)
        };

        var users = new UserStore(config.BdsUsersPath ?? Path.Combine(config.DataDir, "users.json"));
        var authorizer = new ServerAuthorizer(users, config.BdsApiKey);

        var upstreams = new UpstreamPool(mcpConfig, Path.Combine(config.DataDir, "mcpbus.db"),
            new PlaceholderContext { WorkspacePath = config.WorkspacePath, DataDir = config.DataDir });
        var mcpRouter = new McpRouter(mcpConfig, upstreams, store, bus.Alerts);
        var protocol = new McpProtocol(bus, mcpRouter);
        mcpRouter.SetBuiltinCaller(protocol.CallBuiltin);
        var ideBridge = new IdeBridgeHub();
        var blockers = new BlockerService(store, bus.Alerts);
        bus.Blockers = blockers;
        blockers.AutoApproveSink = async (blocker, optionId) =>
        {
            try
            {
                await ideBridge.SendAsync(blocker.InstancePid, "permission/respond", new JsonObject
                {
                    ["conversationId"] = blocker.ConversationId,
                    ["requestId"] = blocker.RequestId,
                    ["optionId"] = optionId
                }, timeout: TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                return true;
            }
            catch (IdeBridgeException)
            {
                return false;
            }
        };

        var autoAdvance = new AutoAdvanceScheduler(bus, new IdeBridgeAutoAdvance(ideBridge), new AutoAdvanceOptions
        {
            TickInterval = TimeSpan.FromSeconds(config.AutoAdvanceTickSeconds > 0 ? config.AutoAdvanceTickSeconds : 0),
            IdleSeconds = config.AutoAdvanceIdleSeconds > 0 ? config.AutoAdvanceIdleSeconds : 20,
            PromptTemplate = string.IsNullOrWhiteSpace(config.AutoAdvancePromptTemplate)
                ? AutoAdvanceOptions.DefaultPromptTemplate
                : config.AutoAdvancePromptTemplate,
            CooldownSeconds = config.AutoAdvanceCooldownSeconds > 0 ? config.AutoAdvanceCooldownSeconds : 45,
            HourlyLimit = config.AutoAdvanceHourlyLimit > 0 ? config.AutoAdvanceHourlyLimit : 10,
            RepeatLimit = config.AutoAdvanceRepeatLimit > 0 ? config.AutoAdvanceRepeatLimit : 3
        });
        bus.AutoAdvance = autoAdvance;

        if (ServerLock.TryAcquire(config.DataDir, config.URL, out var lockError) is not { } serverLock)
            throw new InvalidOperationException(lockError);

        var host = new McpBusHost(app, config, store, tasks, bus, registry, users, authorizer,
            mcpConfig, upstreams, mcpRouter, protocol, ideBridge, autoAdvance, blockers, serverLock, token);
        host.MapEndpoints();
        return host;
    }

    private static IQaRunner CreateRunner(ServerConfig config, McpBusStore store)
    {
        var kind = config.QaRunner ?? "codebuddy";
        Action<string, int> started = (jobId, pid) => store.SetQaJobPid(jobId, pid);
        Action<string> finished = jobId => store.SetQaJobPid(jobId, 0);
        var timeout = TimeSpan.FromSeconds(config.QaTimeoutSeconds > 0 ? config.QaTimeoutSeconds : 300);

        if (kind.Equals("stub", StringComparison.OrdinalIgnoreCase)) return new StubQaRunner();
        if (kind.Equals("shell", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(config.QaCommand))
        {
            // 旧版 shell runner（直接跑现成命令，退出码即结论）保持兼容。
            return new ShellQaRunner(config.QaCommand, config.QaArgs, timeout, started, finished);
        }

        IAgentExecutor executor;
        if (kind.Equals("cline", StringComparison.OrdinalIgnoreCase))
        {
            executor = new ClineRunner(new ClineRunnerOptions
            {
                ExePath = string.IsNullOrWhiteSpace(config.QaExePath) ? "cline" : config.QaExePath,
                WrapperArgs = config.QaWrapperArgs
            });
        }
        else if (kind.Equals("executor-shell", StringComparison.OrdinalIgnoreCase))
        {
            executor = new McpBus.Executors.ShellRunner(config.QaCommand, config.QaArgs);
        }
        else
        {
            executor = new CodeBuddyHeadlessRunner(new CodeBuddyRunnerOptions
            {
                ExePath = config.QaExePath,
                WrapperArgs = config.QaWrapperArgs,
                SystemPromptFile = QaPromptTemplates.ResolveSystemPromptPath(config.DataDir),
                JsonSchemaPath = QaPromptTemplates.ResolveReportSchemaPath(config.DataDir),
                MaxOutputChars = QaReportStore.MaxSummaryChars
            });
        }

        return new AgentQaRunner(executor, new AgentQaRunnerOptions
        {
            Timeout = timeout,
            PromptBaseDir = config.DataDir,
            EnvOverrides = config.QaEnvOverrides
        }, started, finished);
    }

    private void MapEndpoints()
    {
        BeadEndpoints.MapBeadEndpoints(_app, _registry, _users, _authorizer, _sessions);
        IdeBridgeEndpoints.Map(_app, _ideBridge, RequireToken, _blockers, _store, _autoAdvance);

        _app.MapGet("/api/health", () => Results.Json(new { status = "ok", server = "mcpbus", version = "0.1.0" }));

        _app.MapGet("/api/status", (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            return Json(ToJson(_bus.Status()));
        });

        _app.MapGet("/api/workspaces", (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            return Json(ToJson(_bus.ListWorkspaces()));
        });

        _app.MapPost("/api/workspaces", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.AddWorkspace(
                body.TryGetProperty("path", out var p) ? p.GetString() : null,
                body.TryGetProperty("displayName", out var n) ? n.GetString() : null)));
        });

        _app.MapPost("/api/issues/next", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.GetNextTask(Str(body, "workspacePath"), Str(body, "conversationId"))));
        });

        _app.MapPost("/api/issues/close", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.CloseTask(Str(body, "workspacePath"), Str(body, "issueId"), Str(body, "summary"), Str(body, "conversationId"))));
        });

        _app.MapPost("/api/issues/create", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            var a = Arg.Create(body);
            return Json(ToJson(_bus.CreateTask(a.WorkspacePath, a.Title, a.Description, a.Priority, a.Type, a.ParentId, a.DependsOn)));
        });

        _app.MapPost("/api/issues/comment", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.AddComment(Str(body, "workspacePath"), Str(body, "issueId"), Str(body, "text"))));
        });

        _app.MapPost("/api/qa/test", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            var (envelope, _) = await _bus.DelegateTestingAsync(Arg.Delegate(body), ct);
            return Json(ToJson(envelope));
        });

        // M2：Run 查询（state 过滤 + 分页；详情含 qa_jobs / verdicts / 事件流）；写操作仍走工具与 /api/issues、/api/qa、/api/runs/*。
        _app.MapGet("/api/runs", (HttpContext ctx, string? workspace, string? issueId, string? state, int? limit, int? offset) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            return Json(ToJson(_bus.ListRuns(workspace, issueId, limit is > 0 ? limit.Value : 50, offset ?? 0, state)));
        });

        _app.MapGet("/api/runs/{id:long}", (HttpContext ctx, long id) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            return Json(ToJson(_bus.GetRun(id)));
        });

        // 设计 §8.1：人工重试（INTERRUPTED / QA_UNAVAILABLE → CODING）与放弃（非终态 → ABANDONED）。
        _app.MapPost("/api/runs/{id:long}/retry", async (HttpContext ctx, long id) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.RetryRun(id, Str(body, "operator") ?? "api")));
        });

        _app.MapPost("/api/runs/{id:long}/abandon", async (HttpContext ctx, long id) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.AbandonRun(id, Str(body, "reason"), Str(body, "operator") ?? "api")));
        });

        // 设计 §8.1 / §6.5：外部编排与自动推进入口。
        _app.MapPost("/api/orchestrate/assign", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.AssignRun(Str(body, "workspacePath"), Str(body, "issueId"),
                body.ValueKind == JsonValueKind.Object && body.TryGetProperty("instancePid", out var pid) && pid.TryGetInt32(out var p) ? p : 0,
                Str(body, "conversationId"), Str(body, "owner"))));
        });

        _app.MapPost("/api/orchestrate/advance", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(Envelope.Success(await _bus.EvaluateAdvanceAsync(Str(body, "workspacePath"), ctx.RequestAborted).ConfigureAwait(false))));
        });

        _app.MapPost("/api/orchestrate/mode", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.SetAutoAdvanceMode(Str(body, "mode"))));
        });

        _app.MapGet("/api/orchestrate/protection", (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            return Json(ToJson(Envelope.Success(_autoAdvance.ProtectionSnapshot())));
        });

        _app.MapPost("/api/orchestrate/desk-auto-continue", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            var enabled = body.ValueKind == JsonValueKind.Object &&
                          body.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
            return Json(ToJson(_bus.SetDeskAutoContinue(enabled)));
        });

        _app.MapPost("/api/orchestrate/pause", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.SetOrchestrationPaused(true, Str(body, "workspacePath"))));
        });

        _app.MapPost("/api/orchestrate/resume", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx);
            return Json(ToJson(_bus.SetOrchestrationPaused(false, Str(body, "workspacePath"))));
        });

        // 设计 §6.4：QA_UNAVAILABLE / BLOCKED 等告警的 SSE 流与历史查询（UI 告警）。
        _app.MapGet("/api/alerts", (HttpContext ctx, int? limit) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            return Json(ToJson(_bus.Alerts.Recent(limit is > 0 ? Math.Min(limit.Value, 200) : 50)));
        });

        _app.MapGet("/api/events", HandleEventsAsync);

        _app.MapGet("/api/qa/jobs/{id:long}/report", (HttpContext ctx, long id) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var job = _store.GetQaJob(id);
            if (job is null) return Results.NotFound();
            // 优先返回全文落盘文件（设计 §6.3-7）；旧数据或文件缺失时回退数据库摘要。
            var fullPath = QaReportStore.ReportPath(_config.DataDir, job.RunId ?? 0, job.JobId);
            if (File.Exists(fullPath)) return Results.Text(File.ReadAllText(fullPath), "text/plain; charset=utf-8");
            return Results.Text(job.Report, "text/plain; charset=utf-8");
        });

        _app.MapGet("/api/qa/jobs/{id:long}/mcp-config", (HttpContext ctx, long id) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var job = _store.GetQaJob(id);
            if (job is null) return Results.NotFound();
            var path = Path.Combine(_config.DataDir, "jobs", Path.GetFileName(job.JobId), "qa-mcp.json");
            if (!File.Exists(path)) return Results.NotFound();
            return Results.Text(File.ReadAllText(path), "application/json; charset=utf-8");
        });

        // MCP 透传入口：Proxy 每行一个 JSON-RPC 消息转发到 POST /mcp，返回单条 JSON-RPC 响应（通知返回 202 空体）。
        _app.MapPost("/mcp", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            JsonElement root;
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                root = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Results.Text(EnvelopeSerializer.Fail(ErrorCodes.InvalidArgument, "无效 JSON-RPC 请求"),
                    "application/json; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
            }
            var callContext = McpRouter.FromHttp(ctx);

            // JSON-RPC batch（可选）
            if (root.ValueKind == JsonValueKind.Array)
            {
                var responses = new List<JsonNode?>();
                foreach (var item in root.EnumerateArray())
                {
                    var node = await _protocol.HandleAsync(item, callContext, ctx.RequestAborted);
                    if (node is not null) responses.Add(node);
                }
                if (responses.Count == 0) return Results.StatusCode(202);
                return Json(ToJson(responses));
            }

            var response = await _protocol.HandleAsync(root, callContext, ctx.RequestAborted);
            if (response is null) return Results.StatusCode(202);
            return Json(response.ToJsonString());
        });

        // M4：规则生效视图与保存接口（不做热更新，设计 §9.6）。
        _app.MapGet("/api/rules", (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            return JsonEnvelope(_mcpConfig.View());
        });

        _app.MapPut("/api/rules/{name}", async (HttpContext ctx, string name) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            string body;
            try
            {
                using var reader = new StreamReader(ctx.Request.Body);
                body = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (IOException)
            {
                body = "";
            }
            try
            {
                ConfigSaveResult saved;
                if (string.Equals(name, "rules", StringComparison.OrdinalIgnoreCase))
                {
                    var cfg = JsonSerializer.Deserialize<RulesConfig>(body, McpConfigStore.ReadOptions)
                        ?? throw new ConfigValidationException("请求体不能为空");
                    saved = _mcpConfig.SaveRules(cfg);
                }
                else if (string.Equals(name, "servers", StringComparison.OrdinalIgnoreCase))
                {
                    var cfg = JsonSerializer.Deserialize<ServersConfig>(body, McpConfigStore.ReadOptions)
                        ?? throw new ConfigValidationException("请求体不能为空");
                    saved = _mcpConfig.SaveServers(cfg);
                }
                else
                {
                    var set = JsonSerializer.Deserialize<RuleSetDto>(body, McpConfigStore.ReadOptions)
                        ?? throw new ConfigValidationException("请求体不能为空");
                    saved = _mcpConfig.SaveRuleSet(name, set);
                }
                return JsonEnvelope(saved);
            }
            catch (Exception ex) when (ex is JsonException or ConfigValidationException)
            {
                return Results.Text(EnvelopeSerializer.Fail(ErrorCodes.InvalidArgument, ex.Message),
                    "application/json; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
            }
        });

        // M4：上游健康视图、目录刷新与目录查询（设计 §9.3 / §9.6）。
        _app.MapGet("/api/mcp/upstreams", (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            return JsonEnvelope(_upstreams.GetUpstreams());
        });

        _app.MapPost("/api/mcp/refresh", async (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx).ConfigureAwait(false);
            var server = Str(body, "server");
            return JsonEnvelope(await _upstreams.RefreshAsync(server).ConfigureAwait(false));
        });

        _app.MapGet("/api/mcp/catalog", (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            return JsonEnvelope(_upstreams.GetCatalog());
        });

        // 路由试算：输入 (workspace, stage, tool) 得到命中的规则（设计 §13.1）。
        _app.MapGet("/api/mcp/route", (HttpContext ctx) =>
        {
            if (RequireToken(ctx) is { } denied) return denied;
            var q = ctx.Request.Query;
            var callContext = McpRouter.FromHttp(ctx) with
            {
                Workspace = q["workspace"].ToString(),
                ConversationId = q["conversationId"].ToString(),
                JobId = q["jobId"].ToString(),
                Issue = q["issue"].ToString(),
                StageOverride = q["stage"].ToString(),
                InternalSource = true
            };
            return JsonEnvelope(_mcpRouter.TryRoute(callContext, q["tool"].ToString()));
        });

        // 本地 MCP 模板：方便写进 IDE 的 mcp.json（stdio 启动 McpBus.Proxy）。
        _app.MapGet("/api/mcp-config", (HttpContext ctx) =>
        {
            var proxy = Path.Combine(AppContext.BaseDirectory, "McpBus.Proxy.exe");
            var config = new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["mcpbus"] = new { command = proxy, args = new[] { "--server", _config.URL, "--workspace", _config.WorkspacePath } }
                }
            };
            return Results.Json(config);
        });
    }

    private async Task HandleEventsAsync(HttpContext ctx, CancellationToken ct)
    {
        if (RequireToken(ctx) is { } denied)
        {
            await denied.ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        using var subscription = _bus.Alerts.Subscribe(out var reader);
        try
        {
            while (!ct.IsCancellationRequested && await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var evt))
                {
                    var data = $"id: {evt.Seq}\nevent: {evt.Kind}\ndata: {evt.Payload.ToJsonString()}\n\n";
                    await ctx.Response.WriteAsync(data, ct).ConfigureAwait(false);
                }
                await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static IResult Json(string json) => Results.Text(json, "application/json; charset=utf-8");

    /// <summary>用 RouterJsonContext 源生成序列化 data，再包一层统一 {ok,data} 信封。</summary>
    private static IResult JsonEnvelope<T>(T data) =>
        Json($"{{\"ok\":true,\"data\":{JsonSerializer.Serialize(data, McpConfigStore.WriteOptions)}}}");

    private static string ToJson(object value) =>
        McpProtocol.Serialize(value);

    private static string? Str(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private async Task<JsonElement> ReadJson(HttpContext ctx)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private IResult? RequireToken(HttpContext ctx)
    {
        if (string.IsNullOrEmpty(_token)) return null;
        var header = ctx.Request.Headers[ServerToken.HeaderName].ToString();
        if (string.IsNullOrEmpty(header) && ctx.Request.Headers.TryGetValue("Authorization", out var auth))
        {
            var value = auth.ToString();
            if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) header = value["Bearer ".Length..].Trim();
        }

        if (string.Equals(header, _token, StringComparison.Ordinal)) return null;
        return Results.Text(EnvelopeSerializer.Fail(ErrorCodes.Unauthorized, "需要 token：读取 <DataDir>/server.token 并放在 X-McpBus-Token 或 Authorization: Bearer 中"),
            "application/json; charset=utf-8", statusCode: StatusCodes.Status401Unauthorized);
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _autoAdvance.Start();
        await _app.StartAsync(ct).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        _autoAdvance.Stop();
        await _app.StopAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _ideBridge.Disconnect();
        _autoAdvance.Dispose();
        try { await _app.StopAsync().ConfigureAwait(false); } catch { }
        try { await _app.DisposeAsync().ConfigureAwait(false); } catch { }
        _upstreams.Dispose();
        _bus.Dispose();
        _store.Dispose();
        _registry.Dispose();
        _lock?.Dispose();
    }
}

public static class EnvelopeSerializer
{
    public static string OK(object? data) => McpProtocol.Serialize(Envelope.Success(data));
    public static string Fail(string code, string message) => McpProtocol.Serialize(Envelope.Fail(code, message));
}
