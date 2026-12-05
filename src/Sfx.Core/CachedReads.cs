namespace Sfx.Core;

/// <param name="LoadedAt">When the oldest value read was read from the cluster.</param>
/// <param name="Refreshing">Whether any value read is being read again.</param>
public sealed record CacheAge(DateTimeOffset LoadedAt, bool Refreshing);

/// <summary>
/// The cached reads made while answering one request, so the answer can say how old it is. They count in the flow that
/// called <see cref="Begin"/>, not inside a load.
/// </summary>
public sealed class CachedReads
{
    private static readonly AsyncLocal<CachedReads?> Current = new();

    private readonly Lock _lock = new();
    private CacheAge? _age;

    /// <summary>Null while nothing was read from a <see cref="SessionCache"/>.</summary>
    public CacheAge? Age
    {
        get
        {
            lock (_lock)
            {
                return _age;
            }
        }
    }

    /// <summary>Collects the reads made from here on in this flow, e.g. the rest of a request.</summary>
    public static CachedReads Begin() => Current.Value = new();

    /// <summary>Reads from here on in this flow aren't collected.</summary>
    internal static void Stop() => Current.Value = null;

    /// <summary>A read in this flow, if it's collected.</summary>
    internal static void Report(DateTimeOffset loadedAt, bool refreshing) => Current.Value?.Add(loadedAt, refreshing);

    internal void Add(DateTimeOffset loadedAt, bool refreshing)
    {
        lock (_lock)
        {
            _age = _age is null ? new(loadedAt, refreshing) : new(Min(_age.LoadedAt, loadedAt), _age.Refreshing || refreshing);
        }
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
