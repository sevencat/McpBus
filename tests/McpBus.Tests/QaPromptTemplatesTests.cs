using System.Text.Json;
using McpBus.Executors;
using Xunit;

namespace McpBus.Tests;

/// <summary>M3 QA 提示词与系统约束模板（设计 §7.1/§7.2）：嵌入资源与发布目录可用、schema 合法、
/// 模板渲染包含约束与 featureSummary / changedFiles / testDirs、参数可配置。</summary>
public sealed class QaPromptTemplatesTests : IDisposable
{
    private readonly TestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    [Fact]
    public void Templates_are_available_as_embedded_resources_and_output_files()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, QaPromptTemplates.DirectoryName);
        foreach (var file in new[]
                 {
                     QaPromptTemplates.SystemPromptFile,
                     QaPromptTemplates.ReportSchemaFile,
                     QaPromptTemplates.PromptTemplateFile
                 })
        {
            Assert.True(File.Exists(Path.Combine(dir, file)), $"发布目录缺少 prompts/{file}");
        }

        Assert.False(string.IsNullOrWhiteSpace(QaPromptTemplates.SystemPrompt));
        Assert.False(string.IsNullOrWhiteSpace(QaPromptTemplates.ReportSchema));
        Assert.False(string.IsNullOrWhiteSpace(QaPromptTemplates.PromptTemplate));

        // McpBus.Server 可执行文件目录同样必须带 prompts/（发布目录可直接运行）。
        var serverDir = Path.GetDirectoryName(typeof(McpBus.Server.McpBusHost).Assembly.Location)!;
        foreach (var file in new[]
                 {
                     QaPromptTemplates.SystemPromptFile,
                     QaPromptTemplates.ReportSchemaFile,
                     QaPromptTemplates.PromptTemplateFile
                 })
        {
            Assert.True(File.Exists(Path.Combine(serverDir, QaPromptTemplates.DirectoryName, file)),
                $"Server 构建产物缺少 prompts/{file}");
        }
    }

    [Fact]
    public void System_prompt_contains_qa_boundary_constraints()
    {
        var system = QaPromptTemplates.SystemPrompt;

        Assert.Contains("严禁修改任何业务代码", system);
        Assert.Contains("testDirs", system);
        Assert.Contains("qa-report.schema.json", system);
        Assert.Contains("violationDetected", system);
        Assert.Contains("git commit", system);
        Assert.Contains(".bdsharp/", system);
        Assert.Contains(".beads/", system);
    }

    [Fact]
    public void Report_schema_is_valid_json_with_required_fields()
    {
        using var doc = JsonDocument.Parse(QaPromptTemplates.ReportSchema);
        var root = doc.RootElement;

        Assert.Equal("object", root.GetProperty("type").GetString());
        var required = root.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("status", required);
        Assert.Contains("verdict", required);
        Assert.Contains("summary", required);
        Assert.Contains("addedTests", required);
        Assert.Contains("commands", required);
        Assert.Contains("violationDetected", required);

        var statuses = root.GetProperty("properties").GetProperty("status").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["passed", "failed", "error"], statuses);
    }

    [Fact]
    public void Render_substitutes_featureSummary_changedFiles_testDirs_and_extras()
    {
        var prompt = QaPromptTemplates.Render(new QaPromptOptions
        {
            FeatureSummary = "新增 ClineRunner 与隔离目录策略",
            ChangedFiles = ["src/McpBus.Executors/ClineRunner.cs", "src/McpBus.Executors/ExecutorWorkspace.cs"],
            TestDirs = ["tests/", "*.Tests/"],
            IssueId = "mcpbus-919ddd.3",
            JobId = "job-42",
            WorkspacePath = "F:/github/McpBus",
            Parameters = new Dictionary<string, string> { ["qaCommand"] = "dotnet test" }
        });

        Assert.Contains("新增 ClineRunner 与隔离目录策略", prompt);
        Assert.Contains("- src/McpBus.Executors/ClineRunner.cs", prompt);
        Assert.Contains("- src/McpBus.Executors/ExecutorWorkspace.cs", prompt);
        Assert.Contains("tests/, *.Tests/", prompt);
        Assert.Contains("mcpbus-919ddd.3", prompt);
        Assert.Contains("job-42", prompt);
        Assert.Contains("F:/github/McpBus", prompt);
        Assert.Contains("dotnet test", prompt);
        Assert.Contains("只能读源码", prompt);
        Assert.Contains("只能在允许测试目录新建/修改", prompt);
        Assert.Contains("qa-report.schema.json", prompt);
        Assert.DoesNotContain("{{", prompt);
    }

    [Fact]
    public void Render_uses_default_test_dirs_and_supports_custom_template()
    {
        var defaultPrompt = QaPromptTemplates.Render(new QaPromptOptions { FeatureSummary = "summary-only" });
        Assert.Contains("summary-only", defaultPrompt);
        Assert.Contains("tests/, *.Tests/, test_*.py, *_test.go", defaultPrompt);
        Assert.Contains("(none)", defaultPrompt);

        var custom = QaPromptTemplates.Render(new QaPromptOptions
        {
            FeatureSummary = "自定义摘要",
            TestDirs = ["custom-tests/"],
            Template = "FEATURE={{featureSummary}}; DIRS={{testDirs}}; UNKNOWN={{notConfigured}}"
        });
        Assert.Equal("FEATURE=自定义摘要; DIRS=custom-tests/; UNKNOWN={{notConfigured}}", custom);
    }

    [Fact]
    public void EnsureFiles_and_ResolvePaths_work_for_published_directory()
    {
        var baseDir = Path.Combine(_ws.DataDir, "publish");
        var paths = QaPromptTemplates.EnsureFiles(baseDir);

        Assert.Equal(3, paths.Count);
        Assert.Equal(QaPromptTemplates.SystemPrompt, File.ReadAllText(Path.Combine(baseDir, "prompts", QaPromptTemplates.SystemPromptFile)));
        Assert.Equal(QaPromptTemplates.ReportSchema, File.ReadAllText(Path.Combine(baseDir, "prompts", QaPromptTemplates.ReportSchemaFile)));
        Assert.Equal(QaPromptTemplates.PromptTemplate, File.ReadAllText(Path.Combine(baseDir, "prompts", QaPromptTemplates.PromptTemplateFile)));

        var systemPath = QaPromptTemplates.ResolveSystemPromptPath(baseDir);
        var schemaPath = QaPromptTemplates.ResolveReportSchemaPath(baseDir);
        Assert.True(File.Exists(systemPath));
        Assert.True(File.Exists(schemaPath));
        Assert.EndsWith(Path.Combine("prompts", QaPromptTemplates.SystemPromptFile), systemPath);
        Assert.EndsWith(Path.Combine("prompts", QaPromptTemplates.ReportSchemaFile), schemaPath);
    }
}
