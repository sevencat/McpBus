using System.Text.Json;
using System.Text.Json.Nodes;
using BeadSharp.Core.Model;
using McpBus.Executors;
using McpBus.Issues;
using McpBus.Router;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>M4 QA 阶段 MCP 配置（设计 §7.1 / §9.7）：
/// 按 stage=qa 生效规则与 servers.json 生成 &lt;DataDir&gt;/jobs/&lt;jobId&gt;/qa-mcp.json，
/// 占位符已解析、仅含允许的上游，经 --mcp-config + --strict-mcp-config 隔离用户全局 MCP。</summary>
public sealed class QaMcpConfigTests
{
    private const string ServersJson = """
        {
          "servers": {
            "test-runner": {
              "type": "stdio",
              "command": "dotnet",
              "args": ["run", "--project", "${workspace}/tools/runner", "--job", "${jobId}"],
              "env": { "MCPBUS_JOB": "${jobId}", "MCPBUS_WORKSPACE": "${workspace}" },
              "cwd": "${jobWorkDir}",
              "tools": { "mode": "allowlist", "names": ["run_tests", "get_failure_report"] }
            },
            "playwright": {
              "type": "http",
              "url": "http://127.0.0.1:9222/mcp",
              "headers": { "X-McpBus-Job": "${jobId}" }
            },
            "git": {
              "type": "stdio",
              "command": "git",
              "args": ["mcp"]
            }
          }
        }
        """;

    private const string RulesJson = """
        {
          "default": { "stageRules": { "coding": ["coding"], "qa": ["testing"] } },
          "ruleSets": {
            "coding": {
              "rules": [
                { "match": { "stage": ["coding"], "tool": ["mcp__git__*"] }, "route": { "server": "by-prefix" } }
              ]
            },
            "testing": {
              "rules": [
                { "match": { "stage": ["qa"], "tool": ["mcp__test-runner__*"] }, "route": { "server": "by-prefix" } },
                { "match": { "stage": ["qa"] }, "route": { "server": "playwright" } }
              ]
            }
          }
        }
        """;

    private static void WriteConfigs(string dataDir, string servers = ServersJson, string rules = RulesJson)
    {
        var mcpDir = Path.Combine(dataDir, "mcp");
        Directory.CreateDirectory(mcpDir);
        File.WriteAllText(Path.Combine(mcpDir, "servers.json"), servers);
        File.WriteAllText(Path.Combine(mcpDir, "rules.json"), rules);
    }

    [Fact]
    public void Qa_config_contains_only_stage_qa_allowed_upstreams_with_resolved_placeholders()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mcpbus-tests", "qa-mcp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            WriteConfigs(dir);
            var store = McpConfigStore.Load(dir);
            var generator = new QaMcpConfigGenerator(store);

            var result = generator.Generate(dir, Path.Combine(dir, "ws"), "job-42", "qa");
            Assert.Equal(Path.Combine(dir, "jobs", "job-42", "qa-mcp.json"), result.Path);
            Assert.True(File.Exists(result.Path));
            Assert.Contains("test-runner", result.Servers);
            Assert.Contains("playwright", result.Servers);
            Assert.DoesNotContain("git", result.Servers);

            using var doc = JsonDocument.Parse(File.ReadAllText(result.Path));
            var servers = doc.RootElement.GetProperty("mcpServers");
            Assert.Equal(2, servers.EnumerateObject().Count());

            var runner = servers.GetProperty("test-runner");
            Assert.Equal("stdio", runner.GetProperty("type").GetString());
            Assert.Equal("dotnet", runner.GetProperty("command").GetString());
            Assert.Equal("job-42", runner.GetProperty("env").GetProperty("MCPBUS_JOB").GetString());
            Assert.Equal(Path.Combine(dir, "jobs", "job-42"), runner.GetProperty("cwd").GetString());
            Assert.Contains("job-42", runner.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray());
            Assert.False(runner.TryGetProperty("startup", out _));
            Assert.False(runner.TryGetProperty("idleTimeoutSec", out _));

            var pw = servers.GetProperty("playwright");
            Assert.Equal("http", pw.GetProperty("type").GetString());
            Assert.Equal("job-42", pw.GetProperty("headers").GetProperty("X-McpBus-Job").GetString());

            // coding 阶段产出不同工具集合（只含 git）。
            var coding = generator.Generate(dir, Path.Combine(dir, "ws"), "job-99", "coding");
            using var codingDoc = JsonDocument.Parse(File.ReadAllText(coding.Path));
            var codingServers = codingDoc.RootElement.GetProperty("mcpServers");
            Assert.Single(codingServers.EnumerateObject());
            Assert.True(codingServers.TryGetProperty("git", out _));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Deny_rule_and_empty_allowlist_exclude_upstreams()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mcpbus-tests", "qa-mcp-deny-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var servers = """
                {
                  "servers": {
                    "test-runner": { "type": "stdio", "command": "dotnet" },
                    "playwright": { "type": "http", "url": "http://127.0.0.1:9222/mcp" }
                  }
                }
                """;
            var rules = """
                {
                  "default": { "stageRules": { "qa": ["testing"] } },
                  "ruleSets": {
                    "testing": {
                      "rules": [
                        { "match": { "stage": ["qa"] }, "route": { "server": "by-prefix" } },
                        { "match": { "stage": ["qa"], "server": ["test-runner"] }, "route": { "deny": true } },
                        { "match": { "stage": ["qa"], "server": ["playwright"] }, "route": { "deny": true } }
                      ]
                    }
                  }
                }
                """;
            WriteConfigs(dir, servers, rules);
            var result = new QaMcpConfigGenerator(McpConfigStore.Load(dir)).Generate(dir, Path.Combine(dir, "ws"), "job-deny");
            using var doc = JsonDocument.Parse(File.ReadAllText(result.Path));
            Assert.Empty(doc.RootElement.GetProperty("mcpServers").EnumerateObject());
            Assert.Contains("strict-mcp-config", result.Policy);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Delegate_testing_generates_qa_mcp_json_and_reaches_executor()
    {
        await using var host = await TestHost.StartAsync(cfg =>
        {
            WriteConfigs(cfg.DataDir);
            cfg.QaRunner = "stub";
        });
        host.Host.Bus.AddWorkspace(host.WorkDir);
        var issue = host.Host.Tasks.CreateTask(host.WorkDir,
            new CreateTaskInput("QA 配置任务", "desc", 1, "task", null, null), "test");
        var claimed = host.Host.Bus.GetNextTask(host.WorkDir, "c-qa", "test");
        Assert.True(claimed.Ok);

        var (envelope, data) = await host.Host.Bus.DelegateTestingAsync(new DelegateTestingArgs
        {
            WorkspacePath = host.WorkDir,
            IssueId = issue.Id,
            FeatureSummary = "test qa-mcp.json"
        });

        Assert.True(envelope.Ok, $"{envelope.Error?.Message} | {data?.ErrorMessage} | {data?.Report}");
        Assert.NotNull(data);
        Assert.False(string.IsNullOrWhiteSpace(data!.McpConfigPath));
        Assert.True(File.Exists(data.McpConfigPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(data.McpConfigPath!));
        var servers = doc.RootElement.GetProperty("mcpServers");
        Assert.True(servers.TryGetProperty("test-runner", out _));
        Assert.True(servers.TryGetProperty("playwright", out _));
        Assert.False(servers.TryGetProperty("git", out _));

        using var http = await host.GetJsonAsync($"/api/qa/jobs/{data.QaJobId}/mcp-config");
        Assert.True(http.RootElement.TryGetProperty("mcpServers", out _));
    }

    [Fact]
    public void CodeBuddy_request_mcp_config_path_overrides_static_option()
    {
        var options = new CodeBuddyRunnerOptions { McpConfigPath = "static/qa-mcp.json", StrictMcpConfig = true };
        var runner = new CodeBuddyHeadlessRunner(options);
        var req = new ExecutorRequest
        {
            WorkspacePath = "C:/ws",
            JobId = "job-1",
            Prompt = "QA: run tests",
            McpConfigPath = "jobs/job-1/qa-mcp.json"
        };

        var args = runner.BuildArguments(req, "job-1").ToList();
        var idx = args.IndexOf("--mcp-config");
        Assert.True(idx >= 0);
        Assert.Equal("jobs/job-1/qa-mcp.json", args[idx + 1]);
        Assert.Contains("--strict-mcp-config", args);
    }

    [Fact]
    public void Fallback_empty_config_is_written_when_no_provider()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mcpbus-tests", "qa-mcp-empty-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            using var store = new McpBusStore(Path.Combine(dir, "mcpbus.db"));
            var bus = new BusService(new FileTaskService(), store, new StubQaRunner(), dir);
            var result = bus.PrepareQaMcpConfig(dir, "job-empty");
            Assert.True(File.Exists(result.Path));
            Assert.Empty(result.Servers);
            Assert.Contains("strict-mcp-config", result.Policy);
            using var doc = JsonDocument.Parse(File.ReadAllText(result.Path));
            Assert.Empty(doc.RootElement.GetProperty("mcpServers").EnumerateObject());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
