namespace BeadSharp.Core.Agents;

/// <summary>
/// Generates the agent-instructions ("AGENTS.md") text and edits it in place using a
/// marker block, so re-running the command refreshes the managed section without
/// touching hand-written content around it. Rule templates are embedded from
/// <c>docs/agents.md</c> and <c>docs/bds.mdc</c>.
/// </summary>
public static class AgentInstructions
{
    public const string BeginMarker = "<!-- bds-agent-instructions-v1 -->";
    public const string EndMarker = "<!-- end-bds-agent-instructions -->";
    public const string DefaultFileName = "AGENTS.md";

    /// <summary>CodeBuddy rule file (frontmatter + managed block), mirroring .codebuddy/rules/*.mdc.</summary>
    public const string CodeBuddyRecipe = "codebuddy";
    public const string CodeBuddyRulePath = ".codebuddy/rules/bds.mdc";
    public const string CodeBuddyDescription = "BeadSharp (bds) 任务追踪与依赖管理规范";

    private const string AgentsDocResource = "BeadSharp.Core.Docs.agents.md";
    private const string CodeBuddyDocResource = "BeadSharp.Core.Docs.bds.mdc";

    private static readonly Lazy<string> AgentsDoc = new(() => ReadDoc(AgentsDocResource));
    private static readonly Lazy<string> CodeBuddyDoc = new(() => ReadDoc(CodeBuddyDocResource));

    public enum ApplyResult
    {
        Created,
        Updated,
        Unchanged
    }

    /// <summary>Editor recipes: name -> instructions file, relative to the workspace root.</summary>
    public static readonly (string Recipe, string Path, string Description)[] Recipes =
    [
        ("agents", "AGENTS.md", "Generic agent instructions (Codex, Amp, opencode, ...)"),
        ("claude", "CLAUDE.md", "Claude Code project memory"),
        ("gemini", "GEMINI.md", "Gemini CLI project instructions"),
        ("copilot", ".github/copilot-instructions.md", "GitHub Copilot repository instructions"),
        ("cursor", ".cursor/rules/bds.mdc", "Cursor project rule"),
        ("windsurf", ".windsurf/rules/bds.md", "Windsurf project rule"),
        ("aider", "CONVENTIONS.md", "Aider conventions file"),
        (CodeBuddyRecipe, CodeBuddyRulePath, "CodeBuddy project rule (always-on)")
    ];

    /// <summary>True when the recipe is written with a frontmatter header (the .mdc rule format).</summary>
    public static bool IsRuleRecipe(string recipe) =>
        recipe.Equals(CodeBuddyRecipe, StringComparison.OrdinalIgnoreCase);

    public static string? PathForRecipe(string recipe)
    {
        foreach (var entry in Recipes)
        {
            if (entry.Recipe.Equals(recipe, StringComparison.OrdinalIgnoreCase)) return entry.Path;
        }
        return null;
    }

    /// <summary>The embedded <c>docs/agents.md</c> template, wrapped in the managed marker block.</summary>
    public static string Snippet() => AgentsDoc.Value.TrimEnd() + "\n";

    /// <summary>Long form: currently the same embedded <c>docs/agents.md</c> template.</summary>
    public static string Full() => Snippet();

    public static string Body(bool full) => full ? Full() : Snippet();

    /// <summary>
    /// The managed block extracted from the embedded <c>docs/bds.mdc</c> rule file.
    /// </summary>
    public static string CodeBuddyBody(bool full = false)
    {
        var doc = CodeBuddyDoc.Value;
        var begin = doc.IndexOf(BeginMarker, StringComparison.Ordinal);
        if (begin < 0) throw new InvalidOperationException("docs/bds.mdc is missing the bds marker block");
        var end = doc.IndexOf(EndMarker, begin, StringComparison.Ordinal);
        if (end < 0) throw new InvalidOperationException("docs/bds.mdc is missing the end marker");
        return doc[begin..(end + EndMarker.Length)] + "\n";
    }

    /// <summary>
    /// Frontmatter header for a rule file (.mdc), based on the frontmatter in <c>docs/bds.mdc</c>.
    /// <c>updatedAt</c> is stamped at write time.
    /// </summary>
    public static string RuleFrontMatter(string description)
    {
        var doc = CodeBuddyDoc.Value;
        var begin = doc.IndexOf(BeginMarker, StringComparison.Ordinal);
        var head = begin > 0 ? doc[..begin] : "";
        if (string.IsNullOrWhiteSpace(head) || !head.TrimStart().StartsWith("---", StringComparison.Ordinal))
        {
            return $"""
---
description: {description}
alwaysApply: true
enabled: true
updatedAt: {DateTimeOffset.Now:yyyy-MM-dd'T'HH:mm:ss.fffzzz}
provider: 
---

""";
        }

        head = SetFrontMatterDescription(head, description);
        head = RestampFrontMatter(head);
        return EnsureTrailingBlankLine(head);
    }

    private static string ReadDoc(string resourceName)
    {
        using var stream = typeof(AgentInstructions).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"embedded rule template not found: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    public static bool Contains(string path)
    {
        if (!File.Exists(path)) return false;
        var text = File.ReadAllText(path);
        return text.Contains(BeginMarker, StringComparison.Ordinal) &&
               text.Contains(EndMarker, StringComparison.Ordinal);
    }

    /// <summary>Inserts or replaces the managed block, preserving everything outside it.</summary>
    public static ApplyResult Apply(string path, string body)
    {
        var block = body.TrimEnd() + "\n";
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        if (!File.Exists(path))
        {
            File.WriteAllText(path, block);
            return ApplyResult.Created;
        }

        var existing = File.ReadAllText(path);
        var begin = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = existing.IndexOf(EndMarker, StringComparison.Ordinal);

        if (begin >= 0 && end > begin)
        {
            var afterEnd = existing.IndexOf('\n', end);
            var tail = afterEnd >= 0 ? existing[(afterEnd + 1)..] : "";
            var head = existing[..begin];
            var updated = head + block + tail;
            if (string.Equals(updated, existing, StringComparison.Ordinal)) return ApplyResult.Unchanged;
            File.WriteAllText(path, updated);
            return ApplyResult.Updated;
        }

        var separator = existing.Length == 0 ? "" : existing.EndsWith('\n') ? "\n" : "\n\n";
        File.WriteAllText(path, existing + separator + block);
        return ApplyResult.Updated;
    }

    /// <summary>
    /// Writes a rule file (.mdc): YAML frontmatter plus the managed block. The frontmatter is created
    /// once; <c>updatedAt</c> is refreshed only when the block actually changes, so re-runs are no-ops.
    /// </summary>
    public static ApplyResult ApplyRule(string path, string body, string description)
    {
        var block = body.TrimEnd() + "\n";
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        if (!File.Exists(path))
        {
            File.WriteAllText(path, RuleFrontMatter(description) + block);
            return ApplyResult.Created;
        }

        var existing = File.ReadAllText(path);
        var begin = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = existing.IndexOf(EndMarker, StringComparison.Ordinal);

        if (begin >= 0 && end > begin)
        {
            var afterEnd = existing.IndexOf('\n', end);
            var tail = afterEnd >= 0 ? existing[(afterEnd + 1)..] : "";
            var head = existing[..begin];
            if (string.Equals(head + block + tail, existing, StringComparison.Ordinal)) return ApplyResult.Unchanged;

            File.WriteAllText(path, RestampFrontMatter(head) + block + tail);
            return ApplyResult.Updated;
        }

        var prefix = existing.TrimStart().StartsWith("---", StringComparison.Ordinal)
            ? RestampFrontMatter(EnsureTrailingBlankLine(existing))
            : RuleFrontMatter(description);

        File.WriteAllText(path, prefix + block);
        return ApplyResult.Updated;
    }

    /// <summary>Removes the block from a rule file; deletes the file when only frontmatter would remain.</summary>
    public static bool RemoveRule(string path)
    {
        if (!File.Exists(path)) return false;
        var existing = File.ReadAllText(path);
        var begin = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        if (begin < 0) return false;
        var end = existing.IndexOf(EndMarker, StringComparison.Ordinal);
        if (end < begin) return false;

        var afterEnd = existing.IndexOf('\n', end);
        var tail = afterEnd >= 0 ? existing[(afterEnd + 1)..] : "";
        var remaining = existing[..begin] + tail;

        if (string.IsNullOrWhiteSpace(remaining) || IsOnlyFrontMatter(remaining))
        {
            File.Delete(path);
            return true;
        }

        File.WriteAllText(path, remaining.TrimEnd() + "\n");
        return true;
    }

    private static string EnsureTrailingBlankLine(string text) =>
        text.EndsWith("\n\n", StringComparison.Ordinal) ? text
        : text.EndsWith('\n') ? text + "\n"
        : text + "\n\n";

    /// <summary>Rewrites the <c>description:</c> line inside the frontmatter block, leaving other keys alone.</summary>
    private static string SetFrontMatterDescription(string head, string description)
    {
        if (string.IsNullOrWhiteSpace(description)) return head;
        var lines = head.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || !lines[0].TrimStart().StartsWith("---", StringComparison.Ordinal)) return head;

        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("---", StringComparison.Ordinal)) break;
            if (lines[i].StartsWith("description:", StringComparison.Ordinal))
            {
                lines[i] = $"description: {description}";
                break;
            }
        }
        return string.Join("\n", lines);
    }

    /// <summary>Rewrites the <c>updatedAt:</c> line inside the frontmatter block, leaving other keys alone.</summary>
    private static string RestampFrontMatter(string head)
    {
        var lines = head.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || !lines[0].TrimStart().StartsWith("---", StringComparison.Ordinal)) return head;

        var stamp = $"updatedAt: {DateTimeOffset.Now:yyyy-MM-dd'T'HH:mm:ss.fffzzz}";
        var replaced = false;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("---", StringComparison.Ordinal)) break;
            if (lines[i].StartsWith("updatedAt:", StringComparison.Ordinal))
            {
                lines[i] = stamp;
                replaced = true;
                break;
            }
        }

        if (!replaced) return head;
        return string.Join("\n", lines);
    }

    /// <summary>True when the content is just a YAML frontmatter block and nothing else.</summary>
    public static bool IsOnlyFrontMatter(string text)
    {
        var normalized = text.Replace("\r\n", "\n").Trim();
        if (!normalized.StartsWith("---", StringComparison.Ordinal)) return false;

        var rest = normalized[3..];
        var closing = rest.IndexOf("\n---", StringComparison.Ordinal);
        if (closing < 0) return false;
        return string.IsNullOrWhiteSpace(rest[(closing + 4)..]);
    }

    /// <summary>Removes the managed block. Deletes the file when nothing else is left.</summary>
    public static bool Remove(string path)
    {
        if (!File.Exists(path)) return false;
        var existing = File.ReadAllText(path);
        var begin = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        if (begin < 0) return false;
        var end = existing.IndexOf(EndMarker, StringComparison.Ordinal);
        if (end < begin) return false;

        var afterEnd = existing.IndexOf('\n', end);
        var tail = afterEnd >= 0 ? existing[(afterEnd + 1)..] : "";
        var remaining = (existing[..begin] + tail).TrimEnd() + "\n";

        if (string.IsNullOrWhiteSpace(remaining))
        {
            File.Delete(path);
            return true;
        }

        File.WriteAllText(path, remaining);
        return true;
    }

    /// <summary>Rejects rooted paths and <c>..</c> so a config value cannot escape the workspace.</summary>
    public static string NormalizeRelativePath(string value)
    {
        var trimmed = (value ?? "").Trim().Replace('\\', '/');
        if (trimmed.Length == 0) return DefaultFileName;
        if (Path.IsPathRooted(trimmed)) throw new Support.BeadException("agent instructions file must be relative to the workspace root", 2, "invalid");
        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p == "..")) throw new Support.BeadException("agent instructions file must stay inside the workspace", 2, "invalid");
        return string.Join('/', parts);
    }
}
