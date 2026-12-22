using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace McpBus.Shared;

/// <summary>代码改动检测设置（设计 §6.3-4、§7.2-6、§11），落在 <c>settings</c> 表。</summary>
public sealed class GateSettings
{
    public const string UseFileFingerprintKey = "gate.useFileFingerprint";
    public const string FingerprintModeKey = "gate.fingerprintMode";
    public const string TestDirsKey = "gate.testDirs";
    public const string MaxRetriesKey = "gate.maxRetries";
    public const string ConsecutiveErrorLimitKey = "gate.consecutiveErrorLimit";
    public const string QaQueueTimeoutSecondsKey = "gate.qaQueueTimeoutSeconds";
    public const string QaQueueTimeoutOverridesKey = "gate.qaQueueTimeoutOverrides";

    public static readonly string[] DefaultTestDirs = ["tests/", "*.Tests/", "test_*.py", "*_test.go", "*.Tests.csproj", "*.Test.csproj"];

    /// <summary>文件比对开关（默认开启）。</summary>
    public bool UseFileFingerprint { get; set; } = true;

    /// <summary><c>full</c>（默认，遍历文件清单）或 <c>git</c>（git status/diff，非 git 仓库回退 full）。</summary>
    public string FingerprintMode { get; set; } = CodeFingerprint.ModeFull;

    /// <summary>测试目录/文件规则（通配符）；测试目录本身允许 QA 修改。</summary>
    public List<string> TestDirs { get; set; } = DefaultTestDirs.ToList();

    /// <summary>同一 Run 连续 delegate_testing 次数上限（默认 5），超过后 Run 进入 BLOCKED（设计 §6.3-7）。</summary>
    public int MaxRetries { get; set; } = 5;

    /// <summary>连续可重试 QA_ERROR 次数上限（默认 3），达到后 Run 进入 QA_UNAVAILABLE（设计 §6.4）。</summary>
    public int ConsecutiveErrorLimit { get; set; } = 3;

    /// <summary>同工作区 QA 排队超时（秒，默认 300，与 QA 硬上限同 5 分钟）。</summary>
    public int QaQueueTimeoutSeconds { get; set; } = 300;

    /// <summary>按工作区覆盖排队超时（规范路径 → 秒）；未命中用 <see cref="QaQueueTimeoutSeconds"/>。</summary>
    public Dictionary<string, int> QaQueueTimeoutOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static GateSettings Load(McpBusStore store)
    {
        var settings = new GateSettings();
        var use = store.GetSetting(UseFileFingerprintKey);
        if (use is not null) settings.UseFileFingerprint = !bool.TryParse(use, out var b) || b;
        var mode = store.GetSetting(FingerprintModeKey);
        if (!string.IsNullOrWhiteSpace(mode)) settings.FingerprintMode = CodeFingerprint.NormalizeMode(mode);
        var testDirs = store.GetSetting(TestDirsKey);
        if (!string.IsNullOrWhiteSpace(testDirs))
        {
            var list = testDirs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (list.Count > 0) settings.TestDirs = list;
        }
        if (int.TryParse(store.GetSetting(MaxRetriesKey), out var maxRetries) && maxRetries > 0) settings.MaxRetries = maxRetries;
        if (int.TryParse(store.GetSetting(ConsecutiveErrorLimitKey), out var errorLimit) && errorLimit > 0) settings.ConsecutiveErrorLimit = errorLimit;
        if (int.TryParse(store.GetSetting(QaQueueTimeoutSecondsKey), out var queueTimeout) && queueTimeout > 0) settings.QaQueueTimeoutSeconds = queueTimeout;
        var overrides = store.GetSetting(QaQueueTimeoutOverridesKey);
        if (!string.IsNullOrWhiteSpace(overrides))
        {
            foreach (var pair in overrides.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var idx = pair.LastIndexOf('=');
                if (idx <= 0) continue;
                var path = McpBusStore.NormalizePath(pair[..idx]);
                if (int.TryParse(pair[(idx + 1)..].Trim(), out var sec) && sec > 0) settings.QaQueueTimeoutOverrides[path] = sec;
            }
        }
        return settings;
    }

    /// <summary>取某工作区（规范路径）的 QA 排队超时。</summary>
    public int QueueTimeoutSecondsFor(string workspace)
    {
        var full = McpBusStore.NormalizePath(workspace);
        foreach (var (key, value) in QaQueueTimeoutOverrides)
        {
            if (string.Equals(McpBusStore.NormalizePath(key), full, StringComparison.OrdinalIgnoreCase)) return value;
        }
        return QaQueueTimeoutSeconds;
    }

    public GateSettings Clone() => new()
    {
        UseFileFingerprint = UseFileFingerprint, FingerprintMode = FingerprintMode, TestDirs = TestDirs.ToList(),
        MaxRetries = MaxRetries, ConsecutiveErrorLimit = ConsecutiveErrorLimit,
        QaQueueTimeoutSeconds = QaQueueTimeoutSeconds,
        QaQueueTimeoutOverrides = new Dictionary<string, int>(QaQueueTimeoutOverrides, StringComparer.OrdinalIgnoreCase)
    };
}

/// <summary>一次指纹快照。Files 用于比较测试目录外文件是否变化；outsideHash 用于门禁比对。</summary>
public sealed class FingerprintSnapshot
{
    public string Hash { get; set; } = "";
    public string Mode { get; set; } = CodeFingerprint.ModeFull;
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>前后指纹比较结果。Violation=true 时表示测试目录外文件被改（QA 越界，QA_ERROR 且不产生 verdict）。</summary>
public sealed class FingerprintDiff
{
    public bool Violation { get; set; }
    public List<string> Added { get; set; } = new();
    public List<string> Modified { get; set; } = new();
    public List<string> Removed { get; set; } = new();

    public string Describe()
    {
        var parts = new List<string>();
        if (Added.Count > 0) parts.Add($"新增: {string.Join(", ", Added)}");
        if (Modified.Count > 0) parts.Add($"修改: {string.Join(", ", Modified)}");
        if (Removed.Count > 0) parts.Add($"删除: {string.Join(", ", Removed)}");
        return string.Join("；", parts);
    }
}

/// <summary>
/// 代码改动指纹检测（设计 §6.3-4 / §7.2）：
/// 默认 full 模式遍历文件清单（相对路径 + 大小 + mtime 的可选内容哈希），
/// git 模式先尝试 <c>git status --porcelain</c> 定位变更文件再算哈希，非 git 仓库回退 full。
/// 测试目录（TestDirs）本身允许 QA 修改，其余文件变化即视为越界。
/// </summary>
public static class CodeFingerprint
{
    public const string ModeFull = "full";
    public const string ModeGit = "git";

    private static readonly string[] DefaultIgnoredDirs =
        [".git", ".bdsharp", "bin", "obj", "node_modules", ".vs", ".idea", ".vscode", "TestResults", "packages", "qa_reports"];

    public static string NormalizeMode(string? mode) =>
        string.Equals(mode?.Trim(), ModeGit, StringComparison.OrdinalIgnoreCase) ? ModeGit : ModeFull;

    /// <summary>对工作区当前状态拍指纹快照（仅测试目录外、非忽略目录的文件）。</summary>
    public static FingerprintSnapshot TakeSnapshot(string workspace, GateSettings? settings = null)
    {
        settings ??= new GateSettings();
        var root = McpBusStore.NormalizePath(workspace);
        var mode = settings.FingerprintMode == ModeGit && Directory.Exists(Path.Combine(root, ".git")) ? ModeGit : ModeFull;
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var rel in EnumerateFiles(root, settings, mode))
        {
            if (IsTestPath(rel, settings.TestDirs)) continue;
            var full = Path.Combine(root, rel);
            try
            {
                if (!File.Exists(full)) continue;
                var info = new FileInfo(full);
                var hash = ContentHash(full);
                var modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
                files[rel] = $"{info.Length}:{modified}:{hash}";
            }
            catch (IOException)
            {
                // 文件在扫描时被移走/锁住：跳过，后续比较会体现为无此项。
            }
            catch (UnauthorizedAccessException)
            {
                // 无权限的文件不纳入指纹。
            }
        }

        return new FingerprintSnapshot { Hash = HashOf(files), Mode = mode, Files = new Dictionary<string, string>(files, StringComparer.OrdinalIgnoreCase) };
    }

    /// <summary>比较前后快照：新增/修改/删除（测试目录外）→ Violation。</summary>
    public static FingerprintDiff Compare(FingerprintSnapshot before, FingerprintSnapshot after)
    {
        var diff = new FingerprintDiff();
        foreach (var (path, afterHash) in after.Files)
        {
            if (!before.Files.TryGetValue(path, out var beforeHash))
            {
                diff.Added.Add(path);
            }
            else if (!string.Equals(beforeHash, afterHash, StringComparison.Ordinal))
            {
                diff.Modified.Add(path);
            }
        }
        foreach (var path in before.Files.Keys.OrderBy(p => p, StringComparer.Ordinal))
        {
            if (!after.Files.ContainsKey(path)) diff.Removed.Add(path);
        }
        diff.Added.Sort(StringComparer.Ordinal);
        diff.Modified.Sort(StringComparer.Ordinal);
        diff.Violation = diff.Added.Count > 0 || diff.Modified.Count > 0 || diff.Removed.Count > 0;
        return diff;
    }

    /// <summary>相对路径是否命中测试目录/文件规则。</summary>
    public static bool IsTestPath(string relativePath, IReadOnlyList<string>? testDirs)
    {
        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        var rules = testDirs is { Count: > 0 } ? testDirs : GateSettings.DefaultTestDirs;
        foreach (var ruleRaw in rules)
        {
            var rule = ruleRaw.Replace('\\', '/').Trim();
            if (rule.Length == 0) continue;

            // 目录规则（兼容 "/tests/" 与 ".NET" 风格的 "tests"）
            if (rule.StartsWith('/'))
            {
                var seg = rule.Trim('/');
                if (seg.Length == 0) continue;
                if (rel.StartsWith(seg + "/", StringComparison.OrdinalIgnoreCase) || rel.Contains("/" + seg + "/", StringComparison.OrdinalIgnoreCase))
                    return true;
                continue;
            }

            if (rule.EndsWith('/'))
            {
                var seg = rule.TrimEnd('/');
                if (seg.Length == 0) continue;
                if (rel.StartsWith(seg + "/", StringComparison.OrdinalIgnoreCase)) return true;
                // 带通配符的目录规则（如 "*.Tests/"）：匹配任意路径段
                if (seg.Contains('*') || seg.Contains('?'))
                {
                    if (GlobMatch(seg, rel.Split('/')[0]) || rel.Split('/').Any(s => GlobMatch(seg, s))) return true;
                    continue;
                }
                if (!seg.Contains('/') && rel.Contains("/" + seg + "/", StringComparison.OrdinalIgnoreCase)) return true;
                continue;
            }

            if (rule.Contains('/'))
            {
                if (rel.StartsWith(rule + "/", StringComparison.OrdinalIgnoreCase) || rel == rule) return true;
                if (rel.Contains("/" + rule + "/", StringComparison.OrdinalIgnoreCase)) return true;
                continue;
            }

            if (rule.Contains('*') || rule.Contains('?'))
            {
                if (GlobMatch(rule, rel)) return true;
                continue;
            }

            // 无通配符的纯名称：匹配任意路径段（如 "tests" / "xxx.Tests"）或文件名
            var segments = rel.Split('/');
            if (segments.Any(s => string.Equals(s, rule, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    /// <summary>简单通配符匹配：* 跨任意字符，? 单字符（忽略大小写），按 Unix 路径分隔符匹配。</summary>
    private static bool GlobMatch(string pattern, string path)
    {
        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(path, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>枚举工作区文件（相对路径，Unix 分隔符）。full 走全量遍历；git 模式先按 git 变更列表收窄，再补全工作区清单。</summary>
    private static IEnumerable<string> EnumerateFiles(string root, GateSettings settings, string mode)
    {
        if (mode == ModeGit)
        {
            // git 模式：仍需要完整清单做越界比较；用 git ls-files 获取跟踪文件，再补未跟踪/被修改文件。
            var listed = TryGitFiles(root);
            if (listed is not null)
            {
                var result = new HashSet<string>(StringComparer.Ordinal);
                foreach (var rel in listed) result.Add(rel);
                foreach (var rel in EnumerateAllFiles(root)) result.Add(rel);
                return result.OrderBy(p => p, StringComparer.Ordinal);
            }
        }
        return EnumerateAllFiles(root);
    }

    private static IEnumerable<string> EnumerateAllFiles(string root)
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (DefaultIgnoredDirs.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                stack.Push(sub);
            }
            foreach (var file in files)
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                yield return rel;
            }
        }
    }

    /// <summary>git 模式：<c>git status --porcelain</c> 的变更/未跟踪文件列表（非 git 仓库或 git 不可用返回 null → 回退 full）。</summary>
    private static List<string>? TryGitFiles(string root)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("status");
            psi.ArgumentList.Add("--porcelain");
            psi.ArgumentList.Add("--untracked-files=all");
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(15000)) return null;
            if (p.ExitCode != 0) return null;

            var list = new List<string>();
            foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length < 4) continue;
                var path = line[3..].Trim().Trim('"').Replace('\\', '/');
                if (path.Length > 0) list.Add(path);
            }
            return list;
        }
        catch
        {
            return null;
        }
    }

    private static string ContentHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private static string HashOf(SortedDictionary<string, string> files)
    {
        var sb = new StringBuilder();
        foreach (var (path, value) in files) sb.Append(path).Append('=').Append(value).Append('\n');
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}
