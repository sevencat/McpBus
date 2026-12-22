using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BeadSharp.Core.Auth;
using BeadSharp.Server;
using Xunit;

namespace McpBus.Tests;

/// <summary>
/// M2.5 内嵌 bds-server 端点兼容层回归（设计 §8.4）：
/// /health、/v1/context、/v1/projects、/v1/rpc（含 X-BeadSharp-Project）、/beads 前缀、
/// Basic 认证成功/失败、X-Api-Key 成功/失败、PBKDF2 users.json 与凭证缓存命中、项目级授权。
/// </summary>
public sealed class BeadServerCompatTests : IAsyncLifetime
{
    private readonly TestWorkspace _ws = new();
    private TestHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        _ws.Dispose();
    }

    private static HttpRequestMessage JsonRequest(HttpMethod method, string path, string json, string? authorization = null,
        string? apiKey = null, string? project = null)
    {
        var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (apiKey is not null) request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        if (project is not null) request.Headers.TryAddWithoutValidation("X-BeadSharp-Project", project);
        return request;
    }

    private static string Basic(string user, string password) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));

    private static async Task<JsonDocument> SendJsonAsync(HttpClient client, HttpRequestMessage request)
    {
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text);
    }

    // ── 开放模式：/health、/v1/context、/v1/projects、/v1/rpc 与 /beads 前缀 ──

    [Theory]
    [InlineData("/health")]
    [InlineData("/beads/health")]
    public async Task Health_is_open_and_returns_ok(string path)
    {
        using var client = _host.Client(withToken: false);
        Assert.Equal("ok", await client.GetStringAsync(path));
    }

    [Theory]
    [InlineData("/v1/context")]
    [InlineData("/beads/v1/context")]
    public async Task Context_reports_bds_server_identity_and_open_auth(string path)
    {
        using var client = _host.Client(withToken: false);
        using var doc = await _host.GetJsonAsync(path, client);
        var root = doc.RootElement;

        Assert.Equal("bds-server", root.GetProperty("server").GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("version").GetString()));
        Assert.Equal("open", root.GetProperty("auth").GetString());
        Assert.Equal("anonymous", root.GetProperty("user").GetString());
        Assert.Equal(_host.DataDir, root.GetProperty("root").GetString());
    }

    [Theory]
    [InlineData("/v1/projects")]
    [InlineData("/beads/v1/projects")]
    public async Task Projects_lists_shared_database_and_projects(string path)
    {
        using var client = _host.Client(withToken: false);
        using var before = await _host.GetJsonAsync(path, client);
        Assert.Equal(JsonValueKind.Object, before.RootElement.ValueKind);

        // /v1/rpc 创建一个项目（X-BeadSharp-Project），随后 /v1/projects 可见。
        using var rpc = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, "/v1/rpc", """{"op":"meta.set","args":{"key":"k","value":"v"}}""", project: "compat-proj"));
        Assert.True(rpc.RootElement.GetProperty("ok").GetBoolean());

        using var after = await _host.GetJsonAsync(path, client);
        Assert.True(after.RootElement.TryGetProperty("compat-proj", out var db));
        Assert.EndsWith(ProjectRegistry.SharedDatabaseFileName, db.GetString()!);
    }

    [Theory]
    [InlineData("/v1/rpc")]
    [InlineData("/beads/v1/rpc")]
    public async Task Rpc_respects_X_BeadSharp_Project_and_isolates_tenants(string path)
    {
        using var client = _host.Client(withToken: false);

        using var setA = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, path,
            """{"op":"meta.set","args":{"key":"tenant-key","value":"value-A"}}""", project: "tenant-a"));
        using var setB = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, path,
            """{"op":"meta.set","args":{"key":"tenant-key","value":"value-B"}}""", project: "tenant-b"));
        Assert.True(setA.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(setB.RootElement.GetProperty("ok").GetBoolean());

        using var getA = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, path,
            """{"op":"meta.get","args":{"id":"tenant-key"}}""", project: "tenant-a"));
        using var getB = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, path,
            """{"op":"meta.get","args":{"id":"tenant-key"}}""", project: "tenant-b"));
        Assert.Equal("value-A", getA.RootElement.GetProperty("result").GetString());
        Assert.Equal("value-B", getB.RootElement.GetProperty("result").GetString());

        // body.project 可作默认项目，但 X-BeadSharp-Project 优先。
        using var headerWins = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, path,
            """{"op":"meta.get","project":"tenant-b","args":{"id":"tenant-key"}}""", project: "tenant-a"));
        Assert.Equal("value-A", headerWins.RootElement.GetProperty("result").GetString());

        using var bad = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, path, "not-json"));
        Assert.False(bad.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("invalid", bad.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Beads_ui_redirects_to_web_console()
    {
        using var client = _host.Client(withToken: false);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var redirecting = new HttpClient(handler) { BaseAddress = client.BaseAddress };
        using var response = await redirecting.GetAsync("/beads/ui");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/ui", response.Headers.Location?.OriginalString);
    }

    // ── Basic / X-Api-Key / PBKDF2 / 缓存 ────────────────────

    [Fact]
    public async Task Basic_auth_success_failure_pbkdf2_users_json_and_cache_hit()
    {
        var usersPath = Path.Combine(_ws.DataDir, "users.json");
        var seed = new UserStore(usersPath);
        seed.SetPassword("alice", "correct-horse-battery", ["compat-proj"]);
        seed.SetPassword("bob", "bob-password");
        Assert.Equal(2, seed.Count);

        // users.json 只存 PBKDF2 盐/哈希，不存明文；iterations 为 210000。
        var raw = await File.ReadAllTextAsync(usersPath);
        Assert.DoesNotContain("correct-horse-battery", raw);
        Assert.Contains("210000", raw);
        Assert.Equal(AuthOutcome.Ok, seed.Verify("alice", "correct-horse-battery"));
        Assert.Equal(AuthOutcome.BadPassword, seed.Verify("alice", "wrong"));
        Assert.Equal(AuthOutcome.UnknownUser, seed.Verify("ghost", "wrong"));

        await using var host = await TestHost.StartAsync(c => c.BdsUsersPath = usersPath);
        using var client = host.Client(withToken: false);

        // 无认证 / 错误密码 / 未知用户 → 401 + WWW-Authenticate: Basic
        foreach (var auth in new[] { null, Basic("alice", "wrong"), Basic("ghost", "wrong"), "Bearer nope" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/context");
            if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Contains("Basic", response.Headers.WwwAuthenticate.ToString());
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("unauthorized", doc.RootElement.GetProperty("code").GetString());
        }

        // 用 bob（可访问所有项目）建立两个项目：alice 只应看到 compat-proj。
        foreach (var project in new[] { "compat-proj", "other-proj" })
        {
            using var created = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, "/beads/v1/rpc",
                """{"op":"meta.set","args":{"key":"setup","value":"1"}}""",
                authorization: Basic("bob", "bob-password"), project: project));
            Assert.True(created.RootElement.GetProperty("ok").GetBoolean());
        }

        // 正确 Basic → 200；重复请求命中 PBKDF2 凭证缓存（不再重复 Derive）。
        using (var context = await GetJsonAsync(host, "/v1/context", Basic("alice", "correct-horse-battery")))
        {
            Assert.Equal("basic", context.RootElement.GetProperty("auth").GetString());
            Assert.Equal("alice", context.RootElement.GetProperty("user").GetString());
        }
        var verifications = host.Host.Authorizer.Pbkdf2Verifications;
        Assert.True(verifications >= 2);
        for (var i = 0; i < 3; i++)
        {
            using var ok = await GetJsonAsync(host, "/beads/v1/projects", Basic("alice", "correct-horse-battery"));
            var projects = ok.RootElement;
            Assert.True(projects.TryGetProperty("compat-proj", out _));
            Assert.False(projects.TryGetProperty("other-proj", out _));
        }
        Assert.Equal(verifications, host.Host.Authorizer.Pbkdf2Verifications);
        Assert.True(host.Host.Authorizer.CacheHits >= 3);

        // 项目级授权：alice 仅能访问 compat-proj；访问 other-proj → 403 forbidden。
        using (var forbidden = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, "/beads/v1/rpc",
            """{"op":"meta.get","args":{"id":"k"}}""", authorization: Basic("alice", "correct-horse-battery"), project: "other-proj")))
        {
            Assert.False(forbidden.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("forbidden", forbidden.RootElement.GetProperty("code").GetString());
        }
        using (var allowed = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, "/v1/rpc",
            """{"op":"meta.set","args":{"key":"k","value":"v"}}""", authorization: Basic("bob", "bob-password"), project: "other-proj")))
        {
            Assert.True(allowed.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    [Fact]
    public async Task X_Api_Key_success_and_failure_and_session_cookie()
    {
        var usersPath = Path.Combine(_ws.DataDir, "apikey-users.json");
        var seed = new UserStore(usersPath);
        seed.SetPassword("carol", "carol-secret");

        await using var host = await TestHost.StartAsync(c =>
        {
            c.BdsUsersPath = usersPath;
            c.BdsApiKey = "s3cret-api-key";
        });
        using var client = host.Client(withToken: false);

        // 错误 X-Api-Key / 无凭证 → 401
        foreach (var key in new[] { null, "wrong-key" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/beads/v1/context");
            if (key is not null) request.Headers.TryAddWithoutValidation("X-Api-Key", key);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // 正确 X-Api-Key → 200，user=service
        using (var ctx = await GetJsonAsync(host, "/beads/v1/context", apiKey: "s3cret-api-key"))
        {
            Assert.Equal("service", ctx.RootElement.GetProperty("user").GetString());
            Assert.Equal("basic", ctx.RootElement.GetProperty("auth").GetString());
        }
        using (var projects = await GetJsonAsync(host, "/v1/projects", apiKey: "s3cret-api-key"))
        {
            Assert.Equal(JsonValueKind.Object, projects.RootElement.ValueKind);
        }
        using (var rpc = await SendJsonAsync(client, JsonRequest(HttpMethod.Post, "/beads/v1/rpc",
            """{"op":"meta.set","args":{"key":"api","value":"ok"}}""", apiKey: "s3cret-api-key", project: "api-proj")))
        {
            Assert.True(rpc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Web UI 会话 cookie（基于同一 users.json）同样被兼容端点接受。
        using var loginRequest = JsonRequest(HttpMethod.Post, "/v1/session",
            """{"user":"carol","password":"carol-secret"}""");
        using var loginResponse = await client.SendAsync(loginRequest);
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var setCookie = Assert.Single(loginResponse.Headers.GetValues("Set-Cookie"));
        var cookiePair = setCookie.Split(';')[0];
        Assert.StartsWith(SessionTokens.CookieName + "=", cookiePair);
        using var cookieRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/context");
        cookieRequest.Headers.TryAddWithoutValidation("Cookie", cookiePair);
        using (var response = await client.SendAsync(cookieRequest))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("carol", doc.RootElement.GetProperty("user").GetString());
        }
    }

    private static async Task<JsonDocument> GetJsonAsync(TestHost host, string path, string? authorization = null,
        string? apiKey = null)
    {
        using var client = host.Client(withToken: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (apiKey is not null) request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        return await SendJsonAsync(client, request);
    }
}
