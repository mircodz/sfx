using Sfx.Core;
using static Sfx.Tests.Eventually;

namespace Sfx.Tests;

public class SessionCacheTests
{
    private sealed class Clock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }

        public DateTimeOffset Start { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed.Ticks;

        public override DateTimeOffset GetUtcNow() => Start + Elapsed;
    }

    private static readonly Freshness Short = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));

    private readonly Clock _clock = new();
    private readonly SessionCache _cache;
    private int _loads;

    public SessionCacheTests() => _cache = new SessionCache(_clock);

    private Task<string> Get(Func<CancellationToken, Task<string>>? load = null) =>
        _cache.GetAsync(Short, "key", load ?? (_ => Task.FromResult($"load {Interlocked.Increment(ref _loads)}")), CancellationToken.None);

    [Fact]
    public async Task A_fresh_value_is_served_without_loading()
    {
        Assert.Equal("load 1", await Get());
        _clock.Elapsed += TimeSpan.FromSeconds(30);

        Assert.Equal("load 1", await Get());
        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task Concurrent_readers_share_one_load()
    {
        var release = new TaskCompletionSource<string>();
        var first = Get(_ => { Interlocked.Increment(ref _loads); return release.Task; });
        var second = Get(_ => { Interlocked.Increment(ref _loads); return release.Task; });

        release.SetResult("shared");

        Assert.Equal(["shared", "shared"], await Task.WhenAll(first, second));
        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task A_stale_value_is_served_while_one_reload_runs()
    {
        var release = new TaskCompletionSource();
        Func<CancellationToken, Task<string>> load = async _ =>
        {
            var n = Interlocked.Increment(ref _loads);
            if (n > 1)
            {
                await release.Task;
            }
            return $"load {n}";
        };
        Assert.Equal("load 1", await Get(load));
        _clock.Elapsed += TimeSpan.FromMinutes(2);

        Assert.Equal("load 1", await Get(load));
        Assert.Equal("load 1", await Get(load));
        await Until(() => Volatile.Read(ref _loads) == 2);
        var during = await _cache.ReadAsync(Short, "key", load, CancellationToken.None);
        Assert.Equal(("load 1", true), (during.Value, during.Refreshing));

        release.SetResult();
        await Until(() => Get(load).Result == "load 2");
        Assert.Equal(2, _loads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_reload_shows_as_a_failure_unless_the_value_is_lasting(bool lasting)
    {
        var freshness = Short with { Lasting = lasting };
        var failed = new TaskCompletionSource();
        Func<CancellationToken, Task<string>> load = _ =>
        {
            if (Interlocked.Increment(ref _loads) > 1)
            {
                failed.TrySetResult();
                throw new HttpRequestException("blip");
            }
            return Task.FromResult("load 1");
        };
        Task<string> Read() => _cache.GetAsync(freshness, "key", load, CancellationToken.None);
        Assert.Equal("load 1", await Read());
        _clock.Elapsed += TimeSpan.FromMinutes(2);

        // The stale value is still served while the reload runs.
        Assert.Equal("load 1", await Read());
        await failed.Task;

        if (lasting)
        {
            Assert.Equal("load 1", await Read());
        }
        else
        {
            await Until(() => !_cache.TryPeek(freshness, "key", out string _) && Read() is { IsFaulted: true });
        }
    }

    [Fact]
    public async Task A_failed_first_load_is_not_kept()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Get(_ => throw new HttpRequestException("blip")));

        Assert.Equal("load 1", await Get());
    }

    [Fact]
    public async Task Read_says_when_the_value_was_loaded()
    {
        await Get();
        _clock.Elapsed += TimeSpan.FromSeconds(20);

        var read = await _cache.ReadAsync(Short, "key", _ => Task.FromResult("unused"), CancellationToken.None);

        Assert.Equal(("load 1", _clock.Start, false), (read.Value, read.LoadedAt, read.Refreshing));
    }

    [Fact]
    public async Task A_change_drops_what_it_may_have_changed_but_not_what_it_leaves_alone()
    {
        var kept = Short with { Lasting = true };
        await Get();
        await _cache.GetAsync(kept, "key", _ => Task.FromResult("kept"), CancellationToken.None);

        _cache.Changed();

        Assert.Equal("load 2", await Get());
        Assert.Equal("kept", await _cache.GetAsync(kept, "key", _ => Task.FromResult("reloaded"), CancellationToken.None));
    }

    [Fact]
    public async Task Forget_reads_again_next_time()
    {
        await Get();

        _cache.Forget(Short, "key");

        Assert.Equal("load 2", await Get());
    }

    [Fact]
    public async Task A_load_failing_after_it_was_forgotten_leaves_the_newer_value()
    {
        var first = new TaskCompletionSource<string>();
        var stale = Get(_ => first.Task);
        _cache.Forget(Short, "key");
        Assert.Equal("load 1", await Get());

        first.SetException(new TimeoutException());
        await Assert.ThrowsAsync<TimeoutException>(() => stale);

        Assert.Equal("load 1", await Get());
        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task Peek_returns_what_is_fresh_without_reading()
    {
        Assert.False(_cache.TryPeek(Short, "key", out string _));
        await Get();

        Assert.True(_cache.TryPeek(Short, "key", out string value));
        Assert.Equal("load 1", value);
        _clock.Elapsed += Short.Fresh;
        Assert.False(_cache.TryPeek(Short, "key", out string _));
        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task Null_and_value_types_are_kept_like_any_value()
    {
        Assert.Null(await _cache.GetAsync<string?>(Short, "null", _ => { Interlocked.Increment(ref _loads); return Task.FromResult<string?>(null); }, default));
        Assert.Null(await _cache.GetAsync<string?>(Short, "null", _ => { Interlocked.Increment(ref _loads); return Task.FromResult<string?>(null); }, default));
        Assert.Equal(42L, await _cache.GetAsync(Short, "size", _ => Task.FromResult(42L), default));

        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task A_caller_giving_up_does_not_stop_the_load_for_others()
    {
        var release = new TaskCompletionSource<string>();
        using var gaveUp = new CancellationTokenSource();
        var impatient = _cache.GetAsync(Short, "key", _ => release.Task, gaveUp.Token);
        var patient = Get(_ => release.Task);

        await gaveUp.CancelAsync();
        release.SetResult("loaded");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient);
        Assert.Equal("loaded", await patient);
    }

    [Fact]
    public async Task A_flow_learns_the_oldest_value_it_read_and_whether_any_is_being_read_again()
    {
        var release = new TaskCompletionSource();
        Func<CancellationToken, Task<string>> old = async _ =>
        {
            if (Interlocked.Increment(ref _loads) > 1)
            {
                await release.Task;
            }
            return "old";
        };
        await _cache.GetAsync(Short, "old", old, default);
        _clock.Elapsed += TimeSpan.FromMinutes(2);
        await _cache.GetAsync(Short, "old", old, default);
        await Until(() => Volatile.Read(ref _loads) == 2);
        var reads = CachedReads.Begin();
        Assert.Null(reads.Age);

        await _cache.GetAsync(Short, "new", _ => Task.FromResult("new"), default);
        await _cache.GetAsync(Short, "old", old, default);

        Assert.Equal(new CacheAge(_clock.Start, Refreshing: true), reads.Age);
        release.SetResult();
    }

    [Fact]
    public async Task Settings_and_what_a_load_reads_do_not_date_the_flow()
    {
        await _cache.GetAsync(Short, "inner", _ => Task.FromResult("inner"), default);
        await _cache.GetAsync(Freshness.Settings, "settings", _ => Task.FromResult("settings"), default);
        _clock.Elapsed += TimeSpan.FromSeconds(30);
        var reads = CachedReads.Begin();

        await _cache.GetAsync(Short, "outer", async ct => await _cache.GetAsync(Short, "inner", _ => Task.FromResult("unused"), ct), default);
        await _cache.GetAsync(Freshness.Settings, "settings", _ => Task.FromResult("unused"), default);

        Assert.Equal(new CacheAge(_clock.Start + TimeSpan.FromSeconds(30), Refreshing: false), reads.Age);
    }
}
