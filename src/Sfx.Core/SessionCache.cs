using System.Collections;
using System.Collections.Concurrent;
using Espresso;

namespace Sfx.Core;

/// <summary>How long what's read stays good: served as is while fresh, then served while one reload runs until it's kept no longer.</summary>
/// <param name="Lasting">
/// Slow to change and costly to read: neither a change made through sfx nor a failed reload drops it. Anything else is
/// dropped by both, so a change shows at once and an outage shows as an error rather than as old data.
/// </param>
/// <param name="LoadTimeout">How long one load may take; two minutes unless said.</param>
/// <param name="Ages">Whether how old it is counts in how old an answer is (see <see cref="CachedReads"/>).</param>
public sealed record Freshness(TimeSpan Fresh, TimeSpan Keep, bool Lasting = false, TimeSpan? LoadTimeout = null, bool Ages = true)
{
    /// <summary>Overview, health, load: what pages poll.</summary>
    public static readonly Freshness Live = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));

    public static readonly Freshness Upgrades = new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));

    /// <summary>Why something is unhealthy: a call each, so asked less often than what's polled.</summary>
    /// <remarks>No load timeout: a lookup waits its turn, then has its own (see <c>UiSession.ReasonTimeout</c>).</remarks>
    public static readonly Freshness Health = new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), LoadTimeout: Timeout.InfiniteTimeSpan);

    public static readonly Freshness Replicas = new(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5));

    /// <summary>The image store's packages and usage.</summary>
    public static readonly Freshness Store = new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));

    /// <summary>A folder's size: only while fresh, as what shows one doesn't ask again for a newer one.</summary>
    public static readonly Freshness FolderSize = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

    /// <summary>Reads that walk every node or replica, which on a large cluster take minutes.</summary>
    public static readonly Freshness Walk = new(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30), LoadTimeout: TimeSpan.FromMinutes(10));

    /// <summary>Costly to build, and a slightly old one beats waiting.</summary>
    public static readonly Freshness Search = new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(30), Lasting: true);

    /// <summary>What only a cluster upgrade changes, such as declared capacities: however old, it doesn't date what's shown with it.</summary>
    public static readonly Freshness Settings = new(TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan, Lasting: true, Ages: false);
}

/// <param name="LoadedAt">When it was read from the cluster.</param>
/// <param name="Refreshing">Whether a newer one is being read.</param>
public sealed record Cached<T>(T Value, DateTimeOffset LoadedAt, bool Refreshing);

/// <summary>
/// What a session has read from its cluster, shared by everything that shows it: concurrent readers share one load, and
/// a failed load isn't kept. A failed reload drops the value unless it's <see cref="Freshness.Lasting"/>.
/// </summary>
public sealed class SessionCache(TimeProvider? time = null)
{
    // A shared load mustn't stop when one caller does; this bounds it instead.
    private static readonly TimeSpan DefaultLoadTimeout = TimeSpan.FromMinutes(2);

    // Roughly the items held per freshness, a list counting as its items.
    private const long MaximumWeight = 500_000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Freshness, IAsyncLoadingCache<Key, Entry>> _caches = new();
    private readonly ConcurrentDictionary<(Freshness, object), int> _loading = new();
    private readonly Lock _lock = new();
    // Each entry's latest load, so one that fails after the entry was dropped and loaded again leaves the new one be.
    private readonly Dictionary<(Freshness, object), object> _owners = [];

    public async Task<T> GetAsync<T>(Freshness freshness, object key, Func<CancellationToken, Task<T>> load, CancellationToken cancellationToken) =>
        (await ReadAsync(freshness, key, load, cancellationToken)).Value;

    /// <summary>The value with when it was read, for saying how old what's shown is.</summary>
    public async Task<Cached<T>> ReadAsync<T>(Freshness freshness, object key, Func<CancellationToken, Task<T>> load, CancellationToken cancellationToken)
    {
        var entry = await Cache(freshness).Get(new Key(key, async ct => await load(ct))).WaitAsync(cancellationToken);
        var read = new Cached<T>((T)entry!.Value!, entry.LoadedAt, _loading.ContainsKey((freshness, key)));
        if (freshness.Ages)
        {
            CachedReads.Report(read.LoadedAt, read.Refreshing);
        }
        return read;
    }

    /// <summary>The value if one has been read and is still fresh, without reading.</summary>
    public bool TryPeek<T>(Freshness freshness, object key, out T value)
    {
        var read = _caches.TryGetValue(freshness, out var cache) ? cache.GetIfPresent(Key.Of(key)) : null;
        if (read is { IsCompletedSuccessfully: true, Result: { } entry } && _time.GetUtcNow() - entry.LoadedAt < freshness.Fresh)
        {
            value = (T)entry.Value!;
            return true;
        }
        value = default!;
        return false;
    }

    /// <summary>Read again next time, e.g. once what's read is known to be incomplete.</summary>
    public void Forget(Freshness freshness, object key)
    {
        if (_caches.TryGetValue(freshness, out var cache))
        {
            lock (_lock)
            {
                _owners.Remove((freshness, key));
                cache.Invalidate(Key.Of(key));
            }
        }
    }

    /// <summary>A change was made through sfx: what it may have changed is read again.</summary>
    public void Changed()
    {
        lock (_lock)
        {
            foreach (var id in _owners.Keys.Where(id => !id.Item1.Lasting).ToList())
            {
                _owners.Remove(id);
            }
            foreach (var (freshness, cache) in _caches)
            {
                if (!freshness.Lasting)
                {
                    cache.InvalidateAll();
                }
            }
        }
    }

    private IAsyncLoadingCache<Key, Entry> Cache(Freshness freshness) => _caches.GetOrAdd(freshness, Build);

    private IAsyncLoadingCache<Key, Entry> Build(Freshness freshness)
    {
        var start = _time.GetTimestamp();
        var builder = Espresso.Cache.NewBuilder<Key, Entry>()
            .MaximumWeight(MaximumWeight)
            .Weigher((_, entry) => Weight(entry.Value))
            .Ticker(() => _time.GetElapsedTime(start).Ticks * TimeSpan.NanosecondsPerTick);
        if (freshness.Fresh != Timeout.InfiniteTimeSpan)
        {
            builder = builder.RefreshAfterWrite(freshness.Fresh);
        }
        if (freshness.Keep != Timeout.InfiniteTimeSpan)
        {
            builder = builder.ExpireAfterWrite(freshness.Keep);
        }
        return builder.BuildAsync((key, _) => LoadAsync(freshness, key));
    }

    private async Task<Entry?> LoadAsync(Freshness freshness, Key key)
    {
        // What a load reads is part of what it loads, and a reload outlives the request that started it.
        CachedReads.Stop();
        var id = (freshness, key.Id);
        _loading.AddOrUpdate(id, 1, (_, n) => n + 1);
        var owner = new object();
        lock (_lock)
        {
            _owners[id] = owner;
        }
        try
        {
            using var timeout = new CancellationTokenSource(freshness.LoadTimeout ?? DefaultLoadTimeout, _time);
            return new Entry(await key.Load(timeout.Token), _time.GetUtcNow());
        }
        catch when (!freshness.Lasting)
        {
            // Left alone, a failed reload keeps the old value; dropped, the next reader sees the failure instead.
            lock (_lock)
            {
                if (_owners.GetValueOrDefault(id) == owner)
                {
                    Cache(freshness).Invalidate(key);
                }
            }
            throw;
        }
        finally
        {
            lock (_lock)
            {
                if (_owners.GetValueOrDefault(id) == owner)
                {
                    _owners.Remove(id);
                }
            }
            if (_loading.AddOrUpdate(id, 0, (_, n) => n - 1) == 0)
            {
                _loading.TryRemove(new KeyValuePair<(Freshness, object), int>(id, 0));
            }
        }
    }

    private static int Weight(object? value) => value is ICollection items ? (int)Math.Min(int.MaxValue, items.Count + 1L) : 1;

    private sealed record Entry(object? Value, DateTimeOffset LoadedAt);

    /// <summary>Equal by <see cref="Id"/> alone: the entry keeps the load it was first read with, and reloads with it.</summary>
    private sealed class Key(object id, Func<CancellationToken, Task<object?>> load)
    {
        public object Id => id;

        public Func<CancellationToken, Task<object?>> Load => load;

        /// <summary>A key to look an entry up by, not to load one with.</summary>
        public static Key Of(object id) => new(id, _ => throw new InvalidOperationException("A lookup key doesn't load."));

        public override bool Equals(object? other) => other is Key key && Equals(id, key.Id);

        public override int GetHashCode() => id.GetHashCode();
    }
}
