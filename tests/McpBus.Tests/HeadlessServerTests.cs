using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using McpBus.Issues;
using McpBus.Server;
using Xunit;

namespace McpBus.Tests;

/// <summary>M6 --headless Server 独立宿主与远程安全（设计 §4.2 / §8.6）：参数解析、非 loopback 强制 token、
/// TLS PEM 证书对、真实子进程启动并提供 /api/health 与 /mcp。</summary>
public sealed class HeadlessServerTests : IDisposable
{
    private readonly TestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private static string ServerDll => Path.Combine(AppContext.BaseDirectory, "McpBus.Server.dll");
    private static string DotnetExe => Environment.ProcessPath?.Contains("dotnet", StringComparison.OrdinalIgnoreCase) == true
        ? Environment.ProcessPath
        : "dotnet";

    [Fact]
    public void Parse_reads_headless_auth_and_tls_options()
    {
        var cli = ServerCli.Parse([
            "--headless", "--host", "0.0.0.0", "--port", "6199",
            "--data-dir", _ws.DataDir, "--auth", "token", "--token", "my-token",
            "--cert", "cert.pem", "--cert-key", "key.pem", "--allow-unregistered"
        ]);

        Assert.True(cli.Headless);
        Assert.Equal("0.0.0.0", cli.Host);
        Assert.Equal(6199, cli.Port);
        Assert.Equal("token", cli.Auth);
        Assert.Equal("my-token", cli.Token);
        Assert.Equal("cert.pem", cli.CertPath);
        Assert.Equal("key.pem", cli.CertKeyPath);
        Assert.True(cli.AllowUnregistered);
        Assert.Null(ServerCli.Validate(cli));
        var config = ServerCli.ToConfig(cli);
        Assert.Equal("https://0.0.0.0:6199", config.URL);
    }

    [Theory]
    [InlineData("0.0.0.0", "none", "禁止无认证启动")]
    [InlineData("192.168.1.10", "none", "禁止无认证启动")]
    [InlineData("127.0.0.1", "none", null)]
    [InlineData("0.0.0.0", "token", null)]
    [InlineData("127.0.0.1", "basic", "仅支持")]
    public void Validate_enforces_token_on_non_loopback(string host, string auth, string? errorFragment)
    {
        var error = ServerCli.Validate(new ServerCliOptions
        {
            Host = host, Auth = auth, DataDir = _ws.DataDir
        });
        if (errorFragment is null) Assert.Null(error);
        else Assert.Contains(errorFragment, error!);
    }

    [Fact]
    public void Validate_rejects_bad_port_and_single_cert_file()
    {
        Assert.Contains("--port", ServerCli.Validate(new ServerCliOptions { Port = 0, DataDir = _ws.DataDir })!);
        Assert.Contains("--cert-key", ServerCli.Validate(new ServerCliOptions { CertPath = "a.pem", DataDir = _ws.DataDir })!);
    }

    [Fact]
    public void Host_build_refuses_non_loopback_without_auth()
    {
        var config = new ServerConfig
        {
            Host = "0.0.0.0", Port = FreePort(), DataDir = _ws.DataDir, AuthMode = "none"
        };
        var ex = Assert.Throws<InvalidOperationException>(() => McpBusHost.Build(config));
        Assert.Contains("禁止无认证启动", ex.Message);
    }

    [Fact]
    public async Task Loopback_auth_none_allows_anonymous_local_access()
    {
        var config = new ServerConfig
        {
            Host = "127.0.0.1", Port = FreePort(), DataDir = _ws.DataDir, AuthMode = "none"
        };
        await using var host = McpBusHost.Build(config);
        await host.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(host.Url) };
        var resp = await client.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Headless_process_serves_health_and_mcp_with_token()
    {
        var port = FreePort();
        const string token = "headless-test-token";
        using var process = StartServer([
            "--headless", "--host", "127.0.0.1", "--port", port.ToString(),
            "--data-dir", _ws.DataDir, "--auth", "token", "--token", token
        ]);

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await WaitForHealthAsync(client, process);

        var health = await client.GetStringAsync("/api/health");
        Assert.Contains("ok", health);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation(ServerToken.HeaderName, token);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength() >= 7);

        // 无 token 请求应被拒绝
        using var anon = await client.PostAsync("/mcp", new StringContent(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        process.Kill();
    }

    [Fact]
    public async Task Non_loopback_auth_none_process_exits_with_error()
    {
        var (stdout, stderr, exitCode) = await RunServerOnceAsync([
            "--headless", "--host", "0.0.0.0", "--port", FreePort().ToString(),
            "--data-dir", _ws.DataDir, "--auth", "none"
        ]);
        Assert.Equal(2, exitCode);
        Assert.Contains("禁止无认证启动", stderr + stdout);
    }

    [Fact]
    public async Task Tls_pem_pair_enables_https_headless_server()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var certPath = Path.Combine(_ws.DataDir, "server.crt.pem");
        var keyPath = Path.Combine(_ws.DataDir, "server.key.pem");
        File.WriteAllText(certPath, cert.ExportCertificatePem());
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        var port = FreePort();
        const string token = "tls-test-token";
        using var process = StartServer([
            "--headless", "--host", "127.0.0.1", "--port", port.ToString(),
            "--data-dir", _ws.DataDir, "--auth", "token", "--token", token,
            "--cert", certPath, "--cert-key", keyPath
        ]);

        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{port}") };
        await WaitForHealthAsync(client, process);
        Assert.Contains("ok", await client.GetStringAsync("/api/health"));
        process.Kill();
    }

    private sealed class ServerProcess : IDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _stderr = new();
        private readonly object _gate = new();
        private readonly Task _drain;

        public ServerProcess(Process process)
        {
            _process = process;
            _drain = Task.Run(async () =>
            {
                var buffer = new char[256];
                while (true)
                {
                    var read = await _process.StandardError.ReadAsync(buffer);
                    if (read == 0) break;
                    lock (_gate) _stderr.Append(buffer, 0, read);
                }
            });
        }

        public bool HasExited => _process.HasExited;
        public int ExitCode => _process.ExitCode;
        public string Stderr { get { lock (_gate) return _stderr.ToString(); } }

        public void Kill()
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
        }

        public void Dispose()
        {
            Kill();
            _drain.Wait(TimeSpan.FromSeconds(2));
            _process.Dispose();
        }
    }

    private static ServerProcess StartServer(string[] args) => new(StartRawProcess(args));

    private static Process StartRawProcess(string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = DotnetExe,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(ServerDll);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return Process.Start(psi) ?? throw new InvalidOperationException("无法启动 McpBus.Server 子进程");
    }

    private static async Task<(string Stdout, string Stderr, int ExitCode)> RunServerOnceAsync(string[] args)
    {
        using var process = StartRawProcess(args);
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (stdout, stderr, process.ExitCode);
    }

    private static async Task WaitForHealthAsync(HttpClient client, ServerProcess process)
    {
        string? lastError = null;
        for (var i = 0; i < 40; i++)
        {
            if (process.HasExited)
                throw new InvalidOperationException($"McpBus.Server 提前退出 ({process.ExitCode}): {process.Stderr}");
            try
            {
                var resp = await client.GetAsync("/api/health");
                if (resp.IsSuccessStatusCode) return;
            }
            catch (Exception ex)
            {
                lastError = ex.InnerException is not null ? $"{ex.Message} -> {ex.InnerException.Message}" : ex.Message;
            }
            await Task.Delay(150);
        }
        throw new TimeoutException($"McpBus.Server --headless 启动超时: {lastError} | stderr: {process.Stderr}");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
