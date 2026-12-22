namespace McpBus.Desktop;

/// <summary>
/// 桌面壳的启动参数与环境约定。
/// 数据目录缺省为 exe 同目录（设计决定：SQLite 日志/配置统一放 exe 同目录），
/// 可用 --data-dir / MCPBUS_DATA_DIR 覆盖。
/// </summary>
public static class DeskEnv
{
    public static string DataDir { get; set; } = AppContext.BaseDirectory;

    public static int Port { get; set; } = 5188;

    public static string Host { get; set; } = "127.0.0.1";

    /// <summary>远程 Server 地址（--attach）；非空时不启动本地内置宿主。</summary>
    public static string? AttachUrl { get; set; }

    /// <summary>连接远程 Server 的 token（--token / MCPBUS_TOKEN）。</summary>
    public static string? Token { get; set; }

    /// <summary>数据目录下资源根：&lt;DataDir&gt;/data</summary>
    public static string StateDirectory => Path.Combine(DataDir, "data");

    public static void Parse(string[] args)
    {
        var envData = Environment.GetEnvironmentVariable("MCPBUS_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envData)) DataDir = envData!;
        if (int.TryParse(Environment.GetEnvironmentVariable("MCPBUS_PORT"), out var envPort)) Port = envPort;
        var envHost = Environment.GetEnvironmentVariable("MCPBUS_HOST");
        if (!string.IsNullOrWhiteSpace(envHost)) Host = envHost!;
        var envAttach = Environment.GetEnvironmentVariable("MCPBUS_ATTACH");
        if (!string.IsNullOrWhiteSpace(envAttach)) AttachUrl = envAttach!;
        var envToken = Environment.GetEnvironmentVariable("MCPBUS_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken)) Token = envToken!;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (arg)
            {
                case "--data-dir": DataDir = Next(); break;
                case "--port": Port = int.Parse(Next()); break;
                case "--host": Host = Next(); break;
                case "--attach": AttachUrl = Next(); break;
                case "--token": Token = Next(); break;
            }
        }

        DataDir = Path.GetFullPath(DataDir);
        Directory.CreateDirectory(DataDir);
    }
}
