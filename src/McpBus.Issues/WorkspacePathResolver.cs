using BeadSharp.Core;
using BeadSharp.Core.Storage.Sqlite;
using BeadSharp.Core.Support;
using BeadSharp.Server;

namespace McpBus.Issues;

/// <summary>工作区任务库形态（设计 §8.4）。</summary>
public enum WorkspaceStorageMode
{
    /// <summary>本地模式：&lt;root&gt;/.bdsharp/bdsharp.db，单项目 tenant 为空。</summary>
    Local,

    /// <summary>Server 模式：所有项目共用 &lt;sharedRoot&gt;/bds.db，按 project 列隔离，不发 HTTP。</summary>
    Shared
}

/// <summary>从 cwd 向上解析 <c>.bdsharp/config.yaml</c> 得到的任务库路径与租户。</summary>
public sealed record WorkspacePathResolution(
    string StartDirectory,
    string Root,
    string BeadsDir,
    string? ConfigPath,
    string DatabasePath,
    string JsonlPath,
    string Project,
    string Prefix,
    WorkspaceStorageMode Mode,
    bool ConfigExists)
{
    public bool IsShared => Mode == WorkspaceStorageMode.Shared;

    /// <summary>供 BeadService 使用的 Workspace 视图；不触发远程存储。</summary>
    public Workspace ToWorkspace() => new()
    {
        Root = Root,
        BeadsDir = BeadsDir,
        DatabasePath = DatabasePath,
        JsonlPath = JsonlPath,
        Prefix = Prefix,
        ProjectName = Project.Length > 0 ? Project : BeadsIds.SanitizeProject(Path.GetFileName(Root))
    };

    /// <summary>打开内嵌 SQLite 存储（设计 §8.4）：server 模式使用 project 租户隔离，不发 HTTP。</summary>
    public SqliteStore OpenStore()
    {
        var store = IsShared
            ? new SqliteStore(DatabasePath, Project, BeadsDir)
            : new SqliteStore(DatabasePath);
        store.EnsureSchema();
        return store;
    }
}

/// <summary>
/// 按 BeadSharp 规则解析工作区（设计 §8.4）：从 cwd 向上找 <c>.bdsharp/config.yaml</c>；
/// 无 <c>server</c> 键时直接开 <c>&lt;root&gt;/.bdsharp/bdsharp.db</c>；
/// 指向 server 模式时走内嵌 bds-server 的 <c>&lt;sharedRoot&gt;/bds.db</c> + <c>project</c> 列隔离，
/// 不再发 HTTP 请求。绝不读写 <c>.beads/</c>。
/// </summary>
public sealed class WorkspacePathResolver
{
    private const int MaxDepth = 64;

    private readonly string _sharedRoot;
    private readonly string? _databaseOverride;

    /// <param name="sharedRoot">Server 模式共享库所在根目录（通常为 McpBus 的 DataDir）。</param>
    /// <param name="databaseOverride">显式指定共享库文件（测试或 --db 场景）。</param>
    public WorkspacePathResolver(string? sharedRoot = null, string? databaseOverride = null)
    {
        _sharedRoot = Path.GetFullPath(sharedRoot ?? AppContext.BaseDirectory);
        _databaseOverride = databaseOverride is null ? null : Path.GetFullPath(databaseOverride);
    }

    /// <summary>多项目共用的 <c>bds.db</c> 绝对路径。</summary>
    public string SharedDatabasePath =>
        _databaseOverride ?? Path.Combine(_sharedRoot, ProjectRegistry.SharedDatabaseFileName);

    public WorkspacePathResolution Resolve(string startDirectory, bool createIfMissing = false)
    {
        var full = Path.GetFullPath(startDirectory);
        var beadsDir = FindBeadsDir(full);
        if (beadsDir is not null) return FromBeadsDir(full, beadsDir);

        if (!createIfMissing)
            throw new BeadException($"not a BeadSharp workspace: {full}", 1, "no_workspace");

        var root = Directory.Exists(full) ? full : Path.GetDirectoryName(full) ?? full;
        Directory.CreateDirectory(root);
        var created = Workspace.Create(root, Path.GetFileName(root));
        return FromBeadsDir(full, created.BeadsDir);
    }

    /// <summary>从 cwd 向上查找 <c>.bdsharp/</c>，支持 BDSHARP_DIR / BEADS_DIR 环境变量；绝不查找 <c>.beads/</c>。</summary>
    public static string? FindBeadsDir(string startDirectory)
    {
        var envDir = FirstSet(Workspace.EnvDir, Workspace.EnvDirLegacy);
        if (envDir is not null)
        {
            var dir = Path.GetFullPath(envDir);
            if (Directory.Exists(dir)) return dir;
        }

        var current = Path.GetFullPath(startDirectory);
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var candidate = Path.Combine(current, Workspace.DirectoryName);
            if (Directory.Exists(candidate)) return candidate;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) break;
            current = parent;
        }
        return null;
    }

    private WorkspacePathResolution FromBeadsDir(string full, string beadsDir)
    {
        beadsDir = Path.GetFullPath(beadsDir);
        var trimmed = beadsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetFileName(trimmed).Equals(Workspace.DirectoryName, StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(trimmed) ?? beadsDir
            : beadsDir;

        var configPath = Path.Combine(beadsDir, "config.yaml");
        var configExists = File.Exists(configPath);
        var yaml = configExists ? Workspace.ReadSimpleYaml(configPath) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var databaseName = Workspace.DatabaseFileName;
        var jsonlName = Workspace.JsonlFileName;
        var metadataPath = Path.Combine(beadsDir, "metadata.json");
        if (File.Exists(metadataPath))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(metadataPath));
                if (doc.RootElement.TryGetProperty("database", out var db) && db.ValueKind == System.Text.Json.JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(db.GetString()))
                {
                    databaseName = db.GetString()!;
                }
                if (doc.RootElement.TryGetProperty("jsonl_export", out var jsonl) && jsonl.ValueKind == System.Text.Json.JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(jsonl.GetString()))
                {
                    jsonlName = jsonl.GetString()!;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // 忽略损坏的 metadata.json，沿用缺省文件名。
            }
        }

        var server = FirstSet(Workspace.EnvServer) ?? ValueOrNull(yaml, "server");
        var projectRaw = FirstSet(Workspace.EnvProject) ?? ValueOrNull(yaml, "project");
        var prefix = BeadsIds.SanitizePrefix(Path.GetFileName(root));

        if (!string.IsNullOrWhiteSpace(server))
        {
            // server 模式：内嵌 bds-server 的共享库 + project 列隔离，不发 HTTP 请求。
            var project = BeadsIds.SanitizeProject(string.IsNullOrWhiteSpace(projectRaw) ? Path.GetFileName(root) : projectRaw!);
            return new WorkspacePathResolution(full, root, beadsDir, configPath, SharedDatabasePath,
                Path.Combine(beadsDir, jsonlName), project, prefix, WorkspaceStorageMode.Shared, configExists);
        }

        // 本地模式（含 config.yaml 缺失）：直接开 <root>/.bdsharp/bdsharp.db，tenant 为空。
        return new WorkspacePathResolution(full, root, beadsDir, configPath, Path.Combine(beadsDir, databaseName),
            Path.Combine(beadsDir, jsonlName), "", prefix, WorkspaceStorageMode.Local, configExists);
    }

    private static string? ValueOrNull(Dictionary<string, string> yaml, string key) =>
        yaml.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string? FirstSet(params string[] names)
    {
        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return null;
    }
}
