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

/// <summary>
/// Every project of this server lives in one SQLite file (<c>&lt;root&gt;/bds.db</c>), separated by the
/// <c>project</c> column of each table. A project still owns a <c>&lt;root&gt;/&lt;name&gt;/.bdsharp/</c>
/// directory for its <c>config.yaml</c> and the <c>issues.jsonl</c> export, but no database of its own.
/// </summary>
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

    public ServerAuthorizer(UserStore users, string? apiKey)
    {
        _users = users;
        ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey;
    }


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
                user = "service";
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
            user = cached;
            return true;
        }

        if (_users.Verify(name, password) != AuthOutcome.Ok) return false;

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

public static class Program
{
    public static int Main(string[] args)
    {
        var options = ServerOptions.Parse(args);
        if (options.Help)
        {
            Console.WriteLine(ServerOptions.Usage);
            return 0;
        }

        var users = new UserStore(options.UsersFile);

        foreach (var entry in options.NewUsers)
        {
            var (name, password, projects) = entry;
            users.SetPassword(name, password, projects);
            Console.WriteLine($"user: {name} (password updated)");
        }
        foreach (var name in options.RemovedUsers)
        {
            Console.WriteLine(users.Remove(name) ? $"user: {name} (removed)" : $"user: {name} (not found)");
        }

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });

        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, BeadJsonContext.Default);
        });

        var app = builder.Build();
        var registry = new ProjectRegistry(options.Root, options.Databases, options.AllowCreate, options.DatabaseFile);
        var authorizer = new ServerAuthorizer(users, options.ApiKey ?? Environment.GetEnvironmentVariable("BEADS_API_KEY"));
        var sessions = new SessionTokens();

        int? Authorize(HttpContext context, out string user)
        {
            if (authorizer.TryAuthenticate(context, sessions, out user)) return null;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"bds-server\"";
            return 401;
        }

        string Unauthorized()
        {
            return JsonSerializer.Serialize(
                new RpcResponse { Ok = false, Error = "authentication required (username/password or api key)", Code = "unauthorized" },
                BeadJsonContext.Default.RpcResponse);
        }

        app.MapGet("/health", () => Results.Text("ok"));

        app.MapGet("/v1/projects", (HttpContext context) =>
        {
            if (Authorize(context, out var user) is { } code) return Results.Text(Unauthorized(), "application/json", Encoding.UTF8, code);

            var visible = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var project in registry.Projects)
            {
                if (!users.Any || users.AllowsProject(user, project.Key)) visible[project.Key] = project.Value;
            }
            return Results.Text(
                JsonSerializer.Serialize(visible, BeadJsonContext.Default.DictionaryStringString), "application/json");
        });

        app.MapPost("/v1/rpc", async (HttpContext context) =>
        {
            if (Authorize(context, out var user) is { } code)
            {
                return Results.Text(Unauthorized(), "application/json", Encoding.UTF8, code);
            }

            RpcRequest? request;
            try
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                request = JsonSerializer.Deserialize(body, BeadJsonContext.Default.RpcRequest);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.Op))
            {
                return Results.Text(
                    JsonSerializer.Serialize(new RpcResponse { Ok = false, Error = "invalid request body", Code = "invalid" },
                        BeadJsonContext.Default.RpcResponse),
                    "application/json", Encoding.UTF8, 400);
            }

            var requestedProject = request.Project;
            if (context.Request.Headers.TryGetValue("X-BeadSharp-Project", out var headerProject) &&
                !string.IsNullOrWhiteSpace(headerProject.ToString()))
            {
                requestedProject = headerProject.ToString();
            }

            RpcResponse response;
            try
            {
                var projectName = BeadsIds.SanitizeProject(string.IsNullOrWhiteSpace(requestedProject) ? "default" : requestedProject);
                if (users.Any && !users.AllowsProject(user, projectName))
                {
                    return Results.Text(
                        JsonSerializer.Serialize(new RpcResponse
                        {
                            Ok = false,
                            Error = $"user '{user}' may not access project '{projectName}'",
                            Code = "forbidden"
                        }, BeadJsonContext.Default.RpcResponse),
                        "application/json", Encoding.UTF8, 403);
                }

                var project = registry.ResolveProject(projectName);
                var store = registry.GetStore(project);
                var result = StoreRpc.Dispatch(store, request.Op, request.Args);
                response = new RpcResponse { Ok = true, Result = result };
            }
            catch (BeadException ex)
            {
                response = new RpcResponse { Ok = false, Error = ex.Message, Code = ex.Code };
            }
            catch (SqliteException ex)
            {
                response = new RpcResponse { Ok = false, Error = ex.Message, Code = "sqlite" };
            }
            catch (Exception ex)
            {
                response = new RpcResponse { Ok = false, Error = ex.Message, Code = "server" };
            }

            return Results.Text(JsonSerializer.Serialize(response, BeadJsonContext.Default.RpcResponse), "application/json");
        });

        app.MapGet("/v1/context", (HttpContext context) =>
        {
            if (Authorize(context, out var user) is { } code) return Results.Text(Unauthorized(), "application/json", Encoding.UTF8, code);

            var visible = registry.Projects.Keys
                .Where(p => !users.Any || users.AllowsProject(user, p))
                .ToList();

            var payload = new Dictionary<string, string>
            {
                ["server"] = "bds-server",
                ["version"] = BeadVersion.SemVer,
                ["root"] = registry.Root,
                ["user"] = user,
                ["auth"] = authorizer.IsOpen ? "open" : "basic",
                ["projects"] = string.Join(",", visible)
            };
            return Results.Text(JsonSerializer.Serialize(payload, BeadJsonContext.Default.DictionaryStringString), "application/json");
        });

        WebUi.Map(app, registry, users, authorizer, sessions);

        Console.WriteLine($"bds-server {BeadVersion.SemVer} listening on {options.Url}");
        Console.WriteLine($"  root:  {registry.Root}");
        Console.WriteLine($"  db:    {registry.DatabasePath}");
        Console.WriteLine($"  users: {users.Count} ({users.Path})");
        Console.WriteLine($"  ui:    {options.DisplayUrl}{WebUi.Route}");
        if (options.ListensOnAllInterfaces)
        {
            Console.WriteLine("  note:  listening on every interface; reachable from the LAN as http://<host-ip>:" +
                              $"{options.Port}{WebUi.Route}");
        }
        if (authorizer.IsOpen)
        {
            Console.Error.WriteLine("warning: no users configured - every request is accepted (use --user name:password)");
        }
        foreach (var project in registry.Projects)
        {
            Console.WriteLine($"  project: {project.Key} -> {project.Value}");
        }
        if (registry.ImportedProjects.Count > 0)
        {
            Console.WriteLine($"  imported into {Path.GetFileName(registry.DatabasePath)}: " +
                              string.Join(", ", registry.ImportedProjects));
        }
        Console.WriteLine(registry.AllowCreate
            ? "  projects: created on demand under --root"
            : "  projects: creation disabled (--no-create)");

        app.Run(options.Url);
        registry.Dispose();
        return 0;
    }
}

public sealed class ServerOptions
{
    public string Root { get; private set; } = Directory.GetCurrentDirectory();
    public string Url { get; private set; } = "http://127.0.0.1:8787";
    public string? ApiKey { get; private set; }
    public bool Help { get; private set; }
    public bool AllowCreate { get; private set; } = true;
    public string UsersFile { get; private set; } = "";

    /// <summary>Overrides the shared database file (default <c>&lt;root&gt;/bds.db</c>).</summary>
    public string? DatabaseFile { get; private set; }

    public List<string> Databases { get; } = new();
    public List<(string User, string Password, List<string> Projects)> NewUsers { get; } = new();
    public List<string> RemovedUsers { get; } = new();

    /// <summary>
    /// The listen URL rewritten for humans: a wildcard host (<c>*</c>, <c>+</c>, <c>0.0.0.0</c>, <c>[::]</c>)
    /// cannot be typed into a browser, so the startup banner shows <c>localhost</c> instead.
    /// </summary>
    public string DisplayUrl
    {
        get
        {
            var url = Url.TrimEnd('/');
            foreach (var wildcard in new[] { "://*", "://+", "://0.0.0.0", "://[::]", "://::" })
            {
                if (url.StartsWith("http" + wildcard, StringComparison.OrdinalIgnoreCase))
                {
                    return "http" + "://localhost" + url[("http" + wildcard).Length..];
                }
            }
            return url;
        }
    }

    /// <summary>True when the listen URL binds every interface (a wildcard host).</summary>
    public bool ListensOnAllInterfaces =>
        Url.Contains("://*", StringComparison.Ordinal) ||
        Url.Contains("://+", StringComparison.Ordinal) ||
        Url.Contains("://0.0.0.0", StringComparison.Ordinal) ||
        Url.Contains("://[::]", StringComparison.Ordinal);

    /// <summary>The port part of <see cref="Url"/>, or 80 when it is not explicit.</summary>
    public int Port
    {
        get
        {
            var text = Url.TrimEnd('/');
            var colon = text.LastIndexOf(':');
            return colon >= 0 && int.TryParse(text[(colon + 1)..], out var port) ? port : 80;
        }
    }

    public const string Usage = """
bds-server - HTTP API for BeadSharp workspaces (AOT, SQLite backed)

Usage:
  bds-server [flags]

Flags:
      --root <dir>         Directory holding projects (each subdir with .bdsharp/)
      --port <port>        Port to bind (default 8787)
      --host <host>        Host to bind: 127.0.0.1 (default), 0.0.0.0 or * for every interface
      --url <url>          Full listen URL (overrides --host/--port), e.g. http://*:8787
      --db-file <path>     Shared database for every project (default <root>/bds.db)
      --db <name=path>     Keep one project in its own database file (repeatable)
      --user <name:pass>   Create or reset an account; add ':p1,p2' to limit its projects
      --remove-user <name> Delete an account
      --users-file <path>  Credentials file (default <root>/users.json)
      --api-key <key>      Also accept this value in X-Api-Key (service token)
      --no-create          Do not create unknown projects on demand
  -h, --help               Show this help

Accounts:
  Passwords are stored PBKDF2-SHA256 hashed in the users file; the clear password is
  never written. Credentials are checked with HTTP Basic, which is what Dolt/bd remotes
  use, so the same URL form works:  bds init --server http://user:pass@host:8787

Endpoints:
  GET  /health          Liveness probe
  GET  /v1/context      Server identity, authenticated user, visible projects
  GET  /v1/projects     Project name -> database path (filtered by account)
  POST /v1/rpc          Single RPC entry point (Authorization: Basic, X-BeadSharp-Project)
  GET  /ui              Web console (same accounts; logs in via POST /v1/session)
""";

    public static ServerOptions Parse(string[] args)
    {
        var options = new ServerOptions();
        var host = "127.0.0.1";
        var port = 8787;
        string? url = null;
        string? usersFile = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new BeadException($"{arg} requires a value", 2, "invalid");

            switch (arg)
            {
                case "-h":
                case "--help":
                    options.Help = true;
                    break;
                case "--root":
                    options.Root = Path.GetFullPath(Next());
                    break;
                case "--port":
                    port = int.Parse(Next());
                    break;
                case "--host":
                    host = Next();
                    break;
                case "--url":
                    url = Next();
                    break;
                case "--db":
                    options.Databases.Add(Next());
                    break;
                case "--db-file":
                    options.DatabaseFile = Path.GetFullPath(Next());
                    break;
                case "--api-key":
                    options.ApiKey = Next();
                    break;
                case "--user":
                    options.NewUsers.Add(ParseUser(Next()));
                    break;
                case "--remove-user":
                    options.RemovedUsers.Add(Next().Trim());
                    break;
                case "--users-file":
                    usersFile = Next();
                    break;
                case "--no-create":
                    options.AllowCreate = false;
                    break;
                case "--allow-create":
                    options.AllowCreate = true;
                    break;
            }
        }

        options.Url = url ?? $"http://{host}:{port}";
        options.UsersFile = Path.GetFullPath(usersFile ?? Path.Combine(options.Root, "users.json"));
        return options;
    }

    /// <summary>Parses <c>name:password[:project1,project2]</c>.</summary>
    public static (string User, string Password, List<string> Projects) ParseUser(string spec)
    {
        var text = spec.Trim();
        var first = text.IndexOf(':');
        if (first <= 0) throw new BeadException("--user expects name:password", 2, "invalid");

        var name = text[..first].Trim();
        var rest = text[(first + 1)..];
        var second = rest.IndexOf(':');
        var password = second < 0 ? rest : rest[..second];
        var projects = second < 0
            ? new List<string>()
            : rest[(second + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        if (name.Length == 0) throw new BeadException("--user: username is required", 2, "invalid");
        if (password.Length == 0) throw new BeadException("--user: password is required", 2, "invalid");
        return (name, password, projects);
    }
}
