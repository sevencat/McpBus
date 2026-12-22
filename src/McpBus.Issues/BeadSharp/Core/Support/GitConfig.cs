namespace BeadSharp.Core.Support;

/// <summary>
/// Reads <c>user.name</c> straight out of git's config files.
///
/// Shelling out to <c>git config user.name</c> starts a process, which costs on the order of 100ms
/// on Windows — paid by every <c>bds</c> command that needs an actor, no matter how many issues the
/// workspace holds. The same value sits in plain text in <c>.git/config</c>, so read that instead.
/// </summary>
public static class GitConfig
{
    /// <summary>
    /// Returns <c>user.name</c> for the repository containing <paramref name="startDirectory"/>, or
    /// the global one when that directory is not a repository. Null when git has no name configured.
    /// </summary>
    public static string? TryGetUserName(string? startDirectory = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in ConfigFiles(startDirectory))
        {
            if (!seen.Add(file)) continue;
            var name = ReadUserName(file);
            if (name is not null) return name;
        }
        return null;
    }

    /// <summary>Repository config first, then the two places git keeps the global one.</summary>
    private static IEnumerable<string> ConfigFiles(string? startDirectory)
    {
        var current = Path.GetFullPath(startDirectory ?? Directory.GetCurrentDirectory());
        for (var depth = 0; depth < 64; depth++)
        {
            var dotGit = Path.Combine(current, ".git");
            if (Directory.Exists(dotGit))
            {
                yield return Path.Combine(dotGit, "config");
                break;
            }
            if (File.Exists(dotGit))
            {
                // Worktree or submodule: `.git` is a file holding the real directory.
                var target = ReadGitDir(dotGit);
                if (target is not null) yield return Path.Combine(target, "config");
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) break;
            current = parent;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            yield return Path.Combine(home, ".gitconfig");
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(xdg)) xdg = Path.Combine(home, ".config");
            yield return Path.Combine(xdg, "git", "config");
        }
    }

    /// <summary>Resolves the <c>gitdir: &lt;path&gt;</c> indirection used by worktrees and submodules.</summary>
    private static string? ReadGitDir(string dotGitFile)
    {
        try
        {
            foreach (var line in File.ReadLines(dotGitFile))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) continue;
                var value = trimmed["gitdir:".Length..].Trim();
                if (value.Length == 0) return null;
                return Path.GetFullPath(Path.IsPathRooted(value)
                    ? value
                    : Path.Combine(Path.GetDirectoryName(dotGitFile)!, value));
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return null;
    }

    /// <summary>Walks the config as INI and returns the first <c>name</c> in a plain <c>[user]</c> section.</summary>
    private static string? ReadUserName(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var inUserSection = false;
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is '#' or ';') continue;

                if (line[0] == '[')
                {
                    var section = line.TrimStart('[').TrimEnd(']').Trim();
                    // `[user "sub"]` is a subsection and does not carry user.name.
                    inUserSection = !section.Contains('"') && section.Equals("user", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inUserSection) continue;
                var separator = line.IndexOf('=');
                if (separator <= 0) continue;
                if (!line[..separator].Trim().Equals("name", StringComparison.OrdinalIgnoreCase)) continue;

                var value = line[(separator + 1)..].Trim().Trim('"').Trim();
                if (value.Length > 0) return value;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return null;
    }
}
