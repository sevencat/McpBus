using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpBus.Shared;

/// <summary><c>&lt;DataDir&gt;/server.lock</c> 中的实例信息。</summary>
public sealed record ServerLockInfo(
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt);

/// <summary>
/// 按 DataDir 的进程间单例锁（设计 §4.2 / §8.6 / §10.1）：
/// 同一个数据目录只允许一个 McpBus.Server（含 Desktop 内置宿主）运行；
/// 冲突时给出明确的 <c>--attach &lt;url&gt;</c> 提示；锁记录的 PID 已退出时自动清理陈旧锁。
/// </summary>
public sealed class ServerLock : IDisposable
{
    private readonly FileStream _stream;
    private readonly string _path;

    private ServerLock(FileStream stream, string path)
    {
        _stream = stream;
        _path = path;
    }

    public static string LockPath(string dataDir) => Path.Combine(dataDir, "server.lock");

    public static ServerLockInfo? Read(string dataDir)
    {
        var path = LockPath(dataDir);
        if (!File.Exists(path)) return null;
        try
        {
            // 持锁者使用 FileShare.None，读取时允许共享读以拿到占用者的 url 提示。
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            return JsonSerializer.Deserialize<ServerLockInfo>(reader.ReadToEnd());
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>尝试获取锁；失败返回 null 并在 <paramref name="error"/> 中给出 --attach 提示。</summary>
    public static ServerLock? TryAcquire(string dataDir, string url, out string? error)
    {
        error = null;
        Directory.CreateDirectory(dataDir);
        var path = LockPath(dataDir);
        var pid = Environment.ProcessId;
        var info = new ServerLockInfo(pid, url, DateTimeOffset.UtcNow);
        var json = JsonSerializer.Serialize(info) + "\n";
        var bytes = Encoding.UTF8.GetBytes(json);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            FileStream? stream = null;
            try
            {
                // 允许其他进程只读获取占用者 URL（--attach 提示），但排斥第二个写者。
                stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                stream.SetLength(0);
                stream.Write(bytes);
                stream.Flush();
                return new ServerLock(stream, path);
            }
            catch (IOException)
            {
                stream?.Dispose();
                var existing = Read(dataDir);
                if (existing is not null && existing.Pid > 0 && !IsAlive(existing.Pid))
                {
                    try { File.Delete(path); }
                    catch (IOException) { }
                    continue;
                }

                var target = existing?.Url ?? url;
                error = $"数据目录 {Path.GetFullPath(dataDir)} 已被另一个 McpBus.Server 占用" +
                        (existing is not null ? $"（pid={existing.Pid}, url={existing.Url}）" : "") +
                        $"。请使用 --attach {target} 连接已有实例，或关闭已有进程后再启动。";
                return null;
            }
        }

        error = $"无法获取 server.lock（{path}），请使用 --attach {url} 连接已有实例。";
        return null;
    }

    public void Dispose()
    {
        var isMine = true;
        try
        {
            _stream.Position = 0;
            using var reader = new StreamReader(_stream, Encoding.UTF8, leaveOpen: true);
            var mine = JsonSerializer.Deserialize<ServerLockInfo>(reader.ReadToEnd());
            isMine = mine is null || mine.Pid == Environment.ProcessId;
        }
        catch (Exception) { }
        try { _stream.Dispose(); } catch (Exception) { }
        if (isMine)
        {
            try { File.Delete(_path); } catch (IOException) { }
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
