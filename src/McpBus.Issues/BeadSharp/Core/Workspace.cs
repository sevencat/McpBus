using System.Text;
using System.Text.Json;
using BeadSharp.Core.Support;

namespace BeadSharp.Core;

/// <summary>A BeadSharp workspace: the <c>.bdsharp</c> state directory plus its configuration.</summary>
public sealed class Workspace
{
    /// <summary>Name of the per-project state directory.</summary>
    public const string DirectoryName = ".bdsharp";

    /// <summary>Database file name created by <see cref="Create"/>.</summary>
    public const string DatabaseFileName = "bdsharp.db";

    /// <summary>JSONL export file name created by <see cref="Create"/>.</summary>
    public const string JsonlFileName = "issues.jsonl";

    public required string Root { get; init; }
    public required string BeadsDir { get; init; }
    public required string DatabasePath { get; init; }
    public required string JsonlPath { get; init; }
    public string Prefix { get; set; } = "bdsharp";
    public required string ProjectName { get; set; }
    public string? ServerUrl { get; set; }
    public string? ApiKey { get; set; }

    /// <summary>Remote account name (HTTP Basic); see <see cref="Password"/>.</summary>
    public string? UserName { get; set; }

    /// <summary>Remote account password. Stored in config.yaml, overridable by environment variable.</summary>
    public string? Password { get; set; }

    /// <summary>Agent instructions file (relative to <see cref="Root"/>), set by <c>init --agents-file</c>.</summary>
    public string AgentsFile { get; set; } = Agents.AgentInstructions.DefaultFileName;

    public bool IsRemote => !string.IsNullOrWhiteSpace(ServerUrl);

    public string ConfigPath => Path.Combine(BeadsDir, "config.yaml");
    public string MetadataPath => Path.Combine(BeadsDir, "metadata.json");

    public const string EnvDir = "BDSHARP_DIR";
    public const string EnvDirLegacy = "BEADS_DIR";
    public const string EnvServer = "BEADS_SERVER";
    public const string EnvApiKey = "BEADS_API_KEY";
    public const string EnvProject = "BEADS_PROJECT";
    public const string EnvUser = "BDSHARP_USER";
    public const string EnvUserLegacy = "BEADS_USER";
    public const string EnvPassword = "BDSHARP_PASSWORD";
    public const string EnvPasswordLegacy = "BEADS_PASSWORD";

    /// <summary>Keys that must live in config.yaml so a workspace can be opened before connecting.</summary>
    public static readonly string[] ConnectionKeys = ["server", "api-key", "project", "user", "password"];

    /// <summary>Settings stored in config.yaml because they are read before the database is opened.</summary>
    public static readonly string[] FileKeys = ["server", "api-key", "project", "user", "password", "agents-file"];

    /// <summary>True for keys that live in config.yaml, so they can be read and written without a connection.</summary>
    public static bool IsFileKey(string key) => FileKeys.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads a config.yaml key; no database or server access is involved.</summary>
    public string? GetFileValue(string key) => key.ToLowerInvariant() switch
    {
        "server" => ServerUrl,
        "api-key" => ApiKey,
        "user" => UserName,
        "password" => Password,
        "agents-file" => AgentsFile,
        _ => ProjectName
    };

    /// <summary>
    /// Writes a config.yaml key and persists it. Credentials embedded in a server URL are folded into
    /// <see cref="UserName"/>/<see cref="Password"/>, so switching modes with one command works.
    /// </summary>
    public void SetFileValue(string key, string? value)
    {
        switch (key.ToLowerInvariant())
        {
            case "server":
                ServerUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                if (ServerUrl is not null)
                {
                    var (url, user, password) = Storage.Remote.RemoteStore.SplitCredentials(ServerUrl);
                    ServerUrl = url;
                    if (!string.IsNullOrWhiteSpace(user)) UserName = user;
                    if (!string.IsNullOrEmpty(password)) Password = password;
                }
                break;
            case "api-key":
                ApiKey = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                break;
            case "user":
                UserName = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                break;
            case "password":
                Password = string.IsNullOrEmpty(value) ? null : value;
                break;
            case "agents-file":
                AgentsFile = string.IsNullOrWhiteSpace(value)
                    ? Agents.AgentInstructions.DefaultFileName
                    : Agents.AgentInstructions.NormalizeRelativePath(value!);
                break;
            default:
                ProjectName = string.IsNullOrWhiteSpace(value)
                    ? BeadsIds.SanitizeProject(Path.GetFileName(Root))
                    : BeadsIds.SanitizeProject(value!);
                break;
        }
        SaveConnectionSettings();
    }

    public static Workspace? Find(string? startDirectory = null, string? databaseOverride = null)
    {
        var envDir = Environment.GetEnvironmentVariable(EnvDir);
        if (string.IsNullOrWhiteSpace(envDir)) envDir = Environment.GetEnvironmentVariable(EnvDirLegacy);
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            var dir = Path.GetFullPath(envDir.Trim());
            if (Directory.Exists(dir)) return FromBeadsDir(dir, databaseOverride);
        }

        if (!string.IsNullOrWhiteSpace(databaseOverride))
        {
            var dbPath = Path.GetFullPath(databaseOverride);
            var beadsDir = Path.GetDirectoryName(dbPath)!;
            return FromBeadsDir(beadsDir, dbPath, allowMissing: true);
        }

        var current = Path.GetFullPath(startDirectory ?? Directory.GetCurrentDirectory());
        for (var depth = 0; depth < 64; depth++)
        {
            var candidate = Path.Combine(current, DirectoryName);
            if (Directory.Exists(candidate)) return FromBeadsDir(candidate, null);

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) break;
            current = parent;
        }
        return null;
    }

    public static Workspace FromBeadsDir(string beadsDir, string? databaseOverride = null, bool allowMissing = false)
    {
        beadsDir = Path.GetFullPath(beadsDir);
        if (!Directory.Exists(beadsDir) && !allowMissing)
            throw new BeadException($"not a BeadSharp workspace (missing {beadsDir}); run 'bds init' first");

        var databaseName = DatabaseFileName;
        var jsonlName = JsonlFileName;
        var metadataPath = Path.Combine(beadsDir, "metadata.json");
        if (File.Exists(metadataPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metadataPath));
                if (doc.RootElement.TryGetProperty("database", out var db) && db.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(db.GetString()))
                {
                    databaseName = db.GetString()!;
                }
                if (doc.RootElement.TryGetProperty("jsonl_export", out var jsonl) && jsonl.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(jsonl.GetString()))
                {
                    jsonlName = jsonl.GetString()!;
                }
            }
            catch (JsonException)
            {
                // keep defaults
            }
        }

        var root = Path.GetFileName(beadsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Equals(DirectoryName, StringComparison.OrdinalIgnoreCase)
            ? (Path.GetDirectoryName(beadsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? beadsDir)
            : beadsDir;

        var workspace = new Workspace
        {
            Root = root,
            BeadsDir = beadsDir,
            DatabasePath = databaseOverride ?? Path.Combine(beadsDir, databaseName),
            JsonlPath = Path.Combine(beadsDir, jsonlName),
            Prefix = BeadsIds.SanitizePrefix(Path.GetFileName(root)),
            ProjectName = BeadsIds.SanitizeProject(Path.GetFileName(root))
        };

        var yaml = ReadSimpleYaml(workspace.ConfigPath);
        if (yaml.TryGetValue("server", out var server) && !string.IsNullOrWhiteSpace(server)) workspace.ServerUrl = server;
        if (yaml.TryGetValue("api-key", out var key) && !string.IsNullOrWhiteSpace(key)) workspace.ApiKey = key;
        if (yaml.TryGetValue("project", out var project) && !string.IsNullOrWhiteSpace(project)) workspace.ProjectName = BeadsIds.SanitizeProject(project);
        if (yaml.TryGetValue("user", out var user) && !string.IsNullOrWhiteSpace(user)) workspace.UserName = user;
        if (yaml.TryGetValue("password", out var password) && !string.IsNullOrWhiteSpace(password)) workspace.Password = password;
        if (yaml.TryGetValue("agents-file", out var agentsFile) && !string.IsNullOrWhiteSpace(agentsFile))
        {
            workspace.AgentsFile = Agents.AgentInstructions.NormalizeRelativePath(agentsFile);
        }

        var envServer = Environment.GetEnvironmentVariable(EnvServer);
        if (!string.IsNullOrWhiteSpace(envServer)) workspace.ServerUrl = envServer.Trim();
        var envKey = Environment.GetEnvironmentVariable(EnvApiKey);
        if (!string.IsNullOrWhiteSpace(envKey)) workspace.ApiKey = envKey.Trim();
        var envProject = Environment.GetEnvironmentVariable(EnvProject);
        if (!string.IsNullOrWhiteSpace(envProject)) workspace.ProjectName = BeadsIds.SanitizeProject(envProject);

        var envUser = FirstSet(EnvUser, EnvUserLegacy);
        if (envUser is not null) workspace.UserName = envUser;
        var envPassword = FirstSet(EnvPassword, EnvPasswordLegacy);
        if (envPassword is not null) workspace.Password = envPassword;

        return workspace;
    }

    private static string? FirstSet(params string[] names)
    {
        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return null;
    }

    public static Workspace Create(string rootDirectory, string? prefix, string? serverUrl = null)
    {
        var root = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(root);
        var beadsDir = Path.Combine(root, DirectoryName);
        Directory.CreateDirectory(beadsDir);

        var workspace = new Workspace
        {
            Root = root,
            BeadsDir = beadsDir,
            DatabasePath = Path.Combine(beadsDir, DatabaseFileName),
            JsonlPath = Path.Combine(beadsDir, JsonlFileName),
            Prefix = BeadsIds.SanitizePrefix(prefix ?? Path.GetFileName(root)),
            ProjectName = BeadsIds.SanitizeProject(Path.GetFileName(root)),
            ServerUrl = serverUrl
        };

        File.WriteAllText(workspace.MetadataPath,
            "{\n  \"database\": \"bdsharp.db\",\n  \"jsonl_export\": \"issues.jsonl\"\n}\n", new UTF8Encoding(false));

        if (!File.Exists(workspace.JsonlPath)) File.WriteAllText(workspace.JsonlPath, "", new UTF8Encoding(false));

        var config = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(serverUrl)) config["server"] = serverUrl!;
        WriteSimpleYaml(workspace.ConfigPath, config);
        return workspace;
    }

    /// <summary>Writes config.yaml keys that must be readable before the database is opened.</summary>
    public void SaveConnectionSettings()
    {
        var yaml = ReadSimpleYaml(ConfigPath);
        if (string.IsNullOrWhiteSpace(ServerUrl)) yaml.Remove("server");
        else yaml["server"] = ServerUrl!;
        if (string.IsNullOrWhiteSpace(ApiKey)) yaml.Remove("api-key");
        else yaml["api-key"] = ApiKey!;
        if (string.IsNullOrWhiteSpace(UserName)) yaml.Remove("user");
        else yaml["user"] = UserName!;
        if (string.IsNullOrWhiteSpace(Password)) yaml.Remove("password");
        else yaml["password"] = Password!;
        if (string.IsNullOrWhiteSpace(ServerUrl)) yaml.Remove("server");
        else yaml["server"] = ServerUrl!;
        if (string.IsNullOrWhiteSpace(ProjectName) ||
            ProjectName.Equals(BeadsIds.SanitizeProject(Path.GetFileName(Root)), StringComparison.OrdinalIgnoreCase))
        {
            yaml.Remove("project");
        }
        else
        {
            yaml["project"] = ProjectName;
        }
        if (string.IsNullOrWhiteSpace(AgentsFile) ||
            AgentsFile.Equals(Agents.AgentInstructions.DefaultFileName, StringComparison.OrdinalIgnoreCase))
        {
            yaml.Remove("agents-file");
        }
        else
        {
            yaml["agents-file"] = AgentsFile;
        }
        WriteSimpleYaml(ConfigPath, yaml);
    }

    /// <summary>Absolute path of the managed agent-instructions file.</summary>
    public string AgentsFilePath =>
        Path.Combine(Root, AgentsFile.Replace('/', Path.DirectorySeparatorChar));

    public static Dictionary<string, string> ReadSimpleYaml(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return result;
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.TrimEnd();
            if (line.Length == 0 || line.TrimStart().StartsWith('#')) continue;
            var indent = line.Length - line.TrimStart().Length;
            if (indent > 0) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (value.StartsWith('"') && value.EndsWith('"') && value.Length >= 2) value = value[1..^1];
            else if (value.StartsWith('\'') && value.EndsWith('\'') && value.Length >= 2) value = value[1..^1];
            var comment = value.IndexOf(" #", StringComparison.Ordinal);
            if (comment >= 0) value = value[..comment].TrimEnd();
            result[key] = value;
        }
        return result;
    }

    public static void WriteSimpleYaml(string path, Dictionary<string, string> values)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# BeadSharp workspace configuration (.bdsharp/config.yaml)");
        builder.AppendLine("# Connection keys live here; all other settings live in the database.");
        foreach (var pair in values.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            builder.Append(pair.Key).Append(": ").AppendLine(pair.Value);
        }
        File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
    }
}
