using System.Security.Cryptography;
using System.Text;

namespace McpBus.Issues;

/// <summary>
/// 本地服务 token 管理：启动时生成并写入 <c>&lt;DataDir&gt;/server.token</c>（限制为本机用户可读写），
/// 写入类 REST 路由与 Proxy 共享它（设计 §8.1 / §8.6）。Desktop 内置模式进程内调用免 token。
/// </summary>
public static class ServerToken
{
    public const string FileName = "server.token";
    public const string HeaderName = "X-McpBus-Token";
    public const string EnvName = "MCPBUS_TOKEN";

    public static string PathFor(string dataDir) => Path.Combine(dataDir, FileName);

    public static string LoadOrCreate(string dataDir, string? overrideToken = null)
    {
        Directory.CreateDirectory(dataDir);
        if (!string.IsNullOrWhiteSpace(overrideToken))
        {
            WriteToken(PathFor(dataDir), overrideToken.Trim());
            return overrideToken.Trim();
        }

        var path = PathFor(dataDir);
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length > 0) return existing;
        }

        var token = NewToken();
        WriteToken(path, token);
        return token;
    }

    public static string GenerateNew(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var token = NewToken();
        WriteToken(PathFor(dataDir), token);
        return token;
    }

    public static string? FindForProxy(string? cliToken, string? dataDir = null)
    {
        if (!string.IsNullOrWhiteSpace(cliToken)) return cliToken.Trim();
        var env = Environment.GetEnvironmentVariable(EnvName);
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        foreach (var dir in CandidateDataDirs(dataDir))
        {
            var path = PathFor(dir);
            if (File.Exists(path))
            {
                var token = File.ReadAllText(path).Trim();
                if (token.Length > 0) return token;
            }
        }
        return null;
    }

    public static IEnumerable<string> CandidateDataDirs(string? explicitDir = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            yield return Path.GetFullPath(explicitDir);
            yield break;
        }

        yield return AppDataDir();
        yield return AppContext.BaseDirectory;
    }

    public static string AppDataDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "McpBus");

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    private static void WriteToken(string path, string token)
    {
        var bytes = new UTF8Encoding(false).GetBytes(token);
        try
        {
            File.WriteAllBytes(path, bytes);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (IOException)
        {
            // 另一个进程刚刚创建了 token：沿用现有内容。
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path).Trim();
                if (existing.Length > 0) return;
            }
            throw;
        }
    }
}
