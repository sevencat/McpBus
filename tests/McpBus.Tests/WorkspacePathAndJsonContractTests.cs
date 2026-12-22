using System.Text.Json;
using BeadSharp.Core;
using BeadSharp.Core.Json;
using BeadSharp.Core.Model;
using BeadSharp.Core.Rpc;
using BeadSharp.Core.Storage;
using BeadSharp.Core.Storage.Sqlite;
using BeadSharp.Core.Support;
using BeadSharp.Server;
using McpBus.Issues;
using Xunit;

namespace McpBus.Tests;

/// <summary>
/// M2.5 设计 §8.4：cwd 向上解析 .bdsharp/config.yaml，本地 bdsharp.db 与内嵌共享 bds.db + project 列隔离；
/// BeadJsonContext 契约守护（从 BeadSharp.Tests.JsonContractTests 迁入）。
/// </summary>
public sealed class WorkspacePathResolutionTests
{
    private const string LegacyDirectoryName = ".beads";

    [Fact]
    public void Local_config_without_server_opens_local_bdsharp_db()
    {
        using var ws = new TestWorkspace();
        var created = Workspace.Create(ws.Root, "local-proj");
        var resolver = new WorkspacePathResolver(ws.DataDir);

        var resolved = resolver.Resolve(Path.Combine(ws.Root, "src", "nested"));

        Assert.Equal(WorkspaceStorageMode.Local, resolved.Mode);
        Assert.False(resolved.IsShared);
        Assert.True(resolved.ConfigExists);
        Assert.Equal(created.BeadsDir, resolved.BeadsDir);
        Assert.Equal(created.DatabasePath, resolved.DatabasePath);
        Assert.Equal("", resolved.Project);
        var dirName = Path.GetFileName(ws.Root.TrimEnd(Path.DirectorySeparatorChar));
        Assert.Equal(BeadsIds.SanitizePrefix(dirName), resolved.Prefix);
        Assert.Equal(BeadsIds.SanitizeProject(dirName), resolved.ToWorkspace().ProjectName);
        Assert.Equal(Path.Combine(ws.DataDir, ProjectRegistry.SharedDatabaseFileName), resolver.SharedDatabasePath);
    }

    [Fact]
    public void Missing_config_yaml_falls_back_to_local_db()
    {
        using var ws = new TestWorkspace();
        var beadsDir = Path.Combine(ws.Root, Workspace.DirectoryName);
        Directory.CreateDirectory(beadsDir);
        var resolver = new WorkspacePathResolver(ws.DataDir);

        var resolved = resolver.Resolve(ws.Root);

        Assert.Equal(WorkspaceStorageMode.Local, resolved.Mode);
        Assert.False(resolved.ConfigExists);
        Assert.Equal(Path.Combine(beadsDir, "config.yaml"), resolved.ConfigPath);
        Assert.Equal(Path.Combine(beadsDir, Workspace.DatabaseFileName), resolved.DatabasePath);
        Assert.Equal("", resolved.Project);
    }

    [Fact]
    public void Missing_bdsharp_throws_unless_createIfMissing()
    {
        using var ws = new TestWorkspace();
        var resolver = new WorkspacePathResolver(ws.DataDir);

        var ex = Assert.Throws<BeadException>(() => resolver.Resolve(ws.Root, createIfMissing: false));
        Assert.Equal("no_workspace", ex.Code);

        var created = resolver.Resolve(ws.Root, createIfMissing: true);
        Assert.Equal(WorkspaceStorageMode.Local, created.Mode);
        Assert.True(File.Exists(created.ConfigPath));
        Assert.Equal(Path.Combine(ws.Root, ".bdsharp", "bdsharp.db"), created.DatabasePath);
    }

    [Fact]
    public void Server_config_maps_to_shared_bds_db_with_project_tenant()
    {
        using var ws = new TestWorkspace();
        var workspace = Workspace.Create(ws.Root, "desk");
        workspace.SetFileValue("server", "http://127.0.0.1:5188");
        workspace.SetFileValue("project", "Remote-Proj");
        var resolver = new WorkspacePathResolver(ws.DataDir);

        var resolved = resolver.Resolve(ws.Root);

        Assert.Equal(WorkspaceStorageMode.Shared, resolved.Mode);
        Assert.True(resolved.IsShared);
        Assert.True(resolved.ConfigExists);
        Assert.Equal(Path.Combine(ws.DataDir, ProjectRegistry.SharedDatabaseFileName), resolved.DatabasePath);
        Assert.Equal("remote-proj", resolved.Project);
        Assert.Equal("remote-proj", resolved.ToWorkspace().ProjectName);

        // 不带 project 键时按目录名派生租户，仍指向同一共享库。
        workspace.SetFileValue("project", "");
        var fallback = resolver.Resolve(ws.Root);
        Assert.Equal(WorkspaceStorageMode.Shared, fallback.Mode);
        Assert.Equal(resolved.DatabasePath, fallback.DatabasePath);
        Assert.Equal("ws", fallback.Project);
    }

    [Fact]
    public void Legacy_beads_directory_is_never_used()
    {
        using var ws = new TestWorkspace();
        var legacy = Path.Combine(ws.Root, LegacyDirectoryName);
        Directory.CreateDirectory(legacy);
        var resolver = new WorkspacePathResolver(ws.DataDir);

        Assert.Null(WorkspacePathResolver.FindBeadsDir(ws.Root));
        Assert.Throws<BeadException>(() => resolver.Resolve(ws.Root, createIfMissing: false));

        var created = resolver.Resolve(ws.Root, createIfMissing: true);
        Assert.Equal(Path.Combine(ws.Root, Workspace.DirectoryName), created.BeadsDir);
        Assert.False(File.Exists(Path.Combine(legacy, "config.yaml")));
    }

    [Fact]
    public void Shared_db_multiple_projects_isolate_tasks_through_resolver()
    {
        using var ws = new TestWorkspace();
        var sharedDb = Path.Combine(ws.DataDir, ProjectRegistry.SharedDatabaseFileName);
        var resolver = new WorkspacePathResolver(ws.DataDir, sharedDb);

        var wsA = Workspace.Create(Path.Combine(ws.Root, "proj-a"), "proja");
        wsA.SetFileValue("server", "http://127.0.0.1:5188");
        wsA.SetFileValue("project", "alpha");
        var wsB = Workspace.Create(Path.Combine(ws.Root, "proj-b"), "projb");
        wsB.SetFileValue("server", "http://127.0.0.1:5188");
        wsB.SetFileValue("project", "beta");

        var a = resolver.Resolve(wsA.Root);
        var b = resolver.Resolve(wsB.Root);
        using var storeA = a.OpenStore();
        using var storeB = b.OpenStore();
        var serviceA = new BeadService(storeA, a.ToWorkspace(), "tester");
        var serviceB = new BeadService(storeB, b.ToWorkspace(), "tester");

        var issueA = serviceA.Create(new CreateRequest { Title = "alpha only" });
        var issueB = serviceB.Create(new CreateRequest { Title = "beta only" });

        Assert.Equal("alpha", storeA.Project);
        Assert.Equal("beta", storeB.Project);
        Assert.Equal(sharedDb, a.DatabasePath);
        Assert.Equal(sharedDb, b.DatabasePath);
        Assert.Single(serviceA.Store.QueryIssues(new IssueQuery { All = true, Limit = 0 }));
        Assert.Single(serviceB.Store.QueryIssues(new IssueQuery { All = true, Limit = 0 }));
        Assert.Equal(issueA.Id, serviceA.Store.GetIssue(issueA.Id)?.Id);
        Assert.Null(serviceB.Store.GetIssue(issueA.Id));
        Assert.Equal(issueB.Id, serviceB.Store.GetIssue(issueB.Id)?.Id);
        Assert.Null(serviceA.Store.GetIssue(issueB.Id));
    }

    [Fact]
    public void FileTaskService_with_registry_shares_store_with_beads_endpoints()
    {
        using var ws = new TestWorkspace();
        using var registry = new ProjectRegistry(ws.DataDir, [], allowCreate: true);
        var tasks = new FileTaskService(registry);

        // 工作区 config.yaml 指向 server 模式；ITaskService 与 /beads 端点应看到同一份数据。
        var workspace = Workspace.Create(ws.Root, "desk");
        workspace.SetFileValue("server", "http://127.0.0.1:5188");
        workspace.SetFileValue("project", "shared-tenant");

        var resolved = tasks.Resolve(ws.Root);
        Assert.Equal(Path.Combine(ws.DataDir, ProjectRegistry.SharedDatabaseFileName), resolved.DatabasePath);
        Assert.Equal("shared-tenant", resolved.ProjectName);

        var created = tasks.CreateTask(ws.Root, new CreateTaskInput("共享任务", null, 1, "task", null, null));
        Assert.NotNull(tasks.ShowTask(ws.Root, created.Id));

        var registryStore = registry.GetStore(registry.ResolveProject("shared-tenant"));
        Assert.Equal(created.Id, registryStore.GetIssue(created.Id)?.Id);
        Assert.Equal(created.Id, registryStore.QueryIssues(new IssueQuery { All = true, Limit = 0 }).Single().Id);

        var claimed = tasks.GetNextTask(ws.Root);
        Assert.Equal(created.Id, claimed.Issue?.Id);
        Assert.Equal("in_progress", registryStore.GetIssue(created.Id)?.Status);
    }

    [Fact]
    public void No_PublishAot_or_PublishTrimmed_and_no_beads_runtime_usage()
    {
        var repoRoot = FindRepoRoot();
        var buildFiles = Directory.GetFiles(repoRoot, "*.props", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(repoRoot, "*.targets", SearchOption.AllDirectories))
            .Concat(Directory.GetFiles(repoRoot, "*.csproj", SearchOption.AllDirectories))
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.NotEmpty(buildFiles);
        foreach (var file in buildFiles)
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("<PublishAot>true", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<PublishTrimmed>true", text, StringComparison.OrdinalIgnoreCase);
        }

        // 运行时不得读写 .beads/：源码中除注释/文档外不能出现 .beads 路径拼接。
        var codeFiles = Directory.GetFiles(Path.Combine(repoRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                        !p.Contains($"{Path.DirectorySeparatorChar}BeadSharp{Path.DirectorySeparatorChar}Docs{Path.DirectorySeparatorChar}"))
            .ToList();
        foreach (var file in codeFiles)
        {
            foreach (var line in File.ReadAllLines(file))
            {
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("//") || trimmed.StartsWith("///")) continue;
                Assert.DoesNotContain("\".beads\"", line);
                Assert.DoesNotContain("\".beads/", line);
            }
        }
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "McpBus.slnx"))) return current.FullName;
            current = current.Parent;
        }
        throw new InvalidOperationException("McpBus.slnx not found");
    }
}

/// <summary>BeadSharp.Tests.Fixture 的 McpBus 测试等价实现。</summary>
internal sealed class BeadFixture : IDisposable
{
    public BeadFixture(string prefix = "tst")
    {
        Root = Path.Combine(Path.GetTempPath(), "mcpbus-beads-contract-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Root);
        Workspace = Workspace.Create(Root, prefix);
        Store = new SqliteStore(Workspace.DatabasePath);
        Store.EnsureSchema();
        Service = new BeadService(Store, Workspace, "tester");
    }

    public string Root { get; }
    public Workspace Workspace { get; }
    public IStore Store { get; }
    public BeadService Service { get; }

    public Issue Create(string title, string? type = null, int? priority = null, string? parent = null) =>
        Service.Create(new CreateRequest { Title = title, Type = type, Priority = priority, Parent = parent });

    public void Dispose()
    {
        Store.Dispose();
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
    }
}

/// <summary>从 BeadSharp.Tests.JsonContractTests 迁入，守护内嵌 BeadJsonContext 的 bd --json 契约。</summary>
public sealed class JsonContractTests
{
    [Fact]
    public void Issue_json_uses_bd_field_names()
    {
        using var f = new BeadFixture();
        var created = f.Create("json shape", "bug", priority: 1);
        f.Service.AddLabels([created.Id], ["backend", "api"]);
        var issue = f.Service.RequireIssue(created.Id);

        var json = BeadJson.Serialize(issue);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(issue.Id, root.GetProperty("id").GetString());
        Assert.Equal("bug", root.GetProperty("issue_type").GetString());
        Assert.Equal(1, root.GetProperty("priority").GetInt32());
        Assert.False(root.GetProperty("is_blocked").GetBoolean());
        Assert.Equal(2, root.GetProperty("labels").GetArrayLength());
        Assert.True(root.TryGetProperty("created_at", out _));
        Assert.True(root.TryGetProperty("updated_at", out _));
        Assert.False(root.TryGetProperty("parent_id", out _));
    }

    [Fact]
    public void Nulls_are_omitted_from_issue_json()
    {
        using var f = new BeadFixture();
        var issue = f.Create("nulls");
        var json = BeadJson.Serialize(issue);

        Assert.DoesNotContain("closed_at", json);
        Assert.DoesNotContain("started_at", json);
        Assert.DoesNotContain("comments", json);
    }

    [Fact]
    public void Issue_roundtrips_through_json()
    {
        using var f = new BeadFixture();
        var issue = f.Create("roundtrip", "feature", priority: 3);
        f.Service.Update([issue.Id], new UpdateRequest { Description = "multi\nline", Due = "2026-06-01" });

        var loaded = f.Service.RequireIssue(issue.Id);
        var clone = BeadJson.Deserialize<Issue>(BeadJson.Serialize(loaded));

        Assert.NotNull(clone);
        Assert.Equal(loaded.Id, clone!.Id);
        Assert.Equal("multi\nline", clone.Description);
        Assert.Equal(loaded.DueAt, clone.DueAt);
    }

    [Fact]
    public void Export_jsonl_roundtrips_through_import()
    {
        using var f = new BeadFixture();
        var a = f.Create("first");
        var b = f.Create("second");
        f.Service.AddDependency(b.Id, a.Id);
        f.Service.AddLabels([a.Id], ["x"]);

        var jsonl = f.Service.ExportJsonl();
        Assert.Equal(2, jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

        using var target = new BeadFixture("tst");
        var imported = target.Service.ImportJsonl(jsonl.Split('\n'));
        Assert.Equal(2, imported);

        var reimported = target.Service.RequireIssue(b.Id);
        Assert.Single(reimported.Dependencies);
        Assert.Equal(a.Id, reimported.Dependencies[0].DependsOnId);
        Assert.Equal(["x"], target.Service.Labels(a.Id));
    }

    [Fact]
    public void Stats_counts_each_status()
    {
        using var f = new BeadFixture();
        var open = f.Create("open");
        var done = f.Create("done");
        var blocked = f.Create("blocked");
        f.Service.AddDependency(blocked.Id, open.Id);
        f.Service.Close([done.Id], "ok");

        var stats = f.Service.Stats().Summary;
        Assert.Equal(3, stats.TotalIssues);
        Assert.Equal(2, stats.OpenIssues);
        Assert.Equal(1, stats.ClosedIssues);
        Assert.Equal(1, stats.BlockedIssues);
        Assert.Equal(1, stats.ReadyIssues);
    }

    [Fact]
    public void CountGrouped_by_status_and_priority()
    {
        using var f = new BeadFixture();
        f.Create("p0", priority: 0);
        f.Create("p0b", priority: 0);
        f.Create("p2", priority: 2);

        var byStatus = f.Service.CountGrouped(new IssueQuery(), "status");
        Assert.Equal(3, byStatus.Count);
        Assert.Contains(byStatus.Groups!, g => g.Key == "open" && g.Count == 3);

        var byPriority = f.Service.CountGrouped(new IssueQuery(), "priority");
        Assert.Contains(byPriority.Groups!, g => g.Key == "0" && g.Count == 2);
    }

    [Fact]
    public void StoreRpc_missing_values_become_null_not_an_undefined_element()
    {
        using var f = new BeadFixture();

        var meta = StoreRpc.Dispatch(f.Store, "meta.get", BeadJson.ToElement(new IdArg { Id = "definitely-missing" }));
        Assert.Null(meta);

        var issue = StoreRpc.Dispatch(f.Store, "issue.get", BeadJson.ToElement(new IdArg { Id = "missing-issue" }));
        Assert.Null(issue);

        var response = new RpcResponse { Ok = true, Result = meta };
        var json = BeadJson.Serialize(response);
        Assert.Contains("\"ok\":true", json);
    }

    [Fact]
    public void Config_listing_masks_the_remote_password()
    {
        using var f = new BeadFixture();
        f.Workspace.UserName = "alice";
        f.Workspace.Password = "s3cret";
        f.Workspace.ServerUrl = "http://127.0.0.1:8787";
        f.Workspace.SaveConnectionSettings();

        var listed = f.Service.ListConfig();
        Assert.Equal("alice", listed["user"]);
        Assert.Equal(BeadService.MaskedPassword, listed["password"]);
        Assert.Equal("s3cret", f.Service.GetConfig("password"));

        var removed = f.Service.RemoveConfig("password");
        Assert.True(removed);
        Assert.Null(f.Service.GetConfig("password"));
    }

    [Fact]
    public void StoreRpc_dispatch_matches_the_client_contract()
    {
        using var f = new BeadFixture();
        var issue = f.Create("rpc");

        var fetched = StoreRpc.Dispatch(f.Store, "issue.get", BeadJson.ToElement(new IdArg { Id = issue.Id }));
        Assert.NotNull(fetched);
        var decoded = BeadJson.FromElement<Issue>(fetched!.Value);
        Assert.Equal(issue.Id, decoded!.Id);

        var queryArgs = BeadJson.ToElement(new IssueQuery { All = true, Limit = 0 });
        var list = StoreRpc.Dispatch(f.Store, "issue.query", queryArgs);
        var issues = BeadJson.FromElement<List<Issue>>(list!.Value);
        Assert.Single(issues!);

        var count = StoreRpc.Dispatch(f.Store, "issue.count", queryArgs);
        Assert.Equal(1, count!.Value.GetInt32());
    }

    [Fact]
    public void Date_expressions_parse_relative_and_absolute_forms()
    {
        var now = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(now.AddHours(6), BeadTime.ParseExpression("+6h", now));
        Assert.Equal(now.AddDays(14), BeadTime.ParseExpression("+2w", now));
        Assert.Equal("2026-02-01T00:00:00.000Z", BeadTime.Format(BeadTime.ParseExpression("2026-02-01", now)));
    }

    [Fact]
    public void Event_journal_is_append_only_and_sequential()
    {
        using var f = new BeadFixture();
        var issue = f.Create("events");
        f.Service.Update([issue.Id], new UpdateRequest { Priority = 1 });
        f.Service.Close([issue.Id], null);

        var events = f.Service.Events(0, 0);
        Assert.True(events.Count >= 3);
        Assert.Equal(events.OrderBy(e => e.Seq).Select(e => e.Seq), events.Select(e => e.Seq));
        Assert.Contains(events, e => e.Kind == "create");
        Assert.Contains(events, e => e.Kind == "close");

        var tail = f.Service.Events(events[^1].Seq, 10);
        Assert.Empty(tail);
        Assert.True(f.Service.EventHead() > events[^1].Seq);
    }

    [Fact]
    public void History_records_revisions_newest_first()
    {
        using var f = new BeadFixture();
        var issue = f.Create("history");
        f.Service.Update([issue.Id], new UpdateRequest { Priority = 0 });
        f.Service.Close([issue.Id], "done");

        var history = f.Service.History(issue.Id, 10);
        Assert.True(history.Count >= 2);
        Assert.Equal("closed", history[0].Issue!.Status);
        Assert.Equal("open", history[^1].Issue!.Status);
    }
}
