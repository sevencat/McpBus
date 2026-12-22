using McpBus.Executors;

namespace McpBus.Tests;

/// <summary>M2/M3 复用的执行器占位：返回可配置结果并记录调用（不启动进程）。</summary>
internal sealed class FakeExecutor : IAgentExecutor
{
    private readonly Func<ExecutorRequest, ExecutorResult> _result;

    public FakeExecutor(Func<ExecutorRequest, ExecutorResult>? result = null)
    {
        _result = result ?? (_ => new ExecutorResult { ExitCode = 0, StdoutTail = "fake ok" });
    }

    public string Name => "fake";
    public int Calls { get; private set; }
    public ExecutorRequest? LastRequest { get; private set; }

    public Task<ExecutorResult> RunAsync(ExecutorRequest request, CancellationToken cancellationToken = default)
    {
        Calls++;
        LastRequest = request;
        return Task.FromResult(_result(request));
    }
}
