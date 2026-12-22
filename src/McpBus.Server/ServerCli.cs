using McpBus.Issues;

namespace McpBus.Server;

/// <summary>McpBus.Server 启动参数（设计 §4.2 / §8.6）。</summary>
public sealed class ServerCliOptions
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5188;
    public string DataDir { get; set; } = ServerToken.AppDataDir();
    public string WorkspacePath { get; set; } = "";
    public string? Token { get; set; }
    /// <summary><c>token</c>（默认，强制鉴权）或 <c>none</c>（仅允许 loopback）。</summary>
    public string Auth { get; set; } = "token";
    public string? CertPath { get; set; }
    public string? CertKeyPath { get; set; }
    public bool Headless { get; set; }
    public bool AllowUnregistered { get; set; }
    public string QaRunner { get; set; } = "codebuddy";
    public string QaCommand { get; set; } = "";
    public string QaExePath { get; set; } = "";
    public List<string> QaWrapperArgs { get; set; } = new();
    public Dictionary<string, string> QaEnvOverrides { get; set; } = new(StringComparer.Ordinal);
    public int QaTimeoutSeconds { get; set; } = 300;
    public bool ShowHelp { get; set; }
}

public static class ServerCli
{
    public static ServerCliOptions Parse(string[] args, ServerCliOptions? defaults = null)
    {
        var o = defaults ?? new ServerCliOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string Next()
            {
                if (i + 1 >= args.Length) throw new ArgumentException($"参数 {arg} 缺少值");
                return args[++i];
            }
            switch (arg)
            {
                case "--host": o.Host = Next(); break;
                case "--port": o.Port = int.Parse(Next()); break;
                case "--data-dir": o.DataDir = Next(); break;
                case "--workspace": o.WorkspacePath = Next(); break;
                case "--token": o.Token = Next(); break;
                case "--auth": o.Auth = Next(); break;
                case "--cert": o.CertPath = Next(); break;
                case "--cert-key": o.CertKeyPath = Next(); break;
                case "--headless": o.Headless = true; break;
                case "--allow-unregistered": o.AllowUnregistered = true; break;
                case "--qa-runner": o.QaRunner = Next(); break;
                case "--qa-command": o.QaCommand = Next(); break;
                case "--qa-exe": o.QaExePath = Next(); break;
                case "--qa-wrapper-arg": o.QaWrapperArgs.Add(Next()); break;
                case "--qa-env":
                    var env = Next();
                    var eq = env.IndexOf('=');
                    if (eq > 0) o.QaEnvOverrides[env[..eq]] = env[(eq + 1)..];
                    break;
                case "--qa-timeout": o.QaTimeoutSeconds = int.Parse(Next()); break;
                case "--help":
                case "-h": o.ShowHelp = true; break;
                default: throw new ArgumentException($"未知参数: {arg}");
            }
        }
        return o;
    }

    public static bool IsLoopback(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var normalized = host.Trim().TrimStart('[').TrimEnd(']').TrimEnd('.');
        return normalized is "127.0.0.1" or "::1" or "localhost" or "0:0:0:0:0:0:0:1" ||
               normalized.StartsWith("127.", StringComparison.Ordinal);
    }

    /// <summary>返回启动校验错误；合法时返回 null。</summary>
    public static string? Validate(ServerCliOptions o)
    {
        if (o.Port is <= 0 or > 65535) return "--port 必须介于 1..65535";
        if (string.IsNullOrWhiteSpace(o.Host)) return "--host 不能为空";
        if (string.IsNullOrWhiteSpace(o.DataDir)) return "--data-dir 不能为空";
        if (o.Auth is not ("token" or "none")) return "--auth 仅支持 token 或 none";
        if (!IsLoopback(o.Host) && o.Auth == "none")
            return $"非 loopback 绑定（--host {o.Host}）禁止无认证启动：请使用 --auth token（配合 --token 或 <DataDir>/server.token）";
        if ((o.CertPath is null) != (o.CertKeyPath is null))
            return "--cert 与 --cert-key 必须同时指定（PEM 证书对）";
        return null;
    }

    public static ServerConfig ToConfig(ServerCliOptions o) => new()
    {
        Host = o.Host,
        Port = o.Port,
        DataDir = o.DataDir,
        WorkspacePath = o.WorkspacePath,
        Token = o.Token,
        AuthMode = o.Auth,
        CertPath = o.CertPath,
        CertKeyPath = o.CertKeyPath,
        AllowUnregistered = o.AllowUnregistered,
        QaRunner = o.QaRunner,
        QaCommand = o.QaCommand,
        QaExePath = o.QaExePath,
        QaWrapperArgs = o.QaWrapperArgs,
        QaEnvOverrides = o.QaEnvOverrides,
        QaTimeoutSeconds = o.QaTimeoutSeconds
    };

    public const string HelpText = """
        McpBus.Server - 任务编排/QA 门禁 HTTP 服务（合并原 bds-server 端点，支持 --headless 远程形态）
        用法: McpBus.Server [--headless] [--host 127.0.0.1] [--port 5188] [--data-dir DIR] [--workspace DIR]
                            [--auth token|none] [--token TOKEN] [--cert PEM] [--cert-key PEM]
                            [--allow-unregistered] [--qa-runner codebuddy|cline|executor-shell|shell|stub] [--qa-command EXE]
                            [--qa-exe PATH] [--qa-wrapper-arg ARG] [--qa-env KEY=VALUE] [--qa-timeout 300]
        安全: --host 非 loopback 时强制 --auth token，token 来自 --token 或 <DataDir>/server.token。
        端点:
          GET  /health /api/health /api/status /api/workspaces
          POST /v1/rpc  (bds-server 兼容, Basic + X-BeadSharp-Project)
          GET  /v1/context /v1/projects /ui
          POST /mcp     (MCP JSON-RPC over HTTP, 需 token)
          POST /api/issues/{next,close,create,comment} /api/qa/test
        """;
}
