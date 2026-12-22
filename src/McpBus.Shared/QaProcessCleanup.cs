using System.Diagnostics;

namespace McpBus.Shared;

/// <summary>
/// Server 重启时清理上次残留的 QA 执行器（设计 §6.4）：
/// <c>ShellQaRunner</c> 启动子进程时注入 <c>MCPBUS_JOB=&lt;jobId&gt;</c> 并把 PID 记入 <c>qa_jobs.pid</c>；
/// 本类按未完成的 qa_jobs 逐条 Kill 整棵进程树，并把作业标为 <c>error</c>（<c>[QA_ORPHAN_KILLED]</c>），
/// 随后 <see cref="McpBusStore.InterruptRunningOnStartup"/> 把对应 Run 置 <c>INTERRUPTED</c>。
/// </summary>
public static class QaProcessCleanup
{
    /// <summary>清理残留执行器，返回成功结束的进程树数量。</summary>
    public static int KillOrphans(McpBusStore store)
    {
        var killed = 0;
        foreach (var job in store.UnfinishedQaJobs())
        {
            var killedThis = false;
            if (job.Pid > 0 && TryKillTree(job.Pid)) killedThis = true;
            if (OperatingSystem.IsLinux())
            {
                killedThis |= KillByEnvOnLinux(job.JobId);
            }
            if (killedThis)
            {
                killed++;
                store.FinishQaJob(job.Id, "error", $"[QA_ORPHAN_KILLED] job={job.JobId} pid={job.Pid} 已在 Server 重启时清理残留进程树。");
            }
        }
        store.ClearQaJobPids();
        return killed;
    }

    /// <summary>按 PID 杀整棵进程树；进程不存在或已退出返回 false。</summary>
    public static bool TryKillTree(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            p.Kill(entireProcessTree: true);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Linux 下按 /proc/*/environ 中的 <c>MCPBUS_JOB=&lt;jobId&gt;</c> 兜底清理未记入数据库的子进程。</summary>
    private static bool KillByEnvOnLinux(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !Directory.Exists("/proc")) return false;
        var needle = $"MCPBUS_JOB={jobId}\0";
        var killed = false;
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid) || pid == Environment.ProcessId) continue;
            try
            {
                var env = File.ReadAllText(Path.Combine(dir, "environ"));
                if (env.Contains(needle, StringComparison.Ordinal)) killed |= TryKillTree(pid);
            }
            catch
            {
                // 进程退出或权限不足：忽略。
            }
        }
        return killed;
    }
}
