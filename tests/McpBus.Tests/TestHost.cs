using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McpBus.Issues;
using McpBus.Server;

namespace McpBus.Tests;

/// <summary>测试用临时工作区/数据目录，以及真实启动的 <see cref="McpBusHost"/>。</summary>
internal sealed class TestWorkspace : IDisposable
{
    public string Root { get; }
    public string DataDir { get; set; }

    public TestWorkspace(string? name = null)
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "mcpbus-tests", name ?? Guid.NewGuid().ToString("N")[..10]);
        Root = Path.Combine(baseDir, "ws");
        DataDir = Path.Combine(baseDir, "data");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(DataDir);
    }

    public string IssueDb => Path.Combine(Root, ".bdsharp", "bdsharp.db");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // 测试清理失败不影响结果（BeadSharp 可能仍持有 SQLite 文件句柄）。
        }
    }
}

/// <summary>可自定义 QA 结果的执行器（测试门禁用，不走子进程）。</summary>
internal sealed class FakeQaRunner : IQaRunner
{
    private readonly Func<QaRunRequest, QaRunOutcome> _outcome;
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeQaRunner(Func<QaRunRequest, QaRunOutcome> outcome) => _outcome = outcome;

    public string Name => "fake";

    public Task Entered => _entered.Task;

    public Task<QaRunOutcome> RunAsync(QaRunRequest request, CancellationToken cancellationToken)
    {
        _entered.TrySetResult();
        return Task.FromResult(_outcome(request));
    }
}

/// <summary>放行前会阻塞的 QA 执行器，用来测 QA_BUSY。</summary>
internal sealed class BlockingQaRunner : IQaRunner
{
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Name => "blocking";

    public async Task<QaRunOutcome> RunAsync(QaRunRequest request, CancellationToken cancellationToken)
    {
        Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new QaRunOutcome("passed", "blocking passed", 0, "blocking passed");
    }
}

/// <summary>真实启动的 McpBusHost（随机空闲端口），提供带 token 的 HttpClient。</summary>
internal sealed class TestHost : IAsyncDisposable
{
    public McpBusHost Host { get; }
    public string BaseUrl => Host.Url;
    public string Token => Host.Token;
    public string DataDir => Host.DataDir;
    public string WorkDir { get; }
    public string IssueDb => Path.Combine(WorkDir, ".bdsharp", "bdsharp.db");

    private TestHost(McpBusHost host, string workDir)
    {
        Host = host;
        WorkDir = workDir;
    }

    public static async Task<TestHost> StartAsync(Action<ServerConfig>? configure = null)
    {
        var port = FreePort();
        var baseDir = Path.Combine(Path.GetTempPath(), "mcpbus-tests", "host-" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(baseDir, "data");
        var workspace = Path.Combine(baseDir, "ws");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspace);

        var config = new ServerConfig
        {
            Host = "127.0.0.1",
            Port = port,
            DataDir = dataDir,
            WorkspacePath = "",
            QaRunner = "stub",
            AutoAdvanceTickSeconds = 0, // 测试用显式 fake tick，避免后台 5 秒巡检造成竞态
        };
        configure?.Invoke(config);

        var host = McpBusHost.Build(config);
        await host.StartAsync().ConfigureAwait(false);
        return new TestHost(host, workspace);
    }

    public HttpClient Client(bool withToken = true)
    {
        var client = new HttpClient { BaseAddress = new Uri(BaseUrl) };
        if (withToken)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(ServerToken.HeaderName, Token);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }
        return client;
    }

    public async Task<JsonDocument> GetJsonAsync(string path, HttpClient? client = null)
    {
        var owned = client is null;
        var c = client ?? Client();
        try
        {
            var response = await c.GetAsync(path).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return JsonDocument.Parse(text);
        }
        finally
        {
            if (owned) c.Dispose();
        }
    }

    public async Task<(int Status, string Body)> PostRawAsync(string path, string json, HttpClient? client = null)
    {
        var owned = client is null;
        var c = client ?? Client();
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await c.PostAsync(path, content).ConfigureAwait(false);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
        finally
        {
            if (owned) c.Dispose();
        }
    }

    public async Task<JsonDocument> PostJsonAsync(string path, object body, HttpClient? client = null)
    {
        var (_, text) = await PostRawAsync(path, JsonSerializer.Serialize(body), client).ConfigureAwait(false);
        return JsonDocument.Parse(text);
    }

    public async Task<JsonDocument> PutJsonAsync(string path, object body, HttpClient? client = null)
    {
        var owned = client is null;
        var c = client ?? Client();
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            var response = await c.PutAsync(path, content).ConfigureAwait(false);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
        finally
        {
            if (owned) c.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync().ConfigureAwait(false);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
