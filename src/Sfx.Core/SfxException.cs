namespace Sfx.Core;

/// <summary>Why sfx won't or can't do what was asked; each front end turns it into its own answer.</summary>
public enum ErrorKind
{
    /// <summary>The input is wrong.</summary>
    Invalid,
    NotFound,

    /// <summary>Not allowed here: a read-only context, power actions locked, or a request sfx didn't offer.</summary>
    Refused,

    /// <summary>The cluster's state is in the way, e.g. a version that isn't provisioned.</summary>
    Conflict,

    /// <summary>No answer in time, or sfx stopped waiting for one.</summary>
    Unavailable,
    Unsupported,

    /// <summary>sfx itself failed, e.g. couldn't save what it received.</summary>
    Failed,
}

/// <summary>A front end's own verdict, e.g. the CLI's usage errors: asking the cluster again won't change it.</summary>
public interface IFinalFailure;

/// <summary>sfx won't or can't do what was asked; the message says why, in words meant for the user.</summary>
public sealed class SfxException(ErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public ErrorKind Kind => kind;

    public static SfxException Invalid(string message, Exception? inner = null) => new(ErrorKind.Invalid, message, inner);

    public static SfxException NotFound(string message, Exception? inner = null) => new(ErrorKind.NotFound, message, inner);

    public static SfxException Refused(string message) => new(ErrorKind.Refused, message);

    public static SfxException Conflict(string message, Exception? inner = null) => new(ErrorKind.Conflict, message, inner);

    public static SfxException Unavailable(string message) => new(ErrorKind.Unavailable, message);

    public static SfxException Unsupported(string message) => new(ErrorKind.Unsupported, message);

    public static SfxException Failed(string message) => new(ErrorKind.Failed, message);
}
