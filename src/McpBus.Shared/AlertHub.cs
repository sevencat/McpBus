using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace McpBus.Shared;

/// <summary>告警事件（如 QA_UNAVAILABLE / BLOCKED），通过 SSE <c>/api/events</c> 推给 UI。</summary>
public sealed record AlertEvent(long Seq, string Kind, string Ts, JsonNode Payload);

/// <summary>
/// 进程内告警广播：SSE 订阅者各持一个无界通道，<see cref="Publish"/> 时扇出；
/// 同时保留最近 N 条供新订阅者/测试查询。
/// </summary>
public sealed class AlertHub : IDisposable
{
    private readonly ConcurrentDictionary<Guid, Channel<AlertEvent>> _subscribers = new();
    private readonly LinkedList<AlertEvent> _recent = new();
    private readonly object _sync = new();
    private long _seq;
    private bool _disposed;

    public void Publish(string kind, object payload)
    {
        JsonNode node;
        try
        {
            node = JsonNode.Parse(McpProtocol.Serialize(payload)) ?? new JsonObject();
        }
        catch
        {
            node = new JsonObject();
        }
        var evt = new AlertEvent(Interlocked.Increment(ref _seq), kind, DateTimeOffset.UtcNow.ToString("O"), node);
        lock (_sync)
        {
            _recent.AddLast(evt);
            while (_recent.Count > 200) _recent.RemoveFirst();
        }
        foreach (var ch in _subscribers.Values) ch.Writer.TryWrite(evt);
    }

    /// <summary>最近的告警事件（按发布时间升序）。</summary>
    public IReadOnlyList<AlertEvent> Recent(int max = 50)
    {
        lock (_sync)
        {
            return _recent.TakeLast(max).ToList();
        }
    }

    /// <summary>订阅告警流；释放返回值即退订。</summary>
    public IDisposable Subscribe(out ChannelReader<AlertEvent> reader)
    {
        var ch = Channel.CreateUnbounded<AlertEvent>();
        var id = Guid.NewGuid();
        lock (_sync)
        {
            if (_disposed)
            {
                ch.Writer.TryComplete();
                reader = ch.Reader;
                return new Noop();
            }
            _subscribers[id] = ch;
        }
        reader = ch.Reader;
        return new Subscription(this, id, ch);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        foreach (var ch in _subscribers.Values) ch.Writer.TryComplete();
        _subscribers.Clear();
    }

    private sealed class Subscription : IDisposable
    {
        private readonly AlertHub _hub;
        private readonly Guid _id;
        private readonly Channel<AlertEvent> _channel;

        public Subscription(AlertHub hub, Guid id, Channel<AlertEvent> channel)
        {
            _hub = hub;
            _id = id;
            _channel = channel;
        }

        public void Dispose()
        {
            if (_hub._subscribers.TryRemove(_id, out _)) _channel.Writer.TryComplete();
        }
    }

    private sealed class Noop : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
