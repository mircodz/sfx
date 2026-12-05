using System.Text.Json;
using Espresso;
using Microsoft.ServiceFabric.Client.Exceptions;

namespace Sfx.Core;

/// <summary>
/// Keeps connected sessions per context, so switching back to one is immediate and doesn't sign in again. They wait in an
/// Espresso cache, disposed once pushed out by others, unused for <see cref="IdleTime"/>, or evicted. The session a front end
/// uses, and the one it's switching to, are pinned: they don't expire, and one the cache lets go of meanwhile is disposed only
/// once released.
/// </summary>
public sealed class SessionPool : IDisposable
{
    /// <summary>The most sessions kept. Which one goes first is the cache's choice (W-TinyLFU), not strictly the oldest.</summary>
    public const int Capacity = 8;

    /// <summary>How long a session not in use is kept.</summary>
    public static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(30);

    private readonly ClusterConnector _connector;
    private readonly IAsyncCache<string, ClusterSession> _sessions;
    private readonly Lock _lock = new();
    // Each context's latest key, so a session connected before the context was edited is evicted.
    private readonly Dictionary<string, string> _keys = [];
    // Pinned sessions the cache let go of, disposed once released.
    private readonly List<ClusterSession> _removed = [];
    private volatile ClusterSession? _inUse;
    private volatile string? _switchingTo;

    public SessionPool(ClusterConnector connector, TimeProvider? time = null)
    {
        _connector = connector;
        time ??= TimeProvider.System;
        var start = time.GetTimestamp();
        _sessions = Cache.NewBuilder<string, ClusterSession>()
            .MaximumSize(Capacity)
            .ExpireAfter(new Expiry(this))
            .Ticker(() => time.GetElapsedTime(start).Ticks * TimeSpan.NanosecondsPerTick)
            .RemovalListener(Removed)
            .BuildAsync();
    }

    /// <summary>A kept session failed its check when reused, its credentials or its cluster gone, and was evicted.</summary>
    public event Action<ClusterSession, Exception>? Lost;

    /// <summary>
    /// The session for <paramref name="context"/>, which becomes the one in use. A kept one comes back at once, the task
    /// already complete, and is checked in the background; otherwise it connects, sharing the connect with anyone asking for
    /// the same context meanwhile.
    /// </summary>
    /// <param name="notify">Where sign-in messages go; for a shared connect, the first caller's.</param>
    /// <param name="cancellationToken">Stops waiting; the connect runs on, and its session is kept.</param>
    public async Task<ClusterSession> GetAsync(ClusterContext context, Func<string, Task> notify, CancellationToken cancellationToken)
    {
        var key = SwitchTo(context);
        // Off the caller's thread: signing in may block before it first awaits.
        var load = _sessions.Get(key, (_, _) => Task.Run(() => _connector.ConnectAsync(context, notify, CancellationToken.None))!);
        var kept = load.IsCompletedSuccessfully;
        ClusterSession session;
        try
        {
            session = (await load.WaitAsync(cancellationToken))!;
        }
        catch
        {
            GiveUp(key);
            throw;
        }
        Use(session, key);
        if (kept)
        {
            _ = Task.Run(() => CheckAsync(session));
        }
        return session;
    }

    /// <summary>Forgets <paramref name="session"/>, e.g. once the cluster turns its credentials down, so the next switch connects again.</summary>
    public void Evict(ClusterSession session)
    {
        var key = Key(session.Context);
        if (_sessions.GetIfPresent(key) is { IsCompletedSuccessfully: true } kept && kept.Result == session)
        {
            _sessions.Invalidate(key);
        }
    }

    /// <summary>Disposes every session, the one in use included.</summary>
    public void Dispose()
    {
        ClusterSession? inUse;
        lock (_lock)
        {
            inUse = _inUse;
            _inUse = null;
            _switchingTo = null;
        }
        Close(inUse);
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
            .Select(key => (string[])[key.ToLowerInvariant(), .. context.Options.GetAll(key).Order(StringComparer.Ordinal)]),
        context.ReadOnly,
    });

    internal static string Key(ClusterContext context) => $"{context.Name}\n{Fingerprint(context)}";

    /// <summary>The cache let go of <paramref name="session"/>: disposed now, or once released if pinned.</summary>
    internal void Removed(string? key, ClusterSession? session, RemovalCause cause)
    {
        lock (_lock)
        {
            if (session is not null && Pinned(key, session))
            {
                _removed.Add(session);
                return;
            }
        }
        Close(session);
    }

    private bool Pinned(string? key, ClusterSession session) => session == _inUse || key == _switchingTo;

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

    /// <summary>Takes <paramref name="session"/> into use, releasing the one it replaces.</summary>
    private void Use(ClusterSession session, string key)
    {
        ClusterSession? left;
        lock (_lock)
        {
            left = _inUse;
            _inUse = session;
            if (_switchingTo == key)
            {
                _switchingTo = null;
            }
        }
        Sweep();
        if (left is not null && left != session)
        {
            Touch(Key(left.Context));
        }
    }

    /// <summary>A switch to <paramref name="key"/> failed or was abandoned: releases it.</summary>
    private void GiveUp(string key)
    {
        lock (_lock)
        {
            if (_switchingTo == key)
            {
                _switchingTo = null;
            }
        }
        Sweep();
        Touch(key);
    }

    /// <summary>Disposes what the cache let go of while pinned and is pinned no longer.</summary>
    private void Sweep()
    {
        List<ClusterSession> released;
        lock (_lock)
        {
            released = _removed.FindAll(session => !Pinned(Key(session.Context), session));
            _removed.RemoveAll(released.Contains);
        }
        released.ForEach(Close);
    }

    /// <summary>A read, after which a session no longer pinned expires once idle for <see cref="IdleTime"/>.</summary>
    private void Touch(string key) => _ = _sessions.GetIfPresent(key);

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
