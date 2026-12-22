using System.Globalization;
using System.Security.Cryptography;

namespace BeadSharp.Core.Support;

public static class BeadsIds
{
    public static bool IsValidPrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return false;
        if (!char.IsLetterOrDigit(prefix[0])) return false;
        foreach (var c in prefix)
        {
            if (!(char.IsLetterOrDigit(c) || c == '-' || c == '_')) return false;
        }
        return true;
    }

    public static string SanitizePrefix(string raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        var chars = text.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray();
        var prefix = new string(chars).Trim('-');
        return prefix.Length == 0 ? "bdsharp" : prefix;
    }

    /// <summary>Project names keep <c>_</c> and <c>.</c> so directory names map through unchanged.</summary>
    public static string SanitizeProject(string raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        var chars = text.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray();
        var name = new string(chars).Trim('-', '.');
        return name.Length == 0 ? "default" : name;
    }

    /// <summary>Six lowercase hex characters, like bd's short ids.</summary>
    public static string ShortSuffix() => RandomNumberGenerator.GetHexString(6, lowercase: true);

    public static string NewTopLevel(string prefix, Func<string, bool> exists)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var id = $"{prefix}-{ShortSuffix()}";
            if (!exists(id)) return id;
        }
        throw new BeadException("could not allocate a unique issue id");
    }

    public static string NewChild(string parentId, int ordinal) =>
        $"{parentId}.{ordinal.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>True for hierarchical child ids such as <c>bd-a3f8e9.2</c>.</summary>
    public static bool IsChildId(string id) => id.Contains('.', StringComparison.Ordinal);

    public static string ParentOf(string id)
    {
        var dot = id.LastIndexOf('.');
        return dot <= 0 ? id : id[..dot];
    }

    public static string ShortCommentId() => "c" + RandomNumberGenerator.GetHexString(8, lowercase: true);

    public static bool LooksLikeId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value.Contains(' ')) return false;
        return value.Contains('-') || value.Contains('.');
    }
}
