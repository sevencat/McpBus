using McpBus.Issues;
using McpBus.Server;

try
{
    var cli = ServerCli.Parse(args);
    if (cli.ShowHelp)
    {
        Console.WriteLine(ServerCli.HelpText);
        return 0;
    }
    var error = ServerCli.Validate(cli);
    if (error is not null)
    {
        Console.Error.WriteLine($"启动拒绝: {error}");
        return 2;
    }

    var config = ServerCli.ToConfig(cli);
    var host = McpBusHost.Build(config);
    await host.StartAsync();
    Console.WriteLine($"McpBus.Server{(cli.Headless ? " (--headless)" : "")} listening on {host.Url}");
    Console.WriteLine($"  dataDir: {host.DataDir}");
    Console.WriteLine($"  token:   {ServerToken.PathFor(host.DataDir)}");
    try
    {
        await Task.Delay(Timeout.Infinite);
    }
    catch (OperationCanceledException) { }
    await host.DisposeAsync();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"启动失败: {ex.Message}");
    return 2;
}
