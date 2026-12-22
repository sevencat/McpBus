using System.Text;
using McpBus.Issues;
using McpBus.Proxy;

// McpBus.Proxy（设计 §8.6）：stdio MCP <-> HTTP /mcp 透传。
// IDE 以 stdio 启动本进程；每行一条 JSON-RPC 消息原样 POST 到 {server}/mcp，返回响应写回 stdout。
// 核心在 McpProxy（可被测试直接实例化），这里只做参数解析与 stdio 循环。

var server = Environment.GetEnvironmentVariable("MCPBUS_SERVER") ?? McpProxy.DefaultServer;
var workspace = Environment.GetEnvironmentVariable("MCPBUS_WORKSPACE") ?? "";
var cliToken = (string?)null;
var ideBridge = false;
var sseProgress = args.Contains("--sse-progress") ||
    Environment.GetEnvironmentVariable("MCPBUS_SSE_PROGRESS") == "1";
var failOpen = false;
var dataDir = Environment.GetEnvironmentVariable("MCPBUS_DATA_DIR");
var ideAcpRoot = Environment.GetEnvironmentVariable("MCPBUS_IDE_ACP_ROOT") ?? IdeAcpScanner.DefaultRoot;
var bridgeId = $"proxy-{Environment.ProcessId}";

for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    string Next() => i + 1 < args.Length ? args[++i] : "";
    switch (arg)
    {
        case "--server": server = Next(); break;
        case "--workspace": workspace = Next(); break;
        case "--token": cliToken = Next(); break;
        case "--data-dir": dataDir = Next(); break;
        case "--ide-bridge": ideBridge = true; break;
        case "--ide-acp": ideAcpRoot = Next(); break;
        case "--bridge-id": bridgeId = Next(); break;
        case "--fail-open": failOpen = true; break;
        case "--help":
        case "-h":
            Console.Error.WriteLine("""
                McpBus.Proxy - stdio MCP 透传到 McpBus.Server (POST /mcp)
                用法: McpBus.Proxy [--server http://127.0.0.1:5188] [--workspace DIR] [--token TOKEN]
                                   [--data-dir DIR] [--ide-bridge] [--ide-acp DIR] [--bridge-id ID]
                                   [--sse-progress] [--fail-open]
                token 缺省读 <DataDir>/server.token 或环境变量 MCPBUS_TOKEN。
                --ide-bridge 开启本机 IDE 事件旁路（读写 ~/.codebuddy/ide-acp/*.json 并转发 /api/ide/*）。
                --sse-progress 订阅 /api/events 并把 Server 事件转成 MCP notifications/progress。
                """);
            return 0;
    }
}

var token = ServerToken.FindForProxy(cliToken, dataDir);
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(30) };
var proxy = new McpProxy(http, server, workspace, token, ideBridge, failOpen, Console.Error);
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
var stdout = Console.Out;
var stdoutLock = new object();
proxy.OnNotification = text =>
{
    lock (stdoutLock) { stdout.WriteLine(text); stdout.Flush(); }
};

Task? sseLoop = null;
if (sseProgress) sseLoop = Task.Run(() => proxy.RunSseProgressAsync(cts.Token), cts.Token);

IdeBridge? bridge = null;
Task? bridgeLoop = null;
if (ideBridge)
{
    bridge = new IdeBridge(new IdeBridgeOptions
    {
        Server = server,
        Token = token,
        AcpRoot = ideAcpRoot,
        BridgeId = bridgeId,
        HttpClient = http,
        Stderr = Console.Error
    });
    bridgeLoop = Task.Run(() => bridge.RunAsync(cts.Token), cts.Token);
}

using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

while (await stdin.ReadLineAsync() is { } line)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    string? response;
    try
    {
        response = await proxy.HandleLineAsync(line, cts.Token);
    }
    catch (OperationCanceledException)
    {
        break;
    }
    if (response is null) continue;

    lock (stdoutLock)
    {
        stdout.WriteLine(response);
        stdout.Flush();
    }
}

cts.Cancel();
if (sseLoop is not null)
{
    try { await Task.WhenAny(sseLoop, Task.Delay(1000)).ConfigureAwait(false); } catch { }
}
if (bridgeLoop is not null)
{
    try { await Task.WhenAny(bridgeLoop, Task.Delay(1000)).ConfigureAwait(false); } catch { }
}
if (bridge is not null) await bridge.DisposeAsync().ConfigureAwait(false);
return 0;
