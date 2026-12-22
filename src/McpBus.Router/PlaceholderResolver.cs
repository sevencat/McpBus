using System.Text.RegularExpressions;

namespace McpBus.Router;

/// <summary>占位符替换上下文（设计 §9.2 / §9.6）。</summary>
public sealed record PlaceholderContext
{
    public string WorkspacePath { get; init; } = "";
    public string DataDir { get; init; } = "";
    /// <summary>仅 QA 阶段生效；其它情况留空。</summary>
    public string JobId { get; init; } = "";
    public string JobWorkDir { get; init; } = "";
    public string WorkspaceName => string.IsNullOrWhiteSpace(WorkspacePath)
        ? ""
        : Path.GetFileName(WorkspacePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
}

/// <summary>
/// 替换 <c>${workspace}</c>、<c>${workspaceName}</c>、<c>${env.NAME}</c>、<c>${jobId}</c>、
/// <c>${dataDir}</c>、<c>${jobWorkDir}</c>；未知占位符原样保留。
/// </summary>
public static class PlaceholderResolver
{
    /// <summary>基础环境变量白名单：上游 MCP 不会继承 McpBus/IDE 的密钥类变量。</summary>
    public static readonly string[] BaseEnvAllowlist =
        ["PATH", "SYSTEMROOT", "TEMP", "TMP", "USERPROFILE", "HOME", "COMSPEC", "PATHEXT", "LANG", "LC_ALL", "TZ"];

    public static string? Resolve(string? value, PlaceholderContext ctx)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("${")) return value;
        var result = value
            .Replace("${workspaceName}", ctx.WorkspaceName, StringComparison.Ordinal)
            .Replace("${workspace}", ctx.WorkspacePath, StringComparison.Ordinal)
            .Replace("${dataDir}", ctx.DataDir, StringComparison.Ordinal)
            .Replace("${jobWorkDir}", ctx.JobWorkDir, StringComparison.Ordinal)
            .Replace("${jobId}", ctx.JobId, StringComparison.Ordinal);
        return Regex.Replace(result, @"\$\{env\.([A-Za-z_][A-Za-z0-9_]*)\}",
            m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? "");
    }

    /// <summary>生成占位符替换后的新配置（不修改共享的启动配置）。</summary>
    public static ServerConfigDto ResolveServer(ServerConfigDto source, PlaceholderContext ctx) => new()
    {
        Type = source.Type,
        Command = Resolve(source.Command, ctx) ?? "",
        Args = source.Args.Select(a => Resolve(a, ctx) ?? "").ToList(),
        Env = source.Env.ToDictionary(kv => Resolve(kv.Key, ctx) ?? kv.Key, kv => Resolve(kv.Value, ctx) ?? "",
            StringComparer.Ordinal),
        Cwd = Resolve(source.Cwd, ctx),
        Tools = new ServerToolsDto
        {
            Mode = source.Tools.Mode,
            Names = source.Tools.Names.Select(n => Resolve(n, ctx) ?? "").ToList(),
            Pattern = Resolve(source.Tools.Pattern, ctx)
        },
        Startup = source.Startup,
        IdleTimeoutSec = source.IdleTimeoutSec,
        CallTimeoutMs = source.CallTimeoutMs,
        Url = Resolve(source.Url, ctx),
        Headers = source.Headers.ToDictionary(kv => Resolve(kv.Key, ctx) ?? kv.Key, kv => Resolve(kv.Value, ctx) ?? "",
            StringComparer.Ordinal)
    };

    /// <summary>构造上游 stdio 进程环境变量：仅白名单基础变量 + 显式 env。</summary>
    public static Dictionary<string, string> PrepareProcessEnv(ServerConfigDto resolved,
        IReadOnlyDictionary<string, string>? extra = null)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in BaseEnvAllowlist)
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (value is not null) env[key] = value;
        }
        foreach (var (key, value) in resolved.Env) env[key] = value;
        if (extra is not null)
        {
            foreach (var (key, value) in extra) env[key] = value;
        }
        return env;
    }
}
