using System.Net;
using System.Text;
using System.Text.Json;
using McpBus.Router;
using McpBus.Server;
using Xunit;

namespace McpBus.Tests;

/// <summary>M4 配置模型（设计 §9.2 / §9.6）：servers.json / rules.json 解析、严格校验 fail fast、
/// 占位符与 env 白名单、GET /api/rules、PUT /api/rules/{name} 校验落盘且不热更新、密钥不泄露。</summary>
public sealed class RouterConfigTests : IDisposable
{
    private readonly TestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private string McpDir => Path.Combine(_ws.DataDir, "mcp");
    private string ServersPath => Path.Combine(McpDir, "servers.json");
    private string RulesPath => Path.Combine(McpDir, "rules.json");

    private void WriteConfig(string file, string content)
    {
        Directory.CreateDirectory(McpDir);
        File.WriteAllText(file, content, Encoding.UTF8);
    }

    private static string DesignServersJson() => """
        {
          "servers": {
            "playwright": {
              "type": "stdio",
              "command": "npx",
              "args": ["@playwright/mcp@latest"],
              "env": { "BROWSER": "chromium" },
              "cwd": "${workspace}",
              "tools": { "mode": "all" },
              "startup": "lazy",
              "idleTimeoutSec": 900,
              "callTimeoutMs": 120000
            },
            "docs": { "type": "http", "url": "http://127.0.0.1:7777/mcp", "headers": {} },
            "test-runner": {
              "type": "stdio",
              "command": "node",
              "args": ["${workspace}/tools/test-mcp.js"],
              "env": { "MCPBUS_JOB": "${jobId}" },
              "tools": { "mode": "allowlist", "names": ["run_tests", "get_failure_report"] }
            }
          }
        }
        """;

    private static string DesignRulesJson() => """
        {
          "ruleSets": {
            "testing": {
              "description": "测试/QA 阶段使用的工具",
              "rules": [
                {
                  "match": { "stage": ["qa"], "tool": ["playwright.*", "run_tests"] },
                  "route": { "server": "test-runner", "stripPrefix": true }
                },
                {
                  "match": { "stage": ["qa"], "tool": ["mcp__git__push"] },
                  "route": { "deny": true }
                }
              ]
            },
            "coding": {
              "rules": [
                { "match": { "stage": ["coding"], "tool": ["mcp__*"] }, "route": { "server": "by-prefix" } }
              ]
            }
          },
          "workspaceOverrides": {
            "f:\\github\\myproj": { "enabledRuleSets": ["coding", "testing"], "extraServers": ["docs"] }
          },
          "default": { "stageRules": { "coding": ["coding"], "qa": ["testing"] } }
        }
        """;

    [Fact]
    public void Load_parses_design_sample_and_supports_mcpServers_key()
    {
        WriteConfig(ServersPath, DesignServersJson()
            .Replace("\"servers\": {", "\"mcpServers\": {"));
        WriteConfig(RulesPath, "{\n  // 注释与尾逗号应被容忍\n  \"ruleSets\": {}," +
            " \"fallback\": \"by-prefix\",\n}");

        var store = McpConfigStore.Load(_ws.DataDir);

        Assert.Equal(3, store.Servers.AllServers().Count);
        Assert.Equal(["@playwright/mcp@latest"], store.Servers.AllServers()["playwright"].Args);
        Assert.Equal(["run_tests", "get_failure_report"], store.Servers.AllServers()["test-runner"].Tools.Names);
        Assert.Equal("by-prefix", store.Rules.Fallback);
        Assert.Equal(16, store.EffectiveVersion.Length);
        Assert.NotEqual("", store.EffectiveAt);
        Assert.False(store.View().RestartRequired);
    }

    [Theory]
    [InlineData("servers.json", "{ broken json", "解析失败")]
    [InlineData("servers.json", "{\"servers\":{\"x\":{\"type\":\"stdio\",\"command\":\"npx\",\"tools\":{\"mode\":\"bogus\"}}}}", "tools.mode")]
    [InlineData("servers.json", "{\"servers\":{\"x\":{\"type\":\"stdio\",\"command\":\"npx\",\"tools\":{\"mode\":\"regex\",\"pattern\":\"[\"}}}}", "tools.pattern")]
    [InlineData("servers.json", "{\"servers\":{\"x\":{\"type\":\"stdio\",\"command\":\"\",\"idleTimeoutSec\":0}}}", "command")]
    [InlineData("servers.json", "{\"servers\":{\"x\":{\"type\":\"ftp\",\"url\":\"ftp://x\"}}}", "type")]
    [InlineData("servers.json", "{\"servers\":{\"x\":{\"type\":\"http\",\"url\":\"not-a-url\"}}}", "url")]
    [InlineData("rules.json", "{\"ruleSets\":{\"s\":{\"rules\":[{\"match\":{}, \"route\":{\"deny\":true,\"server\":\"by-prefix\"}}]}}}", "route")]
    [InlineData("rules.json", "{\"ruleSets\":{\"s\":{\"rules\":[{\"match\":{\"stage\":[\"bogus\"]}, \"route\":{\"deny\":true}}]}}}", "stage")]
    [InlineData("rules.json", "{\"ruleSets\":{\"s\":{\"rules\":[{\"match\":{}, \"route\":{\"server\":\"ghost\"}}]}}}", "不存在的上游")]
    [InlineData("rules.json", "{\"default\":{\"stageRules\":{\"qa\":[\"ghost\"]}}}", "不存在的 ruleSet")]
    [InlineData("rules.json", "{\"fallback\":\"anything\"}", "fallback")]
    public void Load_fails_fast_on_bad_config(string file, string content, string expectedFragment)
    {
        WriteConfig(file == "servers.json" ? ServersPath : RulesPath, content);
        if (file == "servers.json" && !File.Exists(RulesPath)) WriteConfig(RulesPath, "{}");
        if (file == "rules.json" && !File.Exists(ServersPath)) WriteConfig(ServersPath, "{}");

        var ex = Assert.Throws<ConfigValidationException>(() => McpConfigStore.Load(_ws.DataDir));
        Assert.Contains(expectedFragment, ex.Message);
    }

    [Fact]
    public void Host_build_refuses_to_start_on_bad_config()
    {
        WriteConfig(ServersPath, "{ broken");
        var config = new ServerConfig { DataDir = _ws.DataDir, Port = 59999 };

        Assert.Throws<ConfigValidationException>(() => McpBusHost.Build(config));
    }

    [Fact]
    public void Placeholders_resolve_all_variables_and_keep_effective_snapshot_immutable()
    {
        var old = Environment.GetEnvironmentVariable("MCPBUS_TEST_PLACEHOLDER_HOST");
        Environment.SetEnvironmentVariable("MCPBUS_TEST_PLACEHOLDER_HOST", "env-host");
        try
        {
            WriteConfig(ServersPath, """
                {
                  "servers": {
                    "runner": {
                      "type": "stdio",
                      "command": "node",
                      "args": ["${workspace}/tools/${workspaceName}.js", "${jobId}", "${jobWorkDir}"],
                      "env": { "HOST": "${env.MCPBUS_TEST_PLACEHOLDER_HOST}", "DATA": "${dataDir}" },
                      "cwd": "${jobWorkDir}"
                    },
                    "docs": { "type": "http", "url": "http://${env.MCPBUS_TEST_PLACEHOLDER_HOST}:7777/mcp" }
                  }
                }
                """);
            WriteConfig(RulesPath, "{}");
            var store = McpConfigStore.Load(_ws.DataDir);

            var ctx = new PlaceholderContext
            {
                WorkspacePath = _ws.Root,
                DataDir = _ws.DataDir,
                JobId = "job-9",
                JobWorkDir = Path.Combine(_ws.DataDir, "jobs", "job-9")
            };
            var resolved = store.ResolveServer("runner", ctx);

            Assert.Equal($"{_ws.Root}/tools/{Path.GetFileName(_ws.Root)}.js", resolved.Args[0]);
            Assert.Equal("job-9", resolved.Args[1]);
            Assert.Equal(ctx.JobWorkDir, resolved.Args[2]);
            Assert.Equal("env-host", resolved.Env["HOST"]);
            Assert.Equal(_ws.DataDir, resolved.Env["DATA"]);
            Assert.Equal(ctx.JobWorkDir, resolved.Cwd);
            Assert.Equal("http://env-host:7777/mcp", store.ResolveServer("docs", ctx).Url);
            // 非 QA 阶段 jobId / jobWorkDir 为空串
            var coding = store.ResolveServer("runner", ctx with { JobId = "", JobWorkDir = "" });
            Assert.Equal("", coding.Args[1]);
            Assert.Equal("", coding.Cwd);
            // 启动快照未被修改
            Assert.Equal("${jobId}", store.Servers.AllServers()["runner"].Args[1]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MCPBUS_TEST_PLACEHOLDER_HOST", old);
        }
    }

    [Fact]
    public void PrepareProcessEnv_only_inherits_allowlist_and_explicit_env()
    {
        var old = Environment.GetEnvironmentVariable("MCPBUS_SECRET_SENTINEL");
        Environment.SetEnvironmentVariable("MCPBUS_SECRET_SENTINEL", "super-secret-value");
        try
        {
            WriteConfig(ServersPath, """
                {"servers":{"x":{"type":"stdio","command":"node","env":{"EXPLICIT":"ok"}}}}
                """);
            WriteConfig(RulesPath, "{}");
            var store = McpConfigStore.Load(_ws.DataDir);
            var resolved = store.ResolveServer("x", new PlaceholderContext { WorkspacePath = _ws.Root, DataDir = _ws.DataDir });

            var env = PlaceholderResolver.PrepareProcessEnv(resolved);

            Assert.Equal("ok", env["EXPLICIT"]);
            Assert.NotNull(env["PATH"]);
            Assert.False(env.ContainsKey("MCPBUS_SECRET_SENTINEL"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MCPBUS_SECRET_SENTINEL", old);
        }
    }

    [Fact]
    public void ResolveServer_rejects_empty_command_after_substitution()
    {
        WriteConfig(ServersPath, """
            {"servers":{"x":{"type":"stdio","command":"${env.MCPBUS_MISSING_CMD_FOR_TEST}"}}}
            """);
        WriteConfig(RulesPath, "{}");
        var store = McpConfigStore.Load(_ws.DataDir);

        var ex = Assert.Throws<ConfigValidationException>(() => store.ResolveServer("x",
            new PlaceholderContext { WorkspacePath = _ws.Root, DataDir = _ws.DataDir }));
        Assert.Contains("command 占位符替换后为空", ex.Message);
    }

    [Fact]
    public async Task Get_rules_returns_effective_version_and_time()
    {
        WriteConfig(ServersPath, DesignServersJson());
        WriteConfig(RulesPath, DesignRulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);

        using var doc = await host.GetJsonAsync("/api/rules");
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        var data = root.GetProperty("data");
        Assert.Equal(16, data.GetProperty("effectiveVersion").GetString()!.Length);
        Assert.NotEqual("", data.GetProperty("effectiveAt").GetString());
        Assert.False(data.GetProperty("restartRequired").GetBoolean());
        Assert.True(data.GetProperty("ruleSets").TryGetProperty("testing", out _));
        Assert.Equal("coding", data.GetProperty("default").GetProperty("stageRules").GetProperty("coding")[0].GetString());
        Assert.DoesNotContain("BROWSER", data.GetRawText());
    }

    [Fact]
    public async Task Put_rules_validates_saves_and_requires_restart_without_hot_reload()
    {
        WriteConfig(ServersPath, DesignServersJson());
        WriteConfig(RulesPath, DesignRulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();

        var set = new
        {
            description = "更新的测试规则集",
            rules = new[]
            {
                new { match = new { stage = new[] { "qa" }, tool = new[] { "run_tests" } },
                      route = new { server = "test-runner" } }
            }
        };
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/rules/testing")
        {
            Content = new StringContent(JsonSerializer.Serialize(set), Encoding.UTF8, "application/json")
        };
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var saved = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("已保存，重启后生效", saved.RootElement.GetProperty("data").GetProperty("message").GetString());
        Assert.True(saved.RootElement.GetProperty("data").GetProperty("restartRequired").GetBoolean());

        // 生效视图不变（不热更新）
        using var view = await host.GetJsonAsync("/api/rules", client);
        var data = view.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("restartRequired").GetBoolean());
        Assert.Equal(2, data.GetProperty("ruleSets").GetProperty("testing").GetProperty("rules").GetArrayLength());

        // 磁盘已落盘；重启加载后生效版本变化
        var reloaded = McpConfigStore.Load(_ws.DataDir);
        Assert.Single(reloaded.Rules.RuleSets["testing"].Rules);
        Assert.NotEqual(data.GetProperty("effectiveVersion").GetString(), reloaded.EffectiveVersion);
    }

    [Fact]
    public async Task Put_rules_rejects_invalid_config_without_writing()
    {
        WriteConfig(ServersPath, DesignServersJson());
        WriteConfig(RulesPath, DesignRulesJson());
        var before = await File.ReadAllTextAsync(RulesPath);
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();

        var bad = new
        {
            rules = new[]
            {
                new { match = new { stage = new[] { "qa" } }, route = new { server = "ghost-upstream" } }
            }
        };
        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Put, "/api/rules/bad")
        {
            Content = new StringContent(JsonSerializer.Serialize(bad), Encoding.UTF8, "application/json")
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await File.ReadAllTextAsync(RulesPath));
    }

    [Fact]
    public async Task Put_rules_full_files_validate_cross_references_and_save()
    {
        WriteConfig(ServersPath, DesignServersJson());
        WriteConfig(RulesPath, DesignRulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();

        // servers 全量保存：新规则仍引用 test-runner，若删掉该上游应拒绝
        var badServers = JsonSerializer.Serialize(new
        {
            servers = new Dictionary<string, object> { ["docs"] = new { type = "http", url = "http://127.0.0.1:7777/mcp" } }
        });
        using var badResp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Put, "/api/rules/servers")
        {
            Content = new StringContent(badServers, Encoding.UTF8, "application/json")
        });
        Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);

        // rules 全量保存：合法配置落盘，生效视图不变
        var newRules = JsonSerializer.Serialize(new
        {
            ruleSets = new Dictionary<string, object>
            {
                ["testing"] = new
                {
                    rules = new[] { new { match = new { stage = new[] { "qa" } }, route = new { server = "test-runner" } } }
                }
            },
            fallback = "by-prefix"
        });
        using var okResp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Put, "/api/rules/rules")
        {
            Content = new StringContent(newRules, Encoding.UTF8, "application/json")
        });
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        Assert.Equal("by-prefix", McpConfigStore.Load(_ws.DataDir).Rules.Fallback);
        Assert.Null(host.Host.McpConfig.Rules.Fallback); // 不热更新
    }

    [Fact]
    public void Validation_errors_never_expose_secret_values()
    {
        const string secret = "sk-mcpbus-secret-never-log";
        WriteConfig(ServersPath, JsonSerializer.Serialize(new
        {
            servers = new Dictionary<string, object>
            {
                ["docs"] = new
                {
                    type = "http",
                    url = "http://127.0.0.1:7777/mcp",
                    headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + secret }
                }
            }
        }));
        WriteConfig(RulesPath, """{"ruleSets":{"s":{"rules":[{"match":{},"route":{"server":"ghost"}}]}}}""");

        var ex = Assert.Throws<ConfigValidationException>(() => McpConfigStore.Load(_ws.DataDir));
        Assert.DoesNotContain(secret, ex.Message);
        Assert.DoesNotContain(secret, string.Join("; ", ex.Errors));
    }
}
