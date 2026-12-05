using Sfx.Core;

namespace Sfx.Cli;

/// <summary>What a scripting command exits with.</summary>
public static class ExitCode
{
    public const int Ok = 0;
    public const int ClusterFailed = 1;
    public const int Usage = 2;
    public const int Refused = 3;
    public const int Timeout = 4;
    public const int CannotConnect = 5;
    public const int Interrupted = 130;

    public static int Of(ErrorKind kind) => kind switch
    {
        ErrorKind.Invalid or ErrorKind.Unsupported => Usage,
        ErrorKind.Refused or ErrorKind.Conflict => Refused,
        ErrorKind.Unavailable => Timeout,
        _ => ClusterFailed,
    };
}

/// <summary>Ends a scripting command with <paramref name="message"/> on stderr and <paramref name="exitCode"/>.</summary>
public sealed class CliFailure(string message, int exitCode) : Exception(message), IFinalFailure
{
    public int Code => exitCode;

    /// <summary>Whether it failed because the entity doesn't exist.</summary>
    public bool Missing { get; private init; }

    public static CliFailure Usage(string message) => new(message, ExitCode.Usage);

    public static CliFailure NotFound(string message) => new(message, ExitCode.ClusterFailed) { Missing = true };

    public static CliFailure Refused(string message) => new(message, ExitCode.Refused);
}
