using System.Collections.Concurrent;

namespace McpBus.Shared;

/// <summary>
/// 工作区写锁（设计 §6.3-2 / §7.2-3）：按规范路径的 <c>SemaphoreSlim(1,1)</c>，
/// 同一工作区内的 QA / 关单 / 认领串行执行，不同工作区互不阻塞。
/// 这是进程内闸门；跨进程（多个 Server 实例）由外部部署约束（单实例）。
/// </summary>
public sealed class WorkspaceGate
{
    private sealed class Slot
    {
        public readonly SemaphoreSlim Sem = new(1, 1);
        public bool Held;
        public int Waiting;
    }

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    /// <summary>该工作区当前是否已有持有者或等待者。</summary>
    public bool IsBusy(string workspace)
    {
        var slot = _slots.TryGetValue(McpBusStore.NormalizePath(workspace), out var s) ? s : null;
        if (slot is null) return false;
        lock (slot) return slot.Held || slot.Waiting > 0;
    }

    /// <summary>
    /// 获取工作区写锁；若已有持有者则排队等待（FIFO），超过 <paramref name="timeout"/> 返回 null（超时）。
    /// <paramref name="onQueued"/> 在真正需要排队等待且拿到锁之前回调一次。
    /// </summary>
    public async Task<IDisposable?> AcquireAsync(string workspace, TimeSpan timeout, CancellationToken cancellationToken = default,
        Action? onQueued = null)
    {
        var slot = _slots.GetOrAdd(McpBusStore.NormalizePath(workspace), _ => new Slot());
        bool acquired;
        lock (slot)
        {
            if (!slot.Held)
            {
                // 空闲：直接占有，不进入排队。
                try
                {
                    acquired = slot.Sem.Wait(0);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                if (acquired)
                {
                    slot.Held = true;
                    return new Releaser(slot);
                }
            }
            slot.Waiting++;
        }
        onQueued?.Invoke();
        try
        {
            if (timeout == TimeSpan.Zero)
            {
                acquired = await slot.Sem.WaitAsync(0, cancellationToken).ConfigureAwait(false);
            }
            else if (timeout == Timeout.InfiniteTimeSpan)
            {
                await slot.Sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
            }
            else
            {
                acquired = await slot.Sem.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (slot) slot.Waiting--;
        }

        if (!acquired) return null;
        lock (slot) slot.Held = true;
        return new Releaser(slot);
    }

    /// <summary>尝试立即获取写锁（不排队）；已有持有者时返回 null。用于 QA 运行期间关单/认领的拒入判断。</summary>
    public IDisposable? TryAcquire(string workspace)
    {
        var slot = _slots.GetOrAdd(McpBusStore.NormalizePath(workspace), _ => new Slot());
        lock (slot)
        {
            if (slot.Held) return null;
            if (!slot.Sem.Wait(0)) return null;
            slot.Held = true;
            return new Releaser(slot);
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly Slot _slot;
        private int _disposed;

        public Releaser(Slot slot) => _slot = slot;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (_slot)
            {
                _slot.Held = false;
                _slot.Sem.Release();
            }
        }
    }
}
