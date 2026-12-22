using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using BeadSharp.Core.Json;
using BeadSharp.Core.Support;

namespace BeadSharp.Core.Auth;

/// <summary>One account. Only the PBKDF2 salt/hash is stored, never the password.</summary>
public sealed class UserRecord
{
    [JsonPropertyName("username")] public string UserName { get; set; } = "";
    [JsonPropertyName("salt")] public string Salt { get; set; } = "";
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("iterations")] public int Iterations { get; set; } = UserStore.DefaultIterations;

    /// <summary>Project names this account may use; <c>*</c> (the default) means every project.</summary>
    [JsonPropertyName("projects")] public List<string> Projects { get; set; } = ["*"];
}

/// <summary>Serialized form of the users file.</summary>
public sealed class UsersFile
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("users")] public List<UserRecord> Users { get; set; } = new();
}

public enum AuthOutcome
{
    Ok,
    UnknownUser,
    BadPassword
}

/// <summary>
/// Username/password store for <c>bds-server</c>. Credentials live in a JSON file next to the
/// server root, hashed with PBKDF2-SHA256 (the same primitive bd/Dolt credentials rely on), so the
/// file can be backed up or edited by <c>bds-server</c> without ever holding a clear password.
/// </summary>
public sealed class UserStore
{
    public const int DefaultIterations = 210_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private readonly object _gate = new();
    private readonly List<UserRecord> _users = new();

    public UserStore(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        Load();
    }

    public string Path { get; }

    public int Count
    {
        get
        {
            lock (_gate) return _users.Count;
        }
    }

    public IReadOnlyList<UserRecord> Users
    {
        get
        {
            lock (_gate) return _users.ToList();
        }
    }

    public bool Any
    {
        get
        {
            lock (_gate) return _users.Count > 0;
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            _users.Clear();
            if (!File.Exists(Path)) return;

            UsersFile? file;
            try
            {
                file = BeadJson.Deserialize<UsersFile>(File.ReadAllText(Path));
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new BeadException($"cannot parse users file '{Path}': {ex.Message}", 1, "users_file");
            }

            if (file?.Users is null) return;
            foreach (var user in file.Users)
            {
                if (string.IsNullOrWhiteSpace(user.UserName)) continue;
                if (user.Projects.Count == 0) user.Projects = ["*"];
                if (user.Iterations <= 0) user.Iterations = DefaultIterations;
                _users.Add(user);
            }
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var file = new UsersFile { Users = _users.OrderBy(u => u.UserName, StringComparer.OrdinalIgnoreCase).ToList() };
            File.WriteAllText(Path, BeadJson.Serialize(file));
        }
    }

    /// <summary>Creates or replaces an account. An empty project list means "all projects".</summary>
    public void SetPassword(string userName, string password, IEnumerable<string>? projects = null)
    {
        var name = Normalize(userName);
        if (name.Length == 0) throw new BeadException("username is required", 2, "invalid");
        if (string.IsNullOrEmpty(password)) throw new BeadException("password is required", 2, "invalid");

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(password, salt, DefaultIterations);

        var allowed = (projects ?? []).Select(BeadsIds.SanitizeProject).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (allowed.Count == 0) allowed = ["*"];

        lock (_gate)
        {
            var existing = _users.FirstOrDefault(u => u.UserName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                _users.Add(new UserRecord
                {
                    UserName = name,
                    Salt = Convert.ToBase64String(salt),
                    Hash = Convert.ToBase64String(hash),
                    Iterations = DefaultIterations,
                    Projects = allowed
                });
            }
            else
            {
                existing.UserName = name;
                existing.Salt = Convert.ToBase64String(salt);
                existing.Hash = Convert.ToBase64String(hash);
                existing.Iterations = DefaultIterations;
                existing.Projects = allowed;
            }
        }
        Save();
    }

    public bool Remove(string userName)
    {
        var name = Normalize(userName);
        lock (_gate)
        {
            var removed = _users.RemoveAll(u => u.UserName.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0;
            if (!removed) return false;
        }
        Save();
        return true;
    }

    public AuthOutcome Verify(string userName, string password)
    {
        var name = Normalize(userName);
        UserRecord? record;
        lock (_gate)
        {
            record = _users.FirstOrDefault(u => u.UserName.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        if (record is null) return AuthOutcome.UnknownUser;

        byte[] salt;
        byte[] expected;
        try
        {
            salt = Convert.FromBase64String(record.Salt);
            expected = Convert.FromBase64String(record.Hash);
        }
        catch (FormatException)
        {
            return AuthOutcome.BadPassword;
        }

        var actual = Derive(password, salt, record.Iterations <= 0 ? DefaultIterations : record.Iterations);
        return CryptographicOperations.FixedTimeEquals(actual, expected) ? AuthOutcome.Ok : AuthOutcome.BadPassword;
    }

    /// <summary>True when the account may read/write <paramref name="project"/>.</summary>
    public bool AllowsProject(string userName, string project)
    {
        var name = Normalize(userName);
        lock (_gate)
        {
            var record = _users.FirstOrDefault(u => u.UserName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (record is null) return false;
            if (record.Projects.Count == 0) return true;
            if (record.Projects.Any(p => p == "*")) return true;

            var wanted = BeadsIds.SanitizeProject(project);
            return record.Projects.Any(p => p.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static string Normalize(string? userName) => (userName ?? "").Trim();

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, HashBytes);
}
