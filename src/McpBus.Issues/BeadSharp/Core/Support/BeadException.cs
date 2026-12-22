namespace BeadSharp.Core.Support;

/// <summary>A user-facing failure: message goes to stderr verbatim, no stack trace.</summary>
public class BeadException : Exception
{
    public BeadException(string message, int exitCode = 1, string code = "error") : base(message)
    {
        ExitCode = exitCode;
        Code = code;
    }

    public int ExitCode { get; }

    public string Code { get; }
}

public static class BeadVersion
{
    public const string SemVer = "0.1.0";

    public const string Display = SemVer;

    /// <summary>bd CLI generation this build aims to be compatible with.</summary>
    public const string BdCompat = "1.3";
}
