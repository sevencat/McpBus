using System.Text.Json;
using McpBus.Server;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>M6 单例 server.lock 与 Desktop --attach &lt;url&gt;（设计 §4.2 / §8.6 / §10.1）。</summary>
public sealed class ServerLockAndAttachTests
{
    [Fact]
    public void ServerLock_acquires_reports_conflict_with_attach_hint_and_releases()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mcpbus-lock-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Assert.Null(ServerLock.Read(dir));
            using (var lock1 = ServerLock.TryAcquire(dir, "http://127.0.0.1:5188", out var error1))
            {
                Assert.Null(error1);
                Assert.NotNull(lock1);
                var info = ServerLock.Read(dir);
                Assert.NotNull(info);
                Assert.Equal(Environment.ProcessId, info!.Pid);
                Assert.Equal("http://127.0.0.1:5188", info.Url);

                using var lock2 = ServerLock.TryAcquire(dir, "http://127.0.0.1:5189", out var error2);
                Assert.Null(lock2);
                Assert.Contains("--attach http://127.0.0.1:5188", error2);
                Assert.Contains(info.Pid.ToString(), error2);
            }

            Assert.Null(ServerLock.Read(dir));
            using var lock3 = ServerLock.TryAcquire(dir, "http://127.0.0.1:5189", out var error3);
            Assert.Null(error3);
            Assert.NotNull(lock3);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ServerLock_reclaims_stale_lock_from_dead_pid()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mcpbus-lock-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(ServerLock.LockPath(dir),
                """{"pid":2147483647,"url":"http://127.0.0.1:5188","createdAt":"2026-01-01T00:00:00Z"}""");
            using var acquired = ServerLock.TryAcquire(dir, "http://127.0.0.1:5190", out var error);
            Assert.Null(error);
            Assert.NotNull(acquired);
            Assert.Equal(Environment.ProcessId, ServerLock.Read(dir)!.Pid);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Second_host_on_same_datadir_is_refused_with_attach_hint_and_released_on_dispose()
    {
        await using var first = await TestHost.StartAsync();
        var config = new ServerConfig { DataDir = first.DataDir, Port = 59998 };
        var ex = Assert.Throws<InvalidOperationException>(() => McpBusHost.Build(config));
        Assert.Contains("--attach " + first.BaseUrl, ex.Message);

        await first.DisposeAsync();
        var after = McpBusHost.Build(new ServerConfig { DataDir = first.DataDir, Port = 59998 });
        await after.DisposeAsync();
    }

    [Fact]
    public async Task RemoteDeskClient_attaches_with_token_and_reads_status()
    {
        await using var host = await TestHost.StartAsync();
        await using var remote = new RemoteDeskClient(host.BaseUrl, host.Token);
        await remote.VerifyAsync();
        Assert.True(remote.Attached);

        using var doc = await remote.GetAsync("/api/status");
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        var status = JsonSerializer.Deserialize<StatusData>(doc.RootElement.GetProperty("data").GetRawText());
        Assert.NotNull(status);
        Assert.Equal(host.DataDir, status!.DataDir);

        await using var unauthorized = new RemoteDeskClient(host.BaseUrl, "wrong-token");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => unauthorized.VerifyAsync());
        Assert.Contains("401", ex.Message);
        Assert.Contains("--token", ex.Message);

        Assert.Throws<ArgumentException>(() => new RemoteDeskClient("not-a-url"));
    }

    [Fact]
    public async Task RemoteDeskClient_drives_workspace_and_tasks_over_http()
    {
        await using var host = await TestHost.StartAsync();
        await using var remote = new RemoteDeskClient(host.BaseUrl, host.Token);
        await remote.VerifyAsync();

        using (var added = await remote.PostAsync("/api/workspaces", new { path = host.WorkDir }))
        {
            Assert.True(added.RootElement.GetProperty("ok").GetBoolean());
        }
        using (var created = await remote.PostAsync("/api/issues/create", new
        {
            workspacePath = host.WorkDir, title = "远程附着创建", description = "attach", priority = 2, type = "task"
        }))
        {
            Assert.True(created.RootElement.GetProperty("ok").GetBoolean());
        }
        using (var next = await remote.PostAsync("/api/issues/next", new { workspacePath = host.WorkDir }))
        {
            Assert.True(next.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("远程附着创建", next.RootElement.GetProperty("data").GetProperty("issue").GetProperty("title").GetString());
        }
    }
}
