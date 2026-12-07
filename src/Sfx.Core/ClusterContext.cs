using Microsoft.ServiceFabric.Client;
using Sfx.Core.Auth;

namespace Sfx.Core;

/// <summary>A saved (or ad-hoc) way to reach a cluster: where it is and how to authenticate.</summary>
/// <param name="Auth">Auth method names, applied in order; empty means none.</param>
/// <param name="ReadOnly">Hide every action that changes the cluster.</param>
/// <param name="Power">Start with the riskiest actions (recover, remove node state, delete…) unlocked.</param>
/// <param name="Folder">Where a saved context is filed, e.g. <c>prod/europe</c>; null at the top level.</param>
public sealed record ClusterContext(
    string Name,
    string Endpoint,
    IReadOnlyList<string> Auth,
    AuthOptions Options,
    bool ReadOnly = false,
    bool Power = false,
    string? Folder = null);

/// <summary>A connected cluster. Disposing it disposes its client and each of its auth methods that is disposable.</summary>
/// <param name="auth">What the client was configured with.</param>
public sealed class ClusterSession(ClusterContext context, Uri endpoint, ClusterQueries queries, IReadOnlyList<IClusterAuth>? auth = null) : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private int _disposed;
    private int _leases;
    private bool _closed;

    public ClusterContext Context => context;

    public Uri Endpoint => endpoint;

    public ClusterQueries Queries => queries;

    /// <summary>Whether anything holds a <see cref="Lease"/>.</summary>
    public bool Leased => Volatile.Read(ref _leases) > 0;

    /// <summary>The last lease was released.</summary>
    internal event Action<ClusterSession>? Released;

    /// <summary>Keeps the session open while work on it runs, whichever context is shown: a pool closes no leased session.</summary>
    /// <returns>Releases the lease when disposed.</returns>
    /// <exception cref="ObjectDisposedException">A pool closed the session (see <see cref="TryClose"/>).</exception>
    public IDisposable Lease()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _leases++;
        }
        return new Holder(this);
    }

    /// <summary>For a pool about to close the session: refuses every lease from now on, unless one is held: then false, and it stays open.</summary>
    internal bool TryClose()
    {
        lock (_lock)
        {
            _closed = _leases == 0;
            return _closed;
        }
    }

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0 ? CloseAsync(queries.Client, auth ?? []) : ValueTask.CompletedTask;

    internal static async ValueTask CloseAsync(IServiceFabricClient? client, IReadOnlyList<IClusterAuth> auth)
    {
        client?.Dispose();
        foreach (var method in auth)
        {
            if (method is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
            else
            {
                (method as IDisposable)?.Dispose();
            }
        }
    }

    private sealed class Holder(ClusterSession session) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }
            bool last;
            lock (session._lock)
            {
                last = --session._leases == 0;
            }
            if (last)
            {
                session.Released?.Invoke(session);
            }
        }
    }
}

/// <summary>Turns a <see cref="ClusterContext"/> into a connected session using the registered auth methods.</summary>
public sealed class ClusterConnector
{
    private readonly Dictionary<string, IClusterAuthProvider> _providers = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="providers">Later providers replace earlier ones with the same name.</param>
    public ClusterConnector(IEnumerable<IClusterAuthProvider> providers)
    {
        foreach (var provider in providers)
        {
            _providers[provider.Name] = provider;
        }
    }

    public IReadOnlyCollection<IClusterAuthProvider> Providers => _providers.Values;

    /// <summary>Checks the auth methods exist and every option belongs to one of them, without loading credentials.</summary>
    public IReadOnlyList<IClusterAuthProvider> Resolve(ClusterContext context)
    {
        var names = context.Auth.Count > 0 ? context.Auth : ["none"];
        var selected = names
            .Select(name => _providers.TryGetValue(name, out var provider)
                ? provider
                : throw new AuthConfigurationException($"Unknown auth method '{name}'. Available: {string.Join(", ", _providers.Keys)}."))
            .ToList();

        var known = selected.SelectMany(p => p.Options).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = context.Options.Keys.FirstOrDefault(key => !known.Contains(key));
        return unknown is null
            ? selected
            : throw new AuthConfigurationException($"--{unknown} isn't an option of auth '{string.Join(",", names)}'.");
    }

    /// <param name="interactive">Whether sign-in may prompt; see <see cref="AuthContext.Interactive"/>.</param>
    public async Task<ClusterSession> ConnectAsync(
        ClusterContext context,
        Func<string, Task> notify,
        CancellationToken cancellationToken,
        bool interactive = true)
    {
        var providers = Resolve(context);
        var endpoint = ClusterEndpoint.Parse(context.Endpoint, providers.Any(p => p.RequiresTls));
        var signIn = new AuthContext(context.Options, notify, interactive);
        var auth = new List<IClusterAuth>();
        IServiceFabricClient? client = null;
        try
        {
            foreach (var provider in providers)
            {
                auth.Add(provider.Create(signIn));
            }
            client = await ClusterClientFactory.CreateAsync(new ClusterConnection(endpoint, auth), cancellationToken);
            var queries = new ClusterQueries(client);
            // One real call, so auth and network errors surface here rather than on the first screen.
            await queries.GetNodesAsync(cancellationToken);
            return new ClusterSession(context, endpoint, queries, auth);
        }
        catch
        {
            await ClusterSession.CloseAsync(client, auth);
            throw;
        }
    }

    /// <summary>
    /// Why connecting (or a call) failed, in a line. Call it only when the caller didn't cancel: then a cancellation is the
    /// client's own timeout, which would otherwise read "A task was canceled."
    /// </summary>
    public static string Describe(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is OperationCanceledException or TimeoutException)
            {
                return $"timed out after {ClusterClientFactory.Timeout.TotalSeconds:0}s";
            }
        }
        return ex.GetBaseException().Message;
    }
}
