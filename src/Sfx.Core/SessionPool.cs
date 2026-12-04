using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.ServiceFabric.Client.Exceptions;

namespace Sfx.Core;

/// <summary>
/// Keeps connected sessions per context, so switching back to one is immediate and doesn't sign in again. The one in use is
/// held apart, so it can't expire or be pushed out under a front end; the others wait in a <see cref="MemoryCache"/> and are
/// disposed once pushed out by newer ones, unused for <see cref="IdleTime"/>, or evicted.
/// </summary>
public sealed class SessionPool : IDisposable
{
    /// <summary>The most sessions kept, the one in use included; the least recently used goes first.</summary>
    public const int Capacity = 8;

    /// <summary>How long a session not in use is kept.</summary>
    public static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(30);

    private readonly ClusterConnector _connector;
    private readonly MemoryCache _kept;
    private readonly MemoryCacheEntryOptions _entry;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Connect> _connects = [];
    private ClusterSession? _inUse;
    // Evicted while in use: disposed once another takes its place.
    private bool _inUseEvicted;

    public SessionPool(ClusterConnector connector, TimeProvider? time = null)
    {
        _connector = connector;
        _kept = new MemoryCache(new MemoryCacheOptions { SizeLimit = Capacity - 1, Clock = new Clock(time ?? TimeProvider.System) });
        _entry = new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = IdleTime }.RegisterPostEvictionCallback(Evicted);
    }

    /// <summary>A kept session failed its check when reused, its credentials or its cluster gone, and was evicted.</summary>
    public event Action<ClusterSession, Exception>? Lost;

    /// <summary>
    /// The session for <paramref name="context"/>, which becomes the one in use. A kept one comes back at once, the task
    /// already complete, and is checked in the background; otherwise it connects, sharing the connect with anyone asking for
    /// the same context meanwhile.
    /// </summary>
    /// <param name="notify">Where sign-in messages go; for a shared connect, the first caller's.</param>
    /// <param name="cancellationToken">Stops waiting; the connect stops once nobody waits for it.</param>
    public Task<ClusterSession> GetAsync(ClusterContext context, Func<string, Task> notify, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (Kept(context) is { } kept)
            {
                Use(kept);
                _ = Task.Run(() => CheckAsync(kept));
                return Task.FromResult(kept);
            }
            return WaitAsync(Join(context, notify), cancellationToken);
        }
    }

    /// <summary>Forgets <paramref name="session"/>, e.g. once the cluster turns its credentials down, so the next switch connects again.</summary>
    public void Evict(ClusterSession session)
    {
        lock (_lock)
        {
            if (session == _inUse)
            {
                _inUseEvicted = true;
            }
            else if (_kept.Get(session.Context.Name) == session)
            {
                _kept.Remove(session.Context.Name);
                Close(session);
            }
        }
    }

    /// <summary>Disposes every session, the one in use included.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var name in _kept.Keys)
            {
                Close(_kept.Get<ClusterSession>(name));
            }
            Close(_inUse);
            _kept.Dispose();
        }
    }

    /// <summary>What about a context decides how it connects; when it changes, the context connects again.</summary>
    internal static string Fingerprint(ClusterContext context) => JsonSerializer.Serialize(new
    {
        context.Endpoint,
        context.Auth,
        Options = context.Options.Keys
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(key => (string[])[key.ToLowerInvariant(), .. context.Options.GetAll(key).Order(StringComparer.Ordinal)]),
        context.ReadOnly,
    });

    /// <summary>The context's session if one is kept and the context hasn't changed since; one connected before a change is evicted.</summary>
    private ClusterSession? Kept(ClusterContext context)
    {
        var kept = _inUse is { } inUse && !_inUseEvicted && inUse.Context.Name == context.Name
            ? inUse
            : _kept.Get<ClusterSession>(context.Name);
        if (kept is not null && Fingerprint(kept.Context) != Fingerprint(context))
        {
            Evict(kept);
            return null;
        }
        return kept;
    }

    /// <summary>Takes <paramref name="session"/> into use, and keeps the one it replaces unless that was evicted.</summary>
    private void Use(ClusterSession session)
    {
        if (session == _inUse)
        {
            return;
        }
        var left = _inUse;
        var evicted = _inUseEvicted;
        _kept.Remove(session.Context.Name);
        _inUse = session;
        _inUseEvicted = false;
        if (evicted)
        {
            Close(left);
        }
        else if (left is not null)
        {
            Keep(left);
        }
    }

    private void Keep(ClusterSession session)
    {
        // A full cache turns a new entry away, so the least recently used one makes room first.
        if (_kept.Count >= Capacity - 1)
        {
            _kept.Compact(1.0 / _kept.Count);
        }
        _kept.Set(session.Context.Name, session, _entry);
    }

    // Removed: taken into use, or evicted by the pool, which closes it itself.
    private static void Evicted(object key, object? value, EvictionReason reason, object? state)
    {
        if (reason != EvictionReason.Removed)
        {
            Close((ClusterSession?)value);
        }
    }

    private static void Close(ClusterSession? session)
    {
        if (session is not null)
        {
            _ = session.DisposeAsync().AsTask();
        }
    }

    /// <summary>One cheap call on a reused session; one that's <see cref="Gone"/> is evicted.</summary>
    private async Task CheckAsync(ClusterSession session)
    {
        try
        {
            await session.Queries.Client.Cluster.GetClusterVersionAsync();
        }
        catch (Exception ex) when (Gone(ex))
        {
            Evict(session);
            Lost?.Invoke(session, ex);
        }
    }

    /// <summary>The cluster turned the session down, or is out of reach: asking again won't help, unlike a slow or busy cluster.</summary>
    internal static bool Gone(Exception ex) => ex is ServiceFabricRequestException || !ClusterQueries.IsTransient(ex);

    /// <summary>A connect in progress, shared by everyone waiting for it, and cancelled once none is.</summary>
    private sealed class Connect
    {
        public CancellationTokenSource Cancel { get; } = new();

        public Task<ClusterSession> Session { get; set; } = null!;

        public int Waiters { get; set; }
    }

    private Connect Join(ClusterContext context, Func<string, Task> notify)
    {
        var key = $"{context.Name}\n{Fingerprint(context)}";
        if (!_connects.TryGetValue(key, out var connect) || connect.Cancel.IsCancellationRequested)
        {
            var started = connect = new Connect();
            _connects[key] = started;
            started.Session = Task.Run(() => ConnectAsync(key, context, notify, started));
        }
        connect.Waiters++;
        return connect;
    }

    private async Task<ClusterSession> ConnectAsync(string key, ClusterContext context, Func<string, Task> notify, Connect connect)
    {
        try
        {
            var session = await _connector.ConnectAsync(context, notify, connect.Cancel.Token);
            lock (_lock)
            {
                Keep(session);
            }
            return session;
        }
        finally
        {
            lock (_lock)
            {
                if (_connects.GetValueOrDefault(key) == connect)
                {
                    _connects.Remove(key);
                }
            }
        }
    }

    private async Task<ClusterSession> WaitAsync(Connect connect, CancellationToken cancellationToken)
    {
        ClusterSession session;
        try
        {
            session = await connect.Session.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_lock)
            {
                if (--connect.Waiters == 0)
                {
                    connect.Cancel.Cancel();
                }
            }
            throw;
        }
        lock (_lock)
        {
            Use(session);
        }
        return session;
    }

    private sealed class Clock(TimeProvider time) : ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}
