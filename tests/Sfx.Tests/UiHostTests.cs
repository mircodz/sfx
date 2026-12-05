using System.Net;
using Microsoft.AspNetCore.Http;
using Sfx.Core;
using Sfx.Core.Auth;
using Sfx.Web;
using static Sfx.Tests.Eventually;

namespace Sfx.Tests;

public class UiHostTests
{
    private static (UiHost Host, ContextStore Store) Host(string toml, string current = "dev", bool readOnly = false)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sfx-host-{Guid.NewGuid():N}.toml");
        File.WriteAllText(path, toml);
        var store = ContextStore.Load(path);
        var context = store.Find(current) ?? new ClusterContext(current, "localhost", [], new AuthOptions());
        var session = new ClusterSession(context, new Uri("http://localhost:19080"), new ClusterQueries(null!));
        var log = new ActionLog(Path.Combine(Path.GetTempPath(), $"sfx-host-{Guid.NewGuid():N}.log"));
        return (new UiHost(session, store, new SessionPool(new ClusterConnector(BuiltInAuth.Providers)), log, "0.0.0", readOnly), store);
    }

    private const string Config = """
        [contexts.dev]
        endpoint = "localhost"

        [contexts.prod-weu]
        endpoint = "prod-weu:19080"
        folder = "prod/europe"

        [folders.prod]
        label = "PROD"
        color = "danger"
        readonly = true
        """;

    [Fact]
    public void Lists_contexts_with_folder_rules_applied()
    {
        var (host, _) = Host(Config);
        var contexts = host.Contexts();

        Assert.Equal("dev", contexts.Current);
        Assert.Equal(host.Current.Id, contexts.Session);
        var prod = contexts.Contexts.Single(c => c.Name == "prod-weu");
        Assert.Equal("prod/europe", prod.Folder);
        Assert.Equal("PROD", prod.Label);
        Assert.Equal("danger", prod.Color);
        Assert.True(prod.ReadOnly);
        Assert.Contains(contexts.Folders, f => f.Path == "prod" && f.ReadOnly);
        Assert.Null(contexts.Connecting);
    }

    [Fact]
    public void Command_line_readonly_holds_for_every_context_switched_to()
    {
        var (host, store) = Host(Config.Replace("endpoint = \"localhost\"", "endpoint = \"localhost\"\npower = true"), readOnly: true);

        var dev = host.Resolve(store.Find("dev")!).Context;
        Assert.True(dev.ReadOnly);
        Assert.False(dev.Power);
        Assert.All(host.Contexts().Contexts, c => Assert.True(c.ReadOnly));
    }

    [Fact]
    public void Without_readonly_a_context_connects_as_saved()
    {
        var (host, store) = Host(Config.Replace("endpoint = \"localhost\"", "endpoint = \"localhost\"\npower = true"));

        var dev = host.Resolve(store.Find("dev")!).Context;
        Assert.False(dev.ReadOnly);
        Assert.True(dev.Power);
        Assert.True(host.Resolve(store.Find("prod-weu")!).Context.ReadOnly);
    }

    private static UiSession Connected(string context) => new(
        new ClusterSession(new ClusterContext(context, "localhost", [], new AuthOptions()), new Uri("http://localhost:19080"), new ClusterQueries(null!)),
        new ActionLog(Path.Combine(Path.GetTempPath(), $"sfx-host-{Guid.NewGuid():N}.log")),
        "0.0.0");

    private static HttpContext From(string? session)
    {
        var context = new DefaultHttpContext();
        if (session is not null)
        {
            context.Request.Headers[WebServer.SessionHeader] = session;
        }
        return context;
    }

    [Fact]
    public void Changes_need_the_connection_the_tab_shows()
    {
        var (host, _) = Host(Config);
        var dev = host.Current;

        host.Expect(dev, From(dev.Id));

        var prod = Connected("prod-weu");
        host.Use(prod);
        var ex = Assert.Throws<SfxException>(() => host.Expect(host.Current, From(dev.Id)));
        Assert.Equal(409, WebServer.StatusOf(ex.Kind));
        Assert.Equal("This tab is on dev but sfx ui switched to prod-weu. Reload to continue.", ex.Message);
        Assert.Equal(409, WebServer.StatusOf(Assert.Throws<SfxException>(() => host.Expect(host.Current, From(null))).Kind));
        host.Expect(host.Current, From(prod.Id));
    }

    [Fact]
    public void Reconnecting_to_the_same_context_is_a_new_connection()
    {
        var (host, _) = Host(Config);
        var before = host.Current;
        host.Use(Connected("dev"));

        var ex = Assert.Throws<SfxException>(() => host.Expect(host.Current, From(before.Id)));
        Assert.Equal("sfx ui reconnected to dev since this tab loaded it. Reload to continue.", ex.Message);
    }

    [Fact]
    public void Lists_a_command_line_cluster_that_is_not_saved()
    {
        var (host, _) = Host(Config, current: "adhoc:19080");

        var adhoc = host.Contexts().Contexts.First();
        Assert.Equal("adhoc:19080", adhoc.Name);
        Assert.False(adhoc.Saved);
    }

    [Fact]
    public void Refuses_a_context_that_is_not_saved()
    {
        var (host, _) = Host(Config);

        var ex = Assert.Throws<SfxException>(() => host.Switch("nope"));
        Assert.Equal(404, WebServer.StatusOf(ex.Kind));
    }

    [Fact]
    public async Task A_failed_switch_keeps_the_current_cluster_and_says_why()
    {
        // Nothing listens on this port, so connecting fails fast.
        var (host, _) = Host(Config.Replace("prod-weu:19080", "127.0.0.1:1"));

        host.Switch("prod-weu");
        await Until(() => host.Contexts().Connecting?.Error is not null);

        var contexts = host.Contexts();
        Assert.Equal("dev", contexts.Current);
        Assert.Equal("dev", host.Current.Context.Name);
        Assert.Contains("Still on dev", contexts.Connecting?.Error);

        host.Dismiss();
        Assert.Null(host.Contexts().Connecting);
    }

    /// <summary>A host on dev whose pool keeps up to <paramref name="capacity"/> connections, all through <paramref name="gateway"/>.</summary>
    private static async Task<(UiHost Host, SessionPool Pool)> Pooled(StubGateway gateway, string toml = Config, int capacity = SessionPool.Capacity)
    {
        var (_, store) = Host(toml);
        var pool = new SessionPool(new ClusterConnector([.. BuiltInAuth.Providers, gateway]), capacity: capacity);
        Task<ClusterSession> Connect(string name) => pool.GetAsync(store.Resolve(store.Find(name)!).Context, _ => Task.CompletedTask, CancellationToken.None);
        await Connect("prod-weu");
        var dev = await Connect("dev");
        return (new UiHost(dev, store, pool, new ActionLog(Path.Combine(Path.GetTempPath(), $"sfx-host-{Guid.NewGuid():N}.log")), "0.0.0"), pool);
    }

    [Fact]
    public async Task Switching_back_to_a_kept_connection_is_immediate_and_brings_back_its_session_as_saved()
    {
        var gateway = new StubGateway();
        var (host, _) = await Pooled(gateway, Config.Replace("endpoint = \"localhost\"", "endpoint = \"localhost\"\npower = true"));
        var dev = host.Current;
        dev.Power = false;

        host.Switch("prod-weu");
        var prod = host.Current;
        host.Switch("dev");

        Assert.Equal("prod-weu", prod.Context.Name);
        Assert.Same(dev, host.Current);
        Assert.True(dev.Power);
        Assert.Null(host.Contexts().Connecting);
        Assert.Equal(dev.Id, host.Contexts().Session);
        host.Expect(dev, From(dev.Id));
        var ex = Assert.Throws<SfxException>(() => host.Expect(dev, From(prod.Id)));
        Assert.Equal("This tab is on prod-weu but sfx ui switched to dev. Reload to continue.", ex.Message);
        Assert.Equal(2, gateway.Connections.Count);
    }

    [Fact]
    public async Task Switching_back_to_a_connection_pushed_out_while_busy_brings_back_its_session_and_operations()
    {
        var gateway = new StubGateway();
        var others = string.Concat(Enumerable.Range(0, 20).Select(i => $"\n[contexts.other{i}]\nendpoint = \"other{i}:19080\"\n"));
        var (host, pool) = await Pooled(gateway, Config + others, capacity: 1);
        var dev = host.Current;
        var upload = dev.Begin("store.upload", "store:/Pkg", "Upload Pkg");
        // Which session the cache pushes out is its choice: other contexts are opened until dev has gone.
        for (var i = 0; !pool.IsParked(dev.Cluster); i++)
        {
            host.Switch($"other{i}");
            await Until(() => host.Current.Context.Name == $"other{i}");
            await Until(() => pool.IsParked(dev.Cluster) || pool.IsParked(host.Current.Cluster));
        }
        var connections = gateway.Connections.Count;

        host.Switch("dev");

        Assert.Same(dev, host.Current);
        Assert.Equal(dev.Id, host.Contexts().Session);
        Assert.Equal(upload.Id, Assert.Single(dev.GetOperations()).Id);
        Assert.False(gateway.Connections[1].IsDisposed);
        Assert.Equal(connections, gateway.Connections.Count);
    }

    [Fact]
    public async Task A_switch_to_a_connection_not_kept_shows_it_connecting_until_connected()
    {
        var gateway = new StubGateway();
        var (host, _) = await Pooled(gateway, Config + "\n[contexts.test]\nendpoint = \"test:19080\"\n");
        var open = new TaskCompletionSource();
        gateway.Open = open.Task;

        host.Switch("test");

        Assert.Equal("dev", host.Current.Context.Name);
        Assert.Equal("test", host.Contexts().Connecting?.Context);
        Assert.Equal(409, WebServer.StatusOf(Assert.Throws<SfxException>(() => host.Switch("prod-weu")).Kind));
        open.SetResult();
        await Until(() => host.Current.Context.Name == "test");
        Assert.Null(host.Contexts().Connecting);
    }

    [Fact]
    public async Task A_kept_connection_the_cluster_turns_down_is_reported_like_a_failed_switch()
    {
        var gateway = new StubGateway();
        var (host, pool) = await Pooled(gateway);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.Lost += (_, _) => lost.TrySetResult();
        gateway.Status = _ => HttpStatusCode.Forbidden;

        host.Switch("prod-weu");
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var connecting = host.Contexts().Connecting;
        Assert.Equal("prod-weu", connecting?.Context);
        Assert.StartsWith("Lost prod-weu: ", connecting?.Error);
        Assert.EndsWith("Switch to it again to reconnect.", connecting?.Error);
    }
}
