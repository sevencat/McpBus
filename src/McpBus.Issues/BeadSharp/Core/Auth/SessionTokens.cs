using System.Security.Cryptography;
using System.Text;

namespace BeadSharp.Core.Auth;

/// <summary>
/// Stateless browser session for the built-in web UI: a cookie value shaped
/// <c>base64url(user|expiryUnixSeconds).base64url(hmac-sha256)</c>, signed with a
/// per-process key. Restarting the server invalidates every session, which is the
/// behaviour we want for a single-writer admin page; no server-side session store.
/// </summary>
public sealed class SessionTokens
{
    /// <summary>Cookie name used by the web UI.</summary>
    public const string CookieName = "bds_session";

    private readonly byte[] _key;

    public SessionTokens(byte[]? key = null) => _key = key ?? RandomNumberGenerator.GetBytes(32);

    /// <summary>How long a freshly issued token stays valid.</summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromHours(12);

    public string Issue(string user, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(user)) throw new ArgumentException("user is required", nameof(user));

        var expires = now.ToUnixTimeSeconds() + (long)Lifetime.TotalSeconds;
        var payload = Encoding.UTF8.GetBytes($"{user.Trim()}|{expires}");
        return $"{Base64Url(payload)}.{Base64Url(Sign(payload))}";
    }

    /// <summary>Validates a cookie value; returns the user name it was issued to.</summary>
    public bool TryValidate(string? token, DateTimeOffset now, out string user)
    {
        user = "";
        if (string.IsNullOrWhiteSpace(token)) return false;

        var dot = token.IndexOf('.');
        if (dot <= 0 || dot == token.Length - 1) return false;

        byte[] payload;
        byte[] signature;
        try
        {
            payload = FromBase64Url(token[..dot]);
            signature = FromBase64Url(token[(dot + 1)..]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!CryptographicOperations.FixedTimeEquals(signature, Sign(payload))) return false;

        var text = Encoding.UTF8.GetString(payload);
        var separator = text.LastIndexOf('|');
        if (separator <= 0) return false;

        var name = text[..separator];
        if (name.Length == 0) return false;
        if (!long.TryParse(text[(separator + 1)..], out var expires)) return false;
        if (expires <= now.ToUnixTimeSeconds()) return false;

        user = name;
        return true;
    }

    private byte[] Sign(byte[] payload) => HMACSHA256.HashData(_key, payload);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        padded = (padded.Length % 4) switch
        {
            2 => padded + "==",
            3 => padded + "=",
            0 => padded,
            _ => throw new FormatException("invalid base64url length")
        };
        return Convert.FromBase64String(padded);
    }
}
