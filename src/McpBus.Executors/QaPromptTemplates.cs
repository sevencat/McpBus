using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace McpBus.Executors;

/// <summary>QA 提示词模板参数（设计 §7.1/§7.2）；未提供的参数使用缺省值。</summary>
public sealed record QaPromptOptions
{
    public static readonly string[] DefaultTestDirs = ["tests/", "*.Tests/", "test_*.py", "*_test.go"];

    public string FeatureSummary { get; init; } = "";
    public IReadOnlyList<string> ChangedFiles { get; init; } = [];
    public IReadOnlyList<string> TestDirs { get; init; } = DefaultTestDirs;
    public string IssueId { get; init; } = "";
    public string JobId { get; init; } = "";
    public string WorkspacePath { get; init; } = "";
    /// <summary>建议的构建/测试命令；为空时由工作区规则决定。</summary>
    public string QaCommand { get; init; } = "(按工作区规则自动选择)";
    /// <summary>额外可配置占位符 <c>{{key}}</c> → value。</summary>
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
    /// <summary>自定义提示词模板；为空时使用嵌入的 <c>prompts/qa-prompt.md</c>。</summary>
    public string Template { get; init; } = "";
}

/// <summary>
/// QA 系统约束、JSON schema 与提示词模板（设计 §7.1/§7.2）。
/// 随构建产物以 <c>&lt;baseDir&gt;/prompts/</c> 文件发布，同时作为嵌入资源打包，
/// 保证发布目录可直接运行且资源不依赖外部文件存在。
/// </summary>
public static class QaPromptTemplates
{
    public const string DirectoryName = "prompts";
    public const string SystemPromptFile = "qa-system.md";
    public const string ReportSchemaFile = "qa-report.schema.json";
    public const string PromptTemplateFile = "qa-prompt.md";

    private static readonly string[] TemplateFiles = [SystemPromptFile, ReportSchemaFile, PromptTemplateFile];

    public static string SystemPrompt => Read(SystemPromptFile);
    public static string ReportSchema => Read(ReportSchemaFile);
    public static string PromptTemplate => Read(PromptTemplateFile);

    /// <summary>渲染 QA 提示词，替换 <c>{{featureSummary}}</c>、<c>{{changedFiles}}</c>、<c>{{testDirs}}</c> 等占位符。</summary>
    public static string Render(QaPromptOptions? options = null)
    {
        options ??= new QaPromptOptions();
        var template = string.IsNullOrWhiteSpace(options.Template) ? PromptTemplate : options.Template;
        var changed = options.ChangedFiles.Count == 0
            ? "(none)"
            : string.Join("\n", options.ChangedFiles.Select(f => "- " + f));
        var testDirs = options.TestDirs.Count == 0
            ? string.Join(", ", QaPromptOptions.DefaultTestDirs)
            : string.Join(", ", options.TestDirs);

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["featureSummary"] = options.FeatureSummary,
            ["changedFiles"] = changed,
            ["testDirs"] = testDirs,
            ["issueId"] = options.IssueId,
            ["jobId"] = options.JobId,
            ["workspacePath"] = options.WorkspacePath,
            ["qaCommand"] = string.IsNullOrWhiteSpace(options.QaCommand) ? "(按工作区规则自动选择)" : options.QaCommand
        };
        foreach (var (key, value) in options.Parameters)
        {
            if (!string.IsNullOrWhiteSpace(key)) values[key] = value ?? "";
        }

        return Regex.Replace(template, @"\{\{\s*([A-Za-z0-9_.-]+)\s*\}\}", match =>
            values.TryGetValue(match.Groups[1].Value, out var replacement) ? replacement : match.Value);
    }

    /// <summary>把三份模板写入 <c>&lt;baseDir&gt;/prompts/</c>，返回已存在或写入的绝对路径。</summary>
    public static IReadOnlyList<string> EnsureFiles(string baseDir)
    {
        var dir = Path.Combine(Path.GetFullPath(baseDir), DirectoryName);
        Directory.CreateDirectory(dir);
        var paths = new List<string>();
        foreach (var name in TemplateFiles)
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) File.WriteAllText(path, Read(name), new UTF8Encoding(false));
            paths.Add(path);
        }
        return paths;
    }

    /// <summary>解析 <c>qa-system.md</c> 路径（供 <c>--system-prompt-file</c> 使用）。</summary>
    public static string ResolveSystemPromptPath(string? baseDir = null) =>
        ResolvePath(SystemPromptFile, baseDir);

    /// <summary>解析 <c>qa-report.schema.json</c> 路径（供 <c>--json-schema</c> 使用）。</summary>
    public static string ResolveReportSchemaPath(string? baseDir = null) =>
        ResolvePath(ReportSchemaFile, baseDir);

    private static string ResolvePath(string fileName, string? baseDir)
    {
        var dir = Path.GetFullPath(baseDir ?? AppContext.BaseDirectory);
        var path = Path.Combine(dir, DirectoryName, fileName);
        if (File.Exists(path)) return path;
        return EnsureFiles(dir).First(p => Path.GetFileName(p).Equals(fileName, StringComparison.OrdinalIgnoreCase));
    }

    private static string Read(string fileName)
    {
        // 优先使用发布目录里的明文文件，便于现场调整；缺失时回退嵌入资源。
        var file = Path.Combine(AppContext.BaseDirectory, DirectoryName, fileName);
        if (File.Exists(file)) return File.ReadAllText(file);

        var resourceName = $"McpBus.Executors.{DirectoryName}.{fileName}";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"找不到 QA 模板资源 {resourceName}（发布目录 {file} 也不存在）。");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
