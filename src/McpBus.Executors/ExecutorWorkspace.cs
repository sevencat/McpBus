using System.Security.Cryptography;
using System.Text;

namespace McpBus.Executors;

/// <summary>执行器共用的工作区隔离、越界快照与输出 tail 缓冲（设计 §7.2）。</summary>
internal static class ExecutorWorkspace
{
    private static readonly string[] IgnoredDirs =
        [".git", ".bdsharp", "bin", "obj", "node_modules", ".vs", ".idea", ".vscode", "TestResults", "qa_reports"];

    /// <summary>
    /// 按 <see cref="ExecutorRequest.Isolation"/> 准备执行目录：
    /// <c>dir-copy</c> 复制到临时目录；<c>env</c> 直接在工作区执行并记录越界快照。
    /// </summary>
    internal static Session Prepare(ExecutorRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.WorkspacePath) || !Directory.Exists(request.WorkspacePath))
            throw new DirectoryNotFoundException($"工作区不存在: {request.WorkspacePath}");

        var copy = string.Equals(request.Isolation.Mode, ExecutorIsolation.ModeDirCopy, StringComparison.OrdinalIgnoreCase);
        if (copy)
        {
            var copyDir = Path.Combine(Path.GetTempPath(), "mcpbus-executors", Guid.NewGuid().ToString("N"));
            CopyWorkspace(request.WorkspacePath, copyDir);
            return new Session(request.WorkspacePath, copyDir, copyDir, request.AllowedWriteDirs, null);
        }

        var before = Snapshot(request.WorkspacePath, request.AllowedWriteDirs);
        return new Session(request.WorkspacePath, request.WorkspacePath, null, request.AllowedWriteDirs, before);
    }

    internal sealed class Session : IDisposable
    {
        private readonly string _workspace;
        private readonly IReadOnlyList<string> _allowed;
        private readonly Dictionary<string, string>? _before;

        internal Session(string workspace, string workDir, string? copyDir, IReadOnlyList<string> allowed,
            Dictionary<string, string>? before)
        {
            _workspace = workspace;
            WorkDir = workDir;
            CopyDir = copyDir;
            _allowed = allowed;
            _before = before;
        }

        public string WorkDir { get; }
        public string? CopyDir { get; }

        /// <summary>env 模式下比对允许写入目录之外的文件变化；dir-copy 模式恒为 false。</summary>
        public bool DetectViolation()
        {
            if (_before is null) return false;
            return !Same(_before, Snapshot(_workspace, _allowed));
        }

        public void Dispose()
        {
            if (CopyDir is null) return;
            try { Directory.Delete(CopyDir, recursive: true); } catch { }
        }
    }

    private static bool Same(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        if (before.Count != after.Count) return false;
        foreach (var (path, hash) in before)
        {
            if (!after.TryGetValue(path, out var other) || !string.Equals(hash, other, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>对非允许写入目录的文件做轻量哈希快照（相对路径 + 长度 + 内容哈希）。</summary>
    private static Dictionary<string, string> Snapshot(string root, IReadOnlyList<string> allowed)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in EnumerateFiles(root))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (IsAllowed(rel, allowed)) continue;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sha = SHA256.Create();
                result[rel] = $"{new FileInfo(file).Length}:{Convert.ToHexString(sha.ComputeHash(stream))}";
            }
            catch
            {
                // 文件在扫描中被移走/锁定：跳过。
            }
        }
        return result;
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> subDirs;
            IEnumerable<string> files;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
                files = Directory.EnumerateFiles(dir);
            }
            catch
            {
                continue;
            }
            foreach (var sub in subDirs)
            {
                if (IgnoredDirs.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase)) continue;
                stack.Push(sub);
            }
            foreach (var file in files) yield return file;
        }
    }

    private static void CopyWorkspace(string source, string target)
    {
        Directory.CreateDirectory(target);
        var stack = new Stack<string>();
        stack.Push(source);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            var rel = Path.GetRelativePath(source, dir);
            var destDir = rel == "." ? target : Path.Combine(target, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(destDir);
            IEnumerable<string> subDirs;
            IEnumerable<string> files;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
                files = Directory.EnumerateFiles(dir);
            }
            catch
            {
                continue;
            }
            foreach (var sub in subDirs)
            {
                if (IgnoredDirs.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase)) continue;
                stack.Push(sub);
            }
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                try { File.Copy(file, Path.Combine(destDir, name), overwrite: true); } catch { }
            }
        }
    }

    private static bool IsAllowed(string relative, IReadOnlyList<string> rules)
    {
        foreach (var raw in rules)
        {
            var rule = raw.Replace('\\', '/').Trim().TrimStart('/');
            if (rule.Length == 0) continue;
            if (rule.EndsWith('/'))
            {
                var dir = rule.TrimEnd('/');
                if (relative.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase) ||
                    relative.Contains("/" + dir + "/", StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (rule.Contains('*') || rule.Contains('?'))
            {
                var regex = "^" + System.Text.RegularExpressions.Regex.Escape(rule)
                    .Replace("\\*", ".*").Replace("\\?", ".") + "$";
                var segments = relative.Split('/');
                if (System.Text.RegularExpressions.Regex.IsMatch(relative, regex,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                    segments.Any(s => System.Text.RegularExpressions.Regex.IsMatch(s, regex,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase))) return true;
            }
            else if (relative.Equals(rule, StringComparison.OrdinalIgnoreCase) ||
                     relative.Split('/').Any(s => s.Equals(rule, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    /// <summary>保留尾部输出的定长缓冲（线程安全，供 stdout/stderr 异步回调使用）。</summary>
    internal sealed class TailBuffer
    {
        private readonly int _max;
        private readonly StringBuilder _sb = new();
        private readonly object _gate = new();

        public TailBuffer(int max) => _max = max;

        public void Add(string line)
        {
            lock (_gate)
            {
                _sb.Append(line).Append('\n');
                if (_sb.Length > _max) _sb.Remove(0, _sb.Length - _max);
            }
        }

        public override string ToString()
        {
            lock (_gate) return _sb.ToString();
        }
    }
}
