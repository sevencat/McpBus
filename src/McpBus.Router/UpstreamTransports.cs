using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpBus.Router;

/// <summary>按上游 type 创建 stdio / http 传输。</summary>
public sealed class DefaultTransportFactory : IUpstreamTransportFactory
{
    public IUpstreamTransport Create(string name, ServerConfigDto resolved, TimeSpan callTimeout)
        => string.Equals(resolved.Type, "http", StringComparison.OrdinalIgnoreCase)
            ? new HttpUpstreamTransport(resolved, callTimeout)
            : new StdioUpstreamTransport(name, resolved, callTimeout);
}

/// <summary>HTTP 上游：JSON-RPC 2.0 over POST（设计 §9.2 / §9.3）。</summary>
public sealed class HttpUpstreamTransport : IUpstreamTransport
{
    private readonly HttpClient _client;
    private readonly string _url;
    private readonly TimeSpan _callTimeout;
    private bool _disposed;

    public HttpUpstreamTransport(ServerConfigDto resolved, TimeSpan callTimeout)
    {
        if (string.IsNullOrWhiteSpace(resolved.Url)) throw new InvalidOperationException("http 上游缺少 url");
        _url = resolved.Url;
        _callTimeout = callTimeout > TimeSpan.Zero ? callTimeout : TimeSpan.FromSeconds(120);
        _client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        foreach (var (key, value) in resolved.Headers) _client.DefaultRequestHeaders.TryAddWithoutValidation(key, value);
    }

    public bool IsAlive => !_disposed;

    public async Task<JsonNode?> SendAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var isNotification = method.StartsWith("notifications/", StringComparison.Ordinal);
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (!isNotification)
        {
            request["id"] = Interlocked.Increment(ref _nextId);
            if (parameters is not null) request["params"] = parameters.DeepClone();
        }
        else if (parameters is not null)
        {
            request["params"] = parameters.DeepClone();
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_callTimeout);
        using var content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync(_url, content, cts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body)) return null;

        var node = JsonNode.Parse(body);
        if (node is not JsonObject obj) throw new InvalidDataException("上游返回非 JSON 对象");
        if (obj.TryGetPropertyValue("error", out var error) && error is not null)
            throw new InvalidOperationException($"上游 JSON-RPC 错误: {error.ToJsonString()}");
        return obj.TryGetPropertyValue("result", out var result) ? result?.DeepClone() : null;
    }

    private int _nextId;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.Dispose();
    }
}

/// <summary>stdio 上游：Process + JSON-RPC 2.0 over stdio，按 id 关联响应（设计 §9.2）。</summary>
public sealed class StdioUpstreamTransport : IUpstreamTransport
{
    private readonly Process _process;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<int, TaskCompletionSource<JsonNode>> _pending = new();
    private readonly TimeSpan _callTimeout;
    private readonly Task _reader;
    private int _nextId;
    private bool _disposed;

    public StdioUpstreamTransport(string name, ServerConfigDto resolved, TimeSpan callTimeout)
    {
        _callTimeout = callTimeout > TimeSpan.Zero ? callTimeout : TimeSpan.FromSeconds(120);
        var psi = new ProcessStartInfo
        {
            FileName = resolved.Command,
            WorkingDirectory = string.IsNullOrWhiteSpace(resolved.Cwd) ? Directory.GetCurrentDirectory() : resolved.Cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in resolved.Args) psi.ArgumentList.Add(arg);
        foreach (var (key, value) in PlaceholderResolver.PrepareProcessEnv(resolved)) psi.Environment[key] = value;

        _process = new Process { StartInfo = psi };
        _process.Start();
        _reader = Task.Run(ReadLoopAsync);
    }

    public bool IsAlive => !_disposed && !_process.HasExited;

    public async Task<JsonNode?> SendAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process.HasExited) throw new InvalidOperationException($"上游进程已退出（exit {_process.ExitCode}）");
        var isNotification = method.StartsWith("notifications/", StringComparison.Ordinal);
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        int id = 0;
        TaskCompletionSource<JsonNode>? tcs = null;
        if (!isNotification)
        {
            id = Interlocked.Increment(ref _nextId);
            request["id"] = id;
            if (parameters is not null) request["params"] = parameters.DeepClone();
            tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pending) _pending[id] = tcs;
        }
        else if (parameters is not null)
        {
            request["params"] = parameters.DeepClone();
        }

        try
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _process.StandardInput.WriteLineAsync(request.ToJsonString()).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            finally { _writeGate.Release(); }

            if (tcs is null) return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_callTimeout);
            return await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"上游调用超时（{_callTimeout.TotalMilliseconds:0}ms）");
        }
        finally
        {
            if (tcs is not null) lock (_pending) _pending.Remove(id);
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_disposed && !_process.HasExited)
            {
                var line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch (JsonException) { continue; }
                if (node is not JsonObject obj) continue;
                if (!obj.TryGetPropertyValue("id", out var idNode) || idNode is null ||
                    !int.TryParse(idNode.ToJsonString(), out var id)) continue;
                TaskCompletionSource<JsonNode>? tcs;
                lock (_pending) _pending.TryGetValue(id, out tcs);
                if (tcs is null) continue;
                if (obj.TryGetPropertyValue("error", out var error) && error is not null)
                    tcs.TrySetException(new InvalidOperationException($"上游 JSON-RPC 错误: {error.ToJsonString()}"));
                else
                    tcs.TrySetResult(obj.TryGetPropertyValue("result", out var result) ? result?.DeepClone() ?? new JsonObject() : new JsonObject());
            }
        }
        catch (Exception ex)
        {
            FailAll(ex);
        }
        finally
        {
            FailAll(new IOException("上游 stdio 进程已结束"));
        }
    }

    private void FailAll(Exception ex)
    {
        lock (_pending)
        {
            foreach (var (_, tcs) in _pending) tcs.TrySetException(ex);
            _pending.Clear();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
        FailAll(new ObjectDisposedException(nameof(StdioUpstreamTransport)));
        try { _process.Dispose(); } catch { }
        try { _reader.Wait(TimeSpan.FromSeconds(1)); } catch { }
    }
}
