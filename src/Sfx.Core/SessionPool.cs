using System.Text.Json;
using Espresso;
using Microsoft.ServiceFabric.Client.Exceptions;

namespace Sfx.Core;

/// <summary>
/// Keeps connected sessions per context, so switching back to one is immediate and doesn't sign in again. They wait in an
/// Espresso cache, disposed once pushed out by others, unused for <see cref="IdleTime"/>, or evicted. A session that's
/// leased (the one a front end shows, or one with work running on it; see <see cref="ClusterSession.Lease"/>), and the one
/// being switched to, are pinned: they don't expire, and one the cache lets go of meanwhile is parked and disposed once
/// released; switching back to one pushed out gives it back.
/// </summary>
public sealed class SessionPool : IDisposable
{
    /// <summary>The most sessions kept. Which one goes is the cache's choice, not necessarily the oldest.</summary>
    public const int Capacity = 8;

    /// <summary>How long a session not in use is kept.</summary>
    public static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(30);

    private readonly ClusterConnector _connector;
    private readonly IAsyncCache<string, ClusterSession> _sessions;
    private readonly Lock _lock = new();
    // Each context's latest key, so a session connected before the context was edited is evicted.
    private readonly Dictionary<string, string> _keys = [];
    // Pinned sessions the cache let go of, disposed once released; one it pushed out (not evicted) can be taken back.
    private readonly List<(ClusterSession Session, bool PushedOut)> _parked = [];
    // The open session each key would switch to at once: kept by the cache, or pushed out while pinned and so taken back.
    private readonly Dictionary<string, ClusterSession> _kept = [];
    // When each kept session was last released, so one past its idle time isn't shown as kept before the cache drops it.
    private readonly Dictionary<string, long> _releasedAt = [];
    private readonly TimeProvider _time;
    // For tests: keys to treat as pushed out to make room, since which entry the cache picks is its choice.
    private readonly HashSet<string> _pushingOut = [];
    private IDisposable? _current;
    private volatile string? _switchingTo;
    private volatile bool _disposed;

    /// <param name="capacity">The most sessions kept.</param>
    public SessionPool(ClusterConnector connector, TimeProvider? time = null, int capacity = Capacity)
    {
        _connector = connector;
        _time = time ??= TimeProvider.System;
        var start = time.GetTimestamp();
        _sessions = Cache.NewBuilder<string, ClusterSession>()
            .MaximumSize(capacity)
            .ExpireAfter(new Expiry(this))
            .Ticker(() => time.GetElapsedTime(start).Ticks * TimeSpan.NanosecondsPerTick)
            .RemovalListener(Removed)
            .Scheduler(Schedulers.System)
            .BuildAsync();
    }

    /// <summary>A kept session failed its check when reused, its credentials or its cluster gone, and was evicted.</summary>
    public event Action<ClusterSession, Exception>? Lost;

    /// <summary>A session was closed, so what was kept for it can go.</summary>
    public event Action<ClusterSession>? Closed;

    /// <summary>Whether switching to <paramref name="context"/>, as it is now, finds its session kept rather than connecting.</summary>
    public bool IsKept(ClusterContext context)
    {
        var key = Key(context);
        lock (_lock)
        {
            return _kept.TryGetValue(key, out var session)
                && (session.Leased || !_releasedAt.TryGetValue(key, out var at) || _time.GetElapsedTime(at) < IdleTime);
        }
    }

    /// <summary>
    /// The session for <paramref name="context"/>, pinned until <see cref="Use"/> commits the switch or another one starts.
    /// A kept one comes back at once, the task already complete, and is checked in the background; otherwise it connects,
    /// sharing the connect with anyone asking for the same context meanwhile.
    /// </summary>
    /// <param name="notify">Where sign-in messages go; for a shared connect, the first caller's.</param>
    /// <param name="cancellationToken">Stops waiting; the connect runs on, and its session is kept.</param>
    public async Task<ClusterSession> GetAsync(ClusterContext context, Func<string, Task> notify, CancellationToken cancellationToken)
    {
        var key = SwitchTo(context);
        var load = _sessions.Get(key, (_, _) => LoadAsync(key, context, notify));
        var kept = load.IsCompletedSuccessfully;
        ClusterSession session;
        try
        {
            session = (await load.WaitAsync(cancellationToken))!;
        }
        catch
        {
            GiveUp(key, load);
            throw;
        }
        if (kept)
        {
            _ = Task.Run(() => CheckAsync(session));
        }
        return session;
    }

    /// <summary>Forgets <paramref name="session"/>, e.g. once the cluster turns its credentials down, so the next switch connects again.</summary>
    public void Evict(ClusterSession session)
    {
        Forget(session);
        lock (_lock)
        {
            var parked = _parked.FindIndex(p => p.Session == session);
            if (parked >= 0)
            {
                _parked[parked] = (session, false);
            }
        }
        var key = Key(session.Context);
        if (_sessions.GetIfPresent(key) is { IsCompletedSuccessfully: true } kept && kept.Result == session)
        {
            _sessions.Invalidate(key);
        }
    }

    /// <summary>Disposes every session, leased or not.</summary>
    public void Dispose()
    {
        _disposed = true;
        Interlocked.Exchange(ref _current, null)?.Dispose();
        Sweep();
        _sessions.InvalidateAll();
        _sessions.Dispose();
    }

    /// <summary>What about a context decides how it connects; when it changes, the context connects again.</summary>
    internal static string Fingerprint(ClusterContext context) => JsonSerializer.Serialize(new
    {
        context.Endpoint,
        context.Auth,
        Options = context.Options.Keys
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(key => (string[])[key.ToLowerInvariant(), .. context.Options.GetAll(key)]),
        context.ReadOnly,
    });

    internal static string Key(ClusterContext context) => $"{context.Name}\n{Fingerprint(context)}";

    /// <summary>The cache let go of <paramref name="session"/>: disposed now, or parked if pinned.</summary>
    internal void Removed(string? key, ClusterSession? session, RemovalCause cause)
    {
        lock (_lock)
        {
            var pushedOut = cause.WasEvicted() || (key is not null && _pushingOut.Remove(key));
            if (session is not null && !Closable(key, session))
            {
                _parked.Add((session, pushedOut));
                if (!pushedOut)
                {
                    Forget(session);
                }
                return;
            }
        }
        Close(session);
    }

    private bool Pinned(string? key, ClusterSession session) => !_disposed && (session.Leased || key == _switchingTo);

    /// <summary>Whether <paramref name="session"/> may close now; if so, it takes no more leases. Called under the lock.</summary>
    private bool Closable(string? key, ClusterSession session) => _disposed || (!Pinned(key, session) && session.TryClose());

    /// <summary>Takes back a session the cache pushed out while it was leased, or connects.</summary>
    private Task<ClusterSession?> LoadAsync(string key, ClusterContext context, Func<string, Task> notify) =>
        TakeBack(key) is { } parked
            ? Task.FromResult<ClusterSession?>(parked)
            // Off the caller's thread: signing in may block before it first awaits.
            : Task.Run(() => ConnectAsync(key, context, notify));

    private async Task<ClusterSession?> ConnectAsync(string key, ClusterContext context, Func<string, Task> notify)
    {
        var session = await _connector.ConnectAsync(context, notify, CancellationToken.None);
        session.Released += Released;
        lock (_lock)
        {
            _kept[key] = session;
        }
        return session;
    }

    private ClusterSession? TakeBack(string key)
    {
        lock (_lock)
        {
            var parked = _parked.FindIndex(p => p.PushedOut && Key(p.Session.Context) == key);
            if (parked < 0)
            {
                return null;
            }
            var session = _parked[parked].Session;
            _parked.RemoveAt(parked);
            return session;
        }
    }

    /// <summary>For tests: the cache pushes <paramref name="session"/> out, as it would to make room.</summary>
    internal void PushOut(ClusterSession session)
    {
        var key = Key(session.Context);
        lock (_lock)
        {
            _pushingOut.Add(key);
        }
        _sessions.Invalidate(key);
    }

    /// <summary>For tests: whether the cache let go of <paramref name="session"/> while it was pinned.</summary>
    internal bool IsParked(ClusterSession session)
    {
        lock (_lock)
        {
            return _parked.Exists(p => p.Session == session);
        }
    }

    /// <summary>Pins the key of the context being switched to; a session for the context as it was before an edit is evicted.</summary>
    private string SwitchTo(ClusterContext context)
    {
        var key = Key(context);
        string? before;
        lock (_lock)
        {
            _switchingTo = key;
            before = _keys.GetValueOrDefault(context.Name);
            _keys[context.Name] = key;
        }
        if (before is not null && before != key)
        {
            _sessions.Invalidate(before);
        }
        return key;
    }

    /// <summary>The front end shows <paramref name="session"/>: leases it as the one in use, releasing the one it replaces.</summary>
    public void Use(ClusterSession session)
    {
        var left = Interlocked.Exchange(ref _current, session.Lease());
        Unpin(Key(session.Context));
        left?.Dispose();
    }

    /// <summary>Nothing holds <paramref name="session"/> any more: disposed if parked, else idle from now.</summary>
    private void Released(ClusterSession session)
    {
        var key = Key(session.Context);
        lock (_lock)
        {
            _releasedAt[key] = _time.GetTimestamp();
        }
        Sweep();
        Touch(key);
    }

    /// <summary>A switch to <paramref name="key"/> failed or was abandoned: unpins it, and drops a failed connect.</summary>
    private void GiveUp(string key, Task<ClusterSession?> load)
    {
        Unpin(key);
        // The cache drops a failed load in its own time; a retry mustn't find it meanwhile. The read also starts the idle time.
        if (_sessions.GetIfPresent(key) == load && load is { IsCompleted: true, IsCompletedSuccessfully: false })
        {
            _sessions.Invalidate(key);
        }
    }

    /// <summary>The switch to <paramref name="key"/> is over.</summary>
    private void Unpin(string key)
    {
        lock (_lock)
        {
            if (_switchingTo == key)
            {
                _switchingTo = null;
            }
        }
        Sweep();
    }

    /// <summary>Disposes what the cache let go of while pinned and is pinned no longer.</summary>
    private void Sweep()
    {
        List<(ClusterSession Session, bool)> released;
        lock (_lock)
        {
            released = _parked.FindAll(p => Closable(Key(p.Session.Context), p.Session));
            _parked.RemoveAll(released.Contains);
        }
        released.ForEach(p => Close(p.Session));
    }

    /// <summary>A read, after which a session no longer pinned expires once idle for <see cref="IdleTime"/>.</summary>
    private void Touch(string key) => _ = _sessions.GetIfPresent(key);

    private void Close(ClusterSession? session)
    {
        if (session is not null)
        {
            Forget(session);
            _ = session.DisposeAsync().AsTask();
            Closed?.Invoke(session);
        }
    }

    /// <summary>Switching to <paramref name="session"/>'s context no longer finds it.</summary>
    private void Forget(ClusterSession session)
    {
        var key = Key(session.Context);
        lock (_lock)
        {
            if (_kept.GetValueOrDefault(key) == session)
            {
                _kept.Remove(key);
                _releasedAt.Remove(key);
            }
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

    /// <summary>Idle time from the last read; none while pinned.</summary>
    private sealed class Expiry(SessionPool pool) : IExpiry<string, ClusterSession>
    {
        public long ExpireAfterCreate(string key, ClusterSession session, long now) => Lifetime(key, session);

        public long ExpireAfterUpdate(string key, ClusterSession session, long now, long current) => Lifetime(key, session);

        public long ExpireAfterRead(string key, ClusterSession session, long now, long current) => Lifetime(key, session);

        private long Lifetime(string key, ClusterSession session) =>
            pool.Pinned(key, session) ? long.MaxValue : IdleTime.Ticks * TimeSpan.NanosecondsPerTick;
    }
}
