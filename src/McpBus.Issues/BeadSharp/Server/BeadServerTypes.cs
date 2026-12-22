using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeadSharp.Core;
using BeadSharp.Core.Auth;
using BeadSharp.Core.Json;
using BeadSharp.Core.Rpc;
using BeadSharp.Core.Storage;
using BeadSharp.Core.Storage.Sqlite;
using BeadSharp.Core.Support;

namespace BeadSharp.Server;

public sealed class ProjectRegistry : IDisposable
{
    /// <summary>File name of the shared database under <c>--root</c>.</summary>
    public const string SharedDatabaseFileName = "bds.db";

    /// <summary>Project name to <c>.bdsharp</c> directory; empty when the project has no directory yet.</summary>
    private readonly Dictionary<string, string> _projects = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Projects attached to their own file with <c>--db name=path</c>.</summary>
    private readonly Dictionary<string, string> _ownFiles = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, IStore> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _schemaReady;

    public ProjectRegistry(string root, IEnumerable<string> extraDatabases, bool allowCreate = true,
        string? databaseFile = null)
    {
        Root = Path.GetFullPath(root);
        AllowCreate = allowCreate;
        DatabasePath = Path.GetFullPath(databaseFile ?? Path.Combine(Root, SharedDatabaseFileName));

        foreach (var spec in extraDatabases)
        {
            var eq = spec.IndexOf('=');
            if (eq <= 0) continue;
            var name = BeadsIds.SanitizeProject(spec[..eq]);
            _ownFiles[name] = Path.GetFullPath(spec[(eq + 1)..]);
            _projects.TryAdd(name, "");
        }

        if (Directory.Exists(Root))
        {
            var own = Path.Combine(Root, Workspace.DirectoryName);
            if (Directory.Exists(own)) Register(Path.GetFileName(Root), own);

            foreach (var dir in Directory.GetDirectories(Root))
            {
                var nested = Path.Combine(dir, Workspace.DirectoryName);
                if (Directory.Exists(nested)) Register(Path.GetFileName(dir), nested);
            }
        }

        DiscoverSharedDatabase();
        ImportLegacyFiles();
    }

    public string Root { get; }

    /// <summary>The single file holding every project's issues.</summary>
    public string DatabasePath { get; }

    /// <summary>Projects whose old per-project file was folded into the shared database on this start.</summary>
    public List<string> ImportedProjects { get; } = new();

    /// <summary>When true, asking for an unknown project creates <c>&lt;root&gt;/&lt;project&gt;/.bdsharp</c>.</summary>
    public bool AllowCreate { get; }

    private void Register(string name, string beadsDir)
    {
        var project = BeadsIds.SanitizeProject(name);
        if (_projects.ContainsKey(project)) return;
        _projects[project] = beadsDir;
    }

    /// <summary>
    /// Adds projects that only exist in the shared database, so a project survives deleting its
    /// directory: the tenant rows are the source of truth, the directory only carries config/export.
    /// </summary>
    private void DiscoverSharedDatabase()
    {
        if (!File.Exists(DatabasePath)) return;
        SqliteStore.Probe(DatabasePath);

        using var db = new SqliteDatabase(DatabasePath, readOnly: true);
        var hasMeta = (db.ScalarLong("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'meta'") ?? 0) != 0;
        if (!hasMeta) return;

        foreach (var name in db.Query("SELECT DISTINCT project FROM meta WHERE project <> ''", [],
                     r => r.Str("project")))
        {
            _projects.TryAdd(BeadsIds.SanitizeProject(name), "");
        }
    }

    /// <summary>
    /// Folds every project still holding a pre-shared-database file into <see cref="DatabasePath"/>.
    /// Runs before the server accepts requests, so the first client already sees the imported issues.
    /// </summary>
    private void ImportLegacyFiles()
    {
        foreach (var pair in _projects.ToList())
        {
            if (string.IsNullOrEmpty(pair.Value) || _ownFiles.ContainsKey(pair.Key)) continue;
            var legacy = Path.Combine(pair.Value, Workspace.DatabaseFileName);
            if (LegacyImport.Import(legacy, DatabasePath, pair.Key)) ImportedProjects.Add(pair.Key);
        }
    }

    public IReadOnlyDictionary<string, string> Projects
    {
        get
        {
            lock (_gate)
            {
                var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in _projects.Keys)
                {
                    result[name] = _ownFiles.TryGetValue(name, out var own) ? own : DatabasePath;
                }
                return result;
            }
        }
    }

    public bool Exists(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return _projects.Count > 0;
        var name = BeadsIds.SanitizeProject(requested);
        return _projects.ContainsKey(name) ||
               _projects.Keys.Any(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Resolves a project name, creating its tenant and directory when the server allows that.</summary>
    public string ResolveProject(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            if (_projects.Count > 0) return _projects.Keys.First();
            throw new BeadException("no project name given and the server has no projects", 1, "no_project");
        }

        var name = BeadsIds.SanitizeProject(requested);
        if (_projects.ContainsKey(name)) return name;
        var match = _projects.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;

        if (!AllowCreate)
        {
            throw new BeadException(
                $"unknown project '{requested}'. known: {(_projects.Count == 0 ? "(none)" : string.Join(", ", _projects.Keys))}",
                1, "no_project");
        }

        return CreateProject(name);
    }

    private string CreateProject(string name)
    {
        lock (_gate)
        {
            if (_projects.ContainsKey(name)) return name;

            _projects[name] = EnsureDirectory(name);

            var store = OpenShared(name);
            _open[name] = store;
            store.SetMeta("prefix", Workspace.FromBeadsDir(_projects[name], DatabasePath).Prefix);
            return name;
        }
    }

    /// <summary>Creates the project's <c>.bdsharp</c> directory (config.yaml + issues.jsonl) on demand.</summary>
    private string EnsureDirectory(string project)
    {
        var workspace = Workspace.Create(Path.Combine(Root, project), project);
        return workspace.BeadsDir;
    }

    /// <summary>Opens the project's view of the shared database; the schema is set up once per file.</summary>
    private SqliteStore OpenShared(string project)
    {
        var dir = _projects.TryGetValue(project, out var known) ? known : "";
        var store = new SqliteStore(DatabasePath, project, string.IsNullOrEmpty(dir) ? null : dir);
        if (_schemaReady) return store;
        store.EnsureSchema();
        _schemaReady = true;
        return store;
    }

    public IStore GetStore(string project)
    {
        lock (_gate)
        {
            if (_open.TryGetValue(project, out var existing)) return existing;
            if (!_projects.ContainsKey(project))
                throw new BeadException($"unknown project '{project}'", 1, "no_project");

            if (_ownFiles.TryGetValue(project, out var own))
            {
                var legacy = new SqliteStore(own);
                legacy.EnsureSchema();
                _open[project] = legacy;
                return legacy;
            }

            var store = OpenShared(project);
            _open[project] = store;
            return store;
        }
    }

    /// <summary>Workspace (config.yaml + metadata) that belongs to the project.</summary>
    public Workspace GetWorkspace(string project)
    {
        lock (_gate)
        {
            if (!_projects.TryGetValue(project, out var dir))
                throw new BeadException($"unknown project '{project}'", 1, "no_project");

            if (string.IsNullOrEmpty(dir))
            {
                dir = EnsureDirectory(project);
                _projects[project] = dir;
            }

            return Workspace.FromBeadsDir(dir, _ownFiles.TryGetValue(project, out var own) ? own : DatabasePath);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var store in _open.Values) store.Dispose();
            _open.Clear();
        }
    }
}

/// <summary>HTTP Basic / service-token authentication shared by every endpoint.</summary>
public sealed class ServerAuthorizer
{
    /// <summary>
    /// How long a Basic credential that already passed PBKDF2 is trusted. Verifying costs ~30ms
    /// (210k iterations) and a single CLI command sends a handful of requests, so re-verifying each
    /// one made even a five-issue project feel slow.
    /// </summary>
    private static readonly TimeSpan CredentialLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Bound on remembered credentials, so random passwords cannot grow the dictionary.</summary>
    private const int CredentialLimit = 512;

    private readonly UserStore _users;
    private readonly Dictionary<string, (string User, DateTimeOffset Expires)> _verified =
        new(StringComparer.Ordinal);
    private readonly Lock _verifiedGate = new();
    private int _cacheHits;
    private int _pbkdf2Verifications;

    public ServerAuthorizer(UserStore users, string? apiKey)
    {
        _users = users;
        ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey;
    }

    /// <summary>已命中 PBKDF2 凭证缓存的次数（供兼容层回归测试断言缓存生效）。</summary>
    public int CacheHits => Volatile.Read(ref _cacheHits);

    /// <summary>实际执行 PBKDF2 校验的次数（供兼容层回归测试断言缓存生效）。</summary>
    public int Pbkdf2Verifications => Volatile.Read(ref _pbkdf2Verifications);

    /// <summary>通过 X-Api-Key 认证的服务账号：与 users.json 无关，视为拥有全部项目权限。</summary>
    public const string ServiceUser = "service";

    public string? ApiKey { get; }

    /// <summary>True when the server accepts requests without credentials.</summary>
    public bool IsOpen => !_users.Any && ApiKey is null;

    public bool TryAuthenticate(string? authorization, string? apiKey, out string user)
    {
        user = "anonymous";
        if (IsOpen) return true;

        if (!string.IsNullOrWhiteSpace(apiKey) && ApiKey is not null)
        {
            if (string.Equals(apiKey, ApiKey, StringComparison.Ordinal))
            {
                user = ServiceUser;
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(authorization)) return false;

        if (!AuthenticationHeaderValue.TryParse(authorization, out var header) ||
            !string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(header.Parameter))
        {
            return false;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter));
        }
        catch (FormatException)
        {
            return false;
        }

        var colon = decoded.IndexOf(':');
        if (colon <= 0) return false;

        var name = decoded[..colon];
        var password = decoded[(colon + 1)..];

        // The cache key is a hash of the presented pair, so no clear password is held in memory and
        // a wrong password simply misses the cache and pays the full verification once.
        var key = CredentialKey(name, password);
        if (TryCached(key, out var cached))
        {
            Interlocked.Increment(ref _cacheHits);
            user = cached;
            return true;
        }

        if (_users.Verify(name, password) != AuthOutcome.Ok) return false;
        Interlocked.Increment(ref _pbkdf2Verifications);

        Remember(key, name);
        user = name;
        return true;
    }

    private static string CredentialKey(string name, string password) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name + "\0" + password)));

    private bool TryCached(string key, out string user)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_verifiedGate)
        {
            if (_verified.TryGetValue(key, out var entry) && entry.Expires > now)
            {
                user = entry.User;
                return true;
            }
            _verified.Remove(key);
        }
        user = "";
        return false;
    }

    private void Remember(string key, string user)
    {
        lock (_verifiedGate)
        {
            if (_verified.Count >= CredentialLimit) _verified.Clear();
            _verified[key] = (user, DateTimeOffset.UtcNow + CredentialLifetime);
        }
    }

    /// <summary>Header credentials first (CLI), then the web-UI session cookie.</summary>
    public bool TryAuthenticate(HttpContext context, SessionTokens sessions, out string user)
    {
        context.Request.Headers.TryGetValue("Authorization", out var authorization);
        context.Request.Headers.TryGetValue("X-Api-Key", out var apiKey);
        if (TryAuthenticate(authorization.ToString(), apiKey.ToString(), out user)) return true;

        user = "anonymous";
        if (IsOpen) return true;
        if (!sessions.TryValidate(context.Request.Cookies[SessionTokens.CookieName], DateTimeOffset.UtcNow, out var name))
        {
            return false;
        }

        // The account may have been removed since the cookie was issued.
        if (!_users.Users.Any(record => record.UserName.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        user = name;
        return true;
    }
}
