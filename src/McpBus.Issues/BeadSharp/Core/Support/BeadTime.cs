using System.Globalization;

namespace BeadSharp.Core.Support;

/// <summary>Time formatting/parsing shared by CLI, store and server (RFC3339, UTC).</summary>
public static class BeadTime
{
    public const string FormatString = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static DateTimeOffset Now => DateTimeOffset.UtcNow;

    public static string Format(DateTimeOffset t) => t.ToUniversalTime().ToString(FormatString, CultureInfo.InvariantCulture);

    public static string NowString() => Format(Now);

    public static bool TryParse(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }

    /// <summary>
    /// Resolves a user supplied date expression: <c>2026-01-15</c>, <c>+6h</c>, <c>+2w</c>,
    /// <c>tomorrow</c>, <c>next monday</c>, RFC3339, etc.
    /// </summary>
    public static DateTimeOffset ParseExpression(string expression, DateTimeOffset? now = null)
    {
        var text = (expression ?? "").Trim();
        if (text.Length == 0) throw new BeadException("empty date expression");

        var reference = now ?? Now;

        if (text.StartsWith('+') || (text.Length > 2 && text[0] == '-' && char.IsDigit(text[1]) && char.IsLetter(text[^1])))
        {
            var body = text[1..];
            var unit = char.ToLowerInvariant(body[^1]);
            if (double.TryParse(body[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount))
            {
                var sign = text[0] == '-' ? -1 : 1;
                var span = unit switch
                {
                    'm' => TimeSpan.FromMinutes(amount),
                    'h' => TimeSpan.FromHours(amount),
                    'd' => TimeSpan.FromDays(amount),
                    'w' => TimeSpan.FromDays(amount * 7),
                    _ => TimeSpan.Zero
                };
                if (span != TimeSpan.Zero) return reference.Add(sign * span);
            }
        }

        var lower = text.ToLowerInvariant();
        if (lower is "today" or "now") return reference;
        if (lower == "tomorrow") return reference.AddDays(1).Date.AddHours(23).AddMinutes(59);
        if (lower == "yesterday") return reference.AddDays(-1);

        if (lower.StartsWith("next ", StringComparison.Ordinal) &&
            Enum.TryParse<DayOfWeek>(Capitalize(lower[5..]), true, out var dow))
        {
            var delta = ((int)dow - (int)reference.DayOfWeek + 7) % 7;
            if (delta == 0) delta = 7;
            return reference.AddDays(delta).Date.AddHours(9);
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var absolute))
        {
            // A bare calendar date is stored at UTC midnight so the visible date never shifts by timezone.
            if (text.Length == 10) return new DateTimeOffset(absolute.Year, absolute.Month, absolute.Day, 0, 0, 0, TimeSpan.Zero);
            return absolute;
        }

        throw new BeadException($"invalid date expression: {expression}");
    }

    public static string? NormalizeDateOrNull(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return null;
        var raw = expression.Trim();
        if (raw is "none" or "null" or "-") return null;
        return Format(ParseExpression(raw));
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
