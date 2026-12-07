using System.Net;
using Espresso;
using Microsoft.ServiceFabric.Client.Exceptions;
using Microsoft.ServiceFabric.Common;
using Microsoft.ServiceFabric.Common.Exceptions;
using Sfx.Core;
using Sfx.Core.Actions;
using Sfx.Core.Auth;
using static Sfx.Tests.Eventually;

namespace Sfx.Tests;

public class SessionPoolTests
{
    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly StubGateway _gateway = new();
    private readonly Clock _clock = new();
    private readonly SessionPool _pool;

    public SessionPoolTests() => _pool = new SessionPool(new ClusterConnector([.. BuiltInAuth.Providers, _gateway]), _clock);

    private static ClusterContext Context(string name, bool readOnly = false) =>
        new(name, $"http://{name}:19080", [], new AuthOptions(), readOnly);

    private Task<ClusterSession> Get(ClusterContext context) => Switch(_pool, context);

    /// <summary>Gets the session for <paramref name="context"/> and uses it, as a front end does.</summary>
    private static async Task<ClusterSession> Switch(SessionPool pool, ClusterContext context)
    {
        var session = await pool.GetAsync(context, _ => Task.CompletedTask, CancellationToken.None);
        pool.Use(session);
        return session;
    }

    private Task<ClusterSession> Get(string name) => Get(Context(name));

    private StubGateway.Connection Connection(int index) => _gateway.Connections[index];

    /// <summary>One operation on <paramref name="session"/>, followed until <paramref name="done"/> is set.</summary>
    private static (ActionSession Actions, Operation Operation) Follow(ClusterSession session, TaskCompletionSource done)
    {
        var actions = new ActionSession(session, new ActionLog(Path.Combine(Path.GetTempPath(), $"sfx-pool-{Guid.NewGuid():N}.log")))
        {
            FirstPoll = TimeSpan.Zero,
        };
        var operation = actions.Track("test", "node/n", "Test", async _ =>
        {
            await done.Task;
            return (OperationPhase.Done, "Done.");
        });
        return (actions, operation);
    }

    private static async Task FinishAsync(TaskCompletionSource done, (ActionSession Actions, Operation Operation) work)
    {
        done.SetResult();
        Assert.Equal(OperationPhase.Done, (await work.Actions.WhenFinishedAsync(work.Operation, Patience, CancellationToken.None)).Phase);
    }

    private SessionPool Pool() => new(new ClusterConnector([.. BuiltInAuth.Providers, _gateway]), _clock);

    /// <summary>Switches away from <paramref name="session"/>, then the cache pushes it out as it would to make room.</summary>
    private static async Task PushOutAsync(SessionPool pool, ClusterSession session)
    {
        await Switch(pool, Context("elsewhere"));
        pool.PushOut(session);
        await Until(() => pool.IsParked(session));
    }

    [Fact]
    public async Task Switching_back_reuses_the_session_without_signing_in_again()
    {
        var dev = await Get("dev");
        await Get("prod");

        var again = Get("dev");

        Assert.True(again.IsCompletedSuccessfully);
        Assert.Same(dev, await again);
        Assert.Equal(2, _gateway.Connections.Count);
    }

    [Fact]
    public async Task An_edited_context_connects_again_and_its_old_session_is_disposed()
    {
        var dev = await Get("dev");
        await Get("prod");

        var edited = await Get(Context("dev") with { Endpoint = "http://dev2:19080" });

        Assert.NotSame(dev, edited);
        await Connection(0).Disposed.WaitAsync(Patience);
        Assert.NotSame(edited, await Get(Context("dev", readOnly: true) with { Endpoint = "http://dev2:19080" }));
        Assert.Equal(4, _gateway.Connections.Count);
    }

    [Fact]
    public async Task It_says_which_contexts_it_keeps_as_they_are_now()
    {
        await Get("dev");
        await Get("prod");

        Assert.True(_pool.IsKept(Context("dev")));
        Assert.True(_pool.IsKept(Context("prod")));
        Assert.False(_pool.IsKept(Context("test")));
        Assert.False(_pool.IsKept(Context("dev") with { Endpoint = "http://dev2:19080" }));
        Assert.False(_pool.IsKept(Context("dev", readOnly: true)));
    }

    [Fact]
    public void The_fingerprint_ignores_the_order_of_options_but_not_their_values_or_the_order_of_values()
    {
        static ClusterContext With(params (string Key, string Value)[] options)
        {
            var auth = new AuthOptions();
            foreach (var (key, value) in options)
            {
                auth.Add(key, value);
            }
            return new ClusterContext("prod", "prod", ["cert"], auth);
        }

        var fingerprint = SessionPool.Fingerprint(With(("cert-thumbprint", "AB"), ("server-cert-thumbprint", "1"), ("server-cert-thumbprint", "2")));

        Assert.Equal(fingerprint, SessionPool.Fingerprint(With(("server-cert-thumbprint", "1"), ("Server-Cert-Thumbprint", "2"), ("cert-thumbprint", "AB"))));
        // The last value is the one used, so reversed values are another context.
        Assert.NotEqual(
            fingerprint,
            SessionPool.Fingerprint(With(("cert-thumbprint", "AB"), ("server-cert-thumbprint", "2"), ("server-cert-thumbprint", "1"))));
        Assert.NotEqual(
            fingerprint,
            SessionPool.Fingerprint(With(("cert-thumbprint", "AC"), ("server-cert-thumbprint", "1"), ("server-cert-thumbprint", "2"))));
        Assert.NotEqual(fingerprint, SessionPool.Fingerprint(With(("cert-thumbprint", "AB"), ("server-cert-thumbprint", "1"))));
        Assert.NotEqual(fingerprint, SessionPool.Fingerprint(With(("cert-thumbprint", "AB")) with { Auth = ["cert", "none"] }));
    }

    [Fact]
    public async Task Past_capacity_one_session_is_disposed_but_never_the_one_in_use()
    {
        ClusterSession? inUse = null;
        for (var i = 0; i <= SessionPool.Capacity; i++)
        {
            inUse = await Get($"c{i}");
        }

        // One over capacity: one session leaves the cache. Which is the cache's choice; if it's the one in use, it's parked,
        // not closed.
        var sessions = Enumerable.Range(0, SessionPool.Capacity + 1).Select(Connection).ToList();
        await Until(() => sessions.Count(c => c.IsDisposed) + (_pool.IsParked(inUse!) ? 1 : 0) == 1);

        Assert.False(sessions[^1].IsDisposed);
    }

    [Fact]
    public async Task A_session_past_its_idle_time_is_not_kept_before_the_cache_drops_it()
    {
        await Get("dev");
        await Get("prod");
        Assert.True(_pool.IsKept(Context("dev")));

        _clock.Now += SessionPool.IdleTime;

        Assert.False(_pool.IsKept(Context("dev")));
        Assert.True(_pool.IsKept(Context("prod")));
    }

    [Fact]
    public async Task A_session_unused_for_the_idle_time_is_disposed()
    {
        await Get("dev");
        await Get("prod");
        _clock.Now += SessionPool.IdleTime;

        await Get("dev");

        await Connection(0).Disposed.WaitAsync(Patience);
        Assert.Equal(3, _gateway.Connections.Count);
    }

    [Fact]
    public async Task The_session_in_use_does_not_expire()
    {
        var dev = await Get("dev");
        _clock.Now += 2 * SessionPool.IdleTime;
        await Get("prod");
        _clock.Now += SessionPool.IdleTime / 2;

        Assert.Same(dev, await Get("dev"));
        Assert.Equal(2, _gateway.Connections.Count);
    }

    [Fact]
    public async Task Asking_twice_while_connecting_connects_once()
    {
        var open = new TaskCompletionSource();
        _gateway.Open = open.Task;

        var first = Get("dev");
        var second = Get("dev");
        open.SetResult();

        Assert.Same(await first, await second);
        Assert.Single(_gateway.Connections);
    }

    [Fact]
    public async Task A_connect_nobody_waits_for_any_more_runs_on_and_is_kept()
    {
        var open = new TaskCompletionSource();
        _gateway.Open = open.Task;
        using var cancel = new CancellationTokenSource();
        var get = _pool.GetAsync(Context("dev"), _ => Task.CompletedTask, cancel.Token);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => get);
        open.SetResult();

        await Get("dev");
        Assert.False(Assert.Single(_gateway.Connections).IsDisposed);
    }

    [Fact]
    public async Task A_failed_connect_is_not_kept()
    {
        _gateway.Status = _ => HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAnyAsync<Exception>(() => Get("dev"));

        _gateway.Status = _ => HttpStatusCode.OK;
        await Get("dev");

        Assert.Equal(2, _gateway.Connections.Count);
        Assert.True(Connection(0).IsDisposed);
    }

    [Fact]
    public async Task A_reused_session_the_cluster_turns_down_is_evicted_and_reported()
    {
        var lost = new TaskCompletionSource<(ClusterSession, Exception)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pool.Lost += (session, ex) => lost.TrySetResult((session, ex));
        var dev = await Get("dev");
        await Get("prod");
        _gateway.Status = _ => HttpStatusCode.Forbidden;

        Assert.Same(dev, await Get("dev"));

        var (session, ex) = await lost.Task.WaitAsync(Patience);
        Assert.Same(dev, session);
        Assert.Contains("GET /$/GetClusterVersion", Connection(0).Requests);
        // Still in use, so disposed only once left; then switching back connects again.
        Assert.False(Connection(0).IsDisposed);
        _gateway.Status = _ => HttpStatusCode.OK;
        await Get("prod");
        await Connection(0).Disposed.WaitAsync(Patience);
        Assert.NotSame(dev, await Get("dev"));
        Assert.Equal(3, _gateway.Connections.Count);
    }

    [Theory]
    [InlineData(true, "refused")]
    [InlineData(true, "credentials")]
    [InlineData(true, "forbidden")]
    [InlineData(false, "timeout")]
    [InlineData(false, "fabric timeout")]
    public void The_check_evicts_only_for_failures_asking_again_wont_fix(bool gone, string failure)
    {
        Exception ex = failure switch
        {
            "refused" => new ServiceFabricRequestException("Connection refused", new HttpRequestException("Connection refused")),
            "credentials" => new InvalidCredentialsException("Client credentials are invalid."),
            "forbidden" => new ServiceFabricException("No meaningful error response. Response Error Code Forbidden", FabricErrorCodes.UNKNOWN, false),
            "timeout" => new TaskCanceledException(),
            _ => new ServiceFabricException("timed out", FabricErrorCodes.FABRIC_E_TIMEOUT, false),
        };

        Assert.Equal(gone, SessionPool.Gone(ex));
    }

    [Fact]
    public async Task An_evicted_session_is_forgotten_closed_and_connects_again()
    {
        var dev = await Get("dev");
        await Get("prod");

        var closed = new TaskCompletionSource<ClusterSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pool.Closed += session => closed.TrySetResult(session);

        _pool.Evict(dev);

        Assert.False(_pool.IsKept(dev.Context));
        Assert.Same(dev, await closed.Task.WaitAsync(Patience));
        await Connection(0).Disposed.WaitAsync(Patience);
        Assert.NotSame(dev, await Get("dev"));
    }

    [Fact]
    public async Task The_session_in_use_is_disposed_once_left_when_evicted()
    {
        var dev = await Get("dev");

        _pool.Evict(dev);
        Assert.False(Connection(0).IsDisposed);
        await Get("prod");

        await Connection(0).Disposed.WaitAsync(Patience);
        Assert.NotSame(dev, await Get("dev"));
    }

    [Fact]
    public async Task A_session_the_cache_lets_go_of_while_in_use_is_disposed_only_once_released()
    {
        var dev = await Get("dev");

        _pool.Removed(SessionPool.Key(dev.Context), dev, RemovalCause.Size);
        Assert.False(Connection(0).IsDisposed);
        await Get("prod");

        await Connection(0).Disposed.WaitAsync(Patience);
    }

    [Fact]
    public async Task An_operation_keeps_its_session_open_past_the_idle_time_and_it_idles_once_the_operation_ends()
    {
        var dev = await Get("dev");
        var done = new TaskCompletionSource();
        var work = Follow(dev, done);
        await Get("prod");
        _clock.Now += 2 * SessionPool.IdleTime;

        Assert.Same(dev, await Get("dev"));
        await Get("prod");
        await FinishAsync(done, work);
        Assert.False(Connection(0).IsDisposed);
        _clock.Now += SessionPool.IdleTime;
        await Get("other");

        await Connection(0).Disposed.WaitAsync(Patience);
    }

    [Fact]
    public async Task An_operation_keeps_its_session_open_once_pushed_out_and_it_closes_once_the_operation_ends()
    {
        using var pool = Pool();
        var dev = await Switch(pool, Context("dev"));
        var done = new TaskCompletionSource();
        var work = Follow(dev, done);

        await PushOutAsync(pool, dev);
        Assert.False(Connection(0).IsDisposed);
        await FinishAsync(done, work);

        await Connection(0).Disposed.WaitAsync(Patience);
    }

    [Fact]
    public async Task Switching_back_to_a_busy_session_pushed_out_gives_it_back()
    {
        using var pool = Pool();
        var dev = await Switch(pool, Context("dev"));
        var work = Follow(dev, new TaskCompletionSource());
        await PushOutAsync(pool, dev);

        var connections = _gateway.Connections.Count;
        Assert.True(pool.IsKept(dev.Context));

        var again = await Switch(pool, Context("dev"));

        Assert.Same(dev, again);
        Assert.Equal(connections, _gateway.Connections.Count);
        Assert.Equal(OperationPhase.Running, Assert.Single(work.Actions.GetOperations()).Phase);
    }

    [Fact]
    public async Task A_busy_session_evicted_is_not_given_back()
    {
        using var pool = Pool();
        var dev = await Switch(pool, Context("dev"));
        Follow(dev, new TaskCompletionSource());
        await PushOutAsync(pool, dev);

        pool.Evict(dev);

        Assert.False(pool.IsKept(dev.Context));
        Assert.NotSame(dev, await Switch(pool, Context("dev")));
    }

    [Fact]
    public async Task A_session_closes_only_while_unleased_and_takes_no_lease_once_closing()
    {
        var dev = await Get("dev");

        Assert.False(dev.TryClose());
        await Get("prod");

        Assert.True(dev.TryClose());
        Assert.Throws<ObjectDisposedException>(() => dev.Lease());
    }

    [Fact]
    public async Task Disposing_the_pool_disposes_every_session()
    {
        await Get("dev");
        await Get("prod");

        _pool.Dispose();

        await Task.WhenAll(_gateway.Connections.Select(c => c.Disposed)).WaitAsync(Patience);
    }
}
