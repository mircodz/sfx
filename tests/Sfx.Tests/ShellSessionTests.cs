using System.Net;
using Cellar.Widgets;
using Microsoft.ServiceFabric.Common;
using Sfx.Core;
using Sfx.Core.Auth;
using Sfx.Tui;
using static Sfx.Tests.Eventually;

namespace Sfx.Tests;

/// <summary>What carries over when the shell switches context, and what doesn't.</summary>
public sealed class ShellSessionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfx-session-").FullName;
    private readonly App _app = new(new FakeTerminal());
    private readonly ContextStore _store;

    public ShellSessionTests()
    {
        _store = ContextStore.Load(Path.Combine(_dir, "config.toml"));
        _store.Set(new ClusterContext("dev", "http://127.0.0.1:1", [], new AuthOptions()));
        _store.Set(new ClusterContext("prod", "http://127.0.0.1:2", [], new AuthOptions(), Power: true));
        _store.Save();
    }

    public void Dispose()
    {
        _app.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static readonly ServiceRow Service = new("App~Svc", "fabric:/App/Svc", "SvcType", "Stateful", "Active", HealthState.Ok);

    private static readonly PartitionRow Partition = new(PartitionId.Parse(Guid.NewGuid().ToString()), "Stateful", "Singleton", "Ready", HealthState.Ok, "3/2");

    private string LogPath => Path.Combine(_dir, "actions.log");

    private ClusterSession Session(string name, FakeCluster? cluster = null, bool readOnly = false)
    {
        var context = _store.Find(name)! with { ReadOnly = readOnly };
        return new(context, new Uri(context.Endpoint), new ClusterQueries(cluster?.Client!));
    }

    private Shell Shell(bool readOnly = false, FakeCluster? cluster = null)
    {
        return new Shell(
            _app,
            Session("dev", cluster, readOnly),
            new SessionPool(new ClusterConnector(BuiltInAuth.Providers)),
            _store,
            TimeSpan.Zero,
            readOnly);
    }

    /// <summary>Starts resetting the partition's load and returns its confirmation, which has opened.</summary>
    private ConfirmDialog ResetLoad(Shell shell)
    {
        shell.Views.PartitionActions(Service).Single(a => a.Id == "partition.reset-load").Run(Partition);
        return Assert.IsType<ConfirmDialog>(_app.TopOverlay?.Content);
    }

    [Fact]
    public void Readonly_on_the_command_line_holds_for_every_context_switched_to()
    {
        var prod = Shell(readOnly: true).Resolve(_store.Find("prod")!).Context;

        Assert.True(prod.ReadOnly);
        Assert.False(prod.Power);
    }

    [Fact]
    public void Without_readonly_a_switch_takes_the_contexts_own_mode()
    {
        var shell = Shell();

        Assert.False(shell.Resolve(_store.Find("dev")!).Context.ReadOnly);
        Assert.True(shell.Resolve(_store.Find("prod")!).Context.Power);
    }

    [Fact]
    public async Task The_contexts_page_shows_every_context_read_only_under_readonly()
    {
        var page = Views.Contexts(_store, () => "dev", _ => { }, Shell(readOnly: true).Resolve);

        (await page.LoadAsync(CancellationToken.None))();

        Assert.All(page.Table.Rows, row => Assert.True(row.Context.ReadOnly));
    }

    [Fact]
    public async Task The_contexts_page_marks_the_one_in_use_and_those_whose_connection_is_kept()
    {
        _store.Set(new ClusterContext("test", "http://127.0.0.1:3", [], new AuthOptions()));
        var page = Views.Contexts(_store, () => "dev", _ => { }, kept: c => c.Name != "test");

        (await page.LoadAsync(CancellationToken.None))();

        var name = page.Table.Columns.Single(c => c.Header == "NAME");
        Assert.Equal(["dev *", "prod connected", "test"], page.Table.Rows.Select(row => name.Render(row).PlainText));
    }

    [Fact]
    public void The_confirmation_says_which_cluster_it_is_for()
    {
        Assert.StartsWith("dev: Reset the load of partition", ResetLoad(Shell(cluster: new FakeCluster())).Headline);
    }

    [Fact]
    public void Confirming_after_a_switch_does_nothing_and_says_so()
    {
        var dev = new FakeCluster().OnCall("ResetPartitionLoadAsync");
        var prod = new FakeCluster().OnCall("ResetPartitionLoadAsync");
        var shell = Shell(cluster: dev);
        var dialog = ResetLoad(shell);

        shell.Use(Session("prod", prod), power: false);
        Assert.True(dialog.Confirm());

        Assert.Equal("You switched to prod; this was for dev. Nothing was done.", shell.Message);
        Assert.Empty(dev.CallsTo("ResetPartitionLoadAsync"));
        Assert.Empty(prod.CallsTo("ResetPartitionLoadAsync"));
        Assert.False(File.Exists(LogPath));
    }

    [Fact]
    public async Task An_action_still_running_at_a_switch_is_logged_against_its_own_cluster()
    {
        using var gate = new ManualResetEventSlim();
        var dev = new FakeCluster().OnCall("ResetPartitionLoadAsync", _ => gate.Wait(TimeSpan.FromSeconds(5)));
        var shell = Shell(cluster: dev);
        Assert.True(ResetLoad(shell).Confirm());
        await Until(() => dev.CallsTo("ResetPartitionLoadAsync").Count == 1);

        shell.Use(Session("prod", new FakeCluster()), power: false);
        gate.Set();
        await Until(() => File.Exists(LogPath) && File.ReadAllText(LogPath).Length > 0);

        var line = Assert.Single(File.ReadAllLines(LogPath));
        Assert.Contains("dev", line);
        Assert.Contains("127.0.0.1:1", line);
        Assert.DoesNotContain("prod", line);
    }

    /// <summary>A shell on dev whose pool keeps a connection to dev and to prod, both through <paramref name="gateway"/>.</summary>
    private async Task<(Shell Shell, SessionPool Pool, ClusterSession Dev)> Pooled(StubGateway gateway, bool readOnly = false)
    {
        var pool = new SessionPool(new ClusterConnector([.. BuiltInAuth.Providers, gateway]));
        async Task<ClusterSession> Connect(string name)
        {
            var session = await pool.GetAsync(_store.Find(name)! with { ReadOnly = readOnly }, _ => Task.CompletedTask, CancellationToken.None);
            pool.Use(session);
            return session;
        }
        await Connect("prod");
        var dev = await Connect("dev");
        return (new Shell(_app, dev, pool, _store, TimeSpan.Zero, readOnly), pool, dev);
    }

    [Fact]
    public async Task Switching_to_a_kept_connection_is_immediate()
    {
        var gateway = new StubGateway();
        var (shell, _, _) = await Pooled(gateway);

        Assert.True(shell.Keymap.RunCommand("ctx prod"));
        Assert.Equal("prod", _store.Active);
        Assert.True(shell.Keymap.RunCommand("ctx dev"));

        Assert.Equal("dev", _store.Active);
        Assert.Null(shell.Message);
        Assert.Equal(2, gateway.Connections.Count);
    }

    [Fact]
    public async Task Confirming_after_switching_away_does_nothing_even_on_a_kept_connection()
    {
        var gateway = new StubGateway();
        var (shell, _, _) = await Pooled(gateway);
        var dialog = ResetLoad(shell);

        shell.Keymap.RunCommand("ctx prod");
        Assert.True(dialog.Confirm());

        Assert.Equal("You switched to prod; this was for dev. Nothing was done.", shell.Message);
        Assert.All(gateway.Connections, c => Assert.DoesNotContain(c.Requests, r => r.StartsWith("POST", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Confirming_after_switching_away_and_back_runs_on_the_same_connection()
    {
        var gateway = new StubGateway();
        var (shell, _, _) = await Pooled(gateway);
        var dialog = ResetLoad(shell);

        shell.Keymap.RunCommand("ctx prod");
        shell.Keymap.RunCommand("ctx dev");
        Assert.True(dialog.Confirm());

        var dev = gateway.Connections[1];
        await Until(() => dev.Requests.Any(r => r.EndsWith("/$/ResetLoad", StringComparison.Ordinal)));
        Assert.DoesNotContain(gateway.Connections[0].Requests, r => r.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Power_goes_back_to_the_saved_setting_on_every_switch()
    {
        var (shell, _, _) = await Pooled(new StubGateway());
        shell.Keymap.RunCommand("ctx prod");
        Assert.True(shell.Power);
        shell.Keymap.RunCommand("power");

        shell.Keymap.RunCommand("ctx dev");
        Assert.False(shell.Power);
        shell.Keymap.RunCommand("ctx prod");

        Assert.True(shell.Power);
    }

    [Fact]
    public async Task Readonly_on_the_command_line_holds_for_a_kept_connection()
    {
        var gateway = new StubGateway();
        var (shell, _, _) = await Pooled(gateway, readOnly: true);

        shell.Keymap.RunCommand("ctx prod");

        Assert.Equal("prod", _store.Active);
        Assert.False(shell.Power);
        Assert.Equal(2, gateway.Connections.Count);
        shell.Views.PartitionActions(Service).Single(a => a.Id == "partition.reset-load").Run(Partition);
        Assert.Equal("prod is read-only", shell.Message);
    }

    private static bool IsResetLoad(string request) => request.EndsWith("/$/ResetLoad", StringComparison.Ordinal);

    /// <summary>A gateway that holds each reset-load request until <paramref name="gate"/> is set.</summary>
    private static StubGateway Holding(ManualResetEventSlim gate)
    {
        var gateway = new StubGateway();
        gateway.Status = path =>
        {
            if (IsResetLoad(path))
            {
                gate.Wait(TimeSpan.FromSeconds(10));
            }
            return HttpStatusCode.OK;
        };
        return gateway;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Changes_on_a_connection_the_pool_lets_go_of_run_to_the_end_and_then_it_closes(int count)
    {
        using var gate = new ManualResetEventSlim();
        var gateway = Holding(gate);
        var (shell, pool, dev) = await Pooled(gateway);
        var resetLoad = shell.Views.PartitionActions(Service).Single(a => a.Id == "partition.reset-load");
        if (count == 1)
        {
            resetLoad.Run(Partition);
        }
        else
        {
            resetLoad.RunAll!([Partition, Partition with { Id = PartitionId.Parse(Guid.NewGuid().ToString()) }], null, () => { });
        }
        Assert.True(Assert.IsType<ConfirmDialog>(_app.TopOverlay?.Content).Confirm());
        var connection = gateway.Connections[1];
        await Until(() => connection.Requests.Any(IsResetLoad));

        shell.Keymap.RunCommand("ctx prod");
        pool.Evict(dev);
        await Until(() => pool.IsParked(dev));
        gate.Set();

        await connection.Disposed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(count, connection.Requests.Count(IsResetLoad));
        await Until(() => shell.Activity.Tasks.Snapshot().Single().State != ActivityState.Running);
        Assert.Equal(ActivityState.Succeeded, shell.Activity.Tasks.Snapshot().Single().State);
    }

    /// <summary>The terminal UI with its loop running, on dev through a pool whose connections go through <paramref name="gateway"/>.</summary>
    private static async Task<TuiHarness> Running(StubGateway gateway)
    {
        var pool = new SessionPool(new ClusterConnector([.. BuiltInAuth.Providers, gateway]));
        var dev = await pool.GetAsync(new ClusterContext("dev", "http://dev:19080", [], new AuthOptions()), _ => Task.CompletedTask, CancellationToken.None);
        pool.Use(dev);
        return new TuiHarness((app, store) =>
        {
            store.Set(dev.Context);
            store.Set(new ClusterContext("test", "http://test:19080", [], new AuthOptions()));
            return new Shell(app, dev, pool, store, TimeSpan.Zero);
        });
    }

    [Fact]
    public async Task A_switch_to_a_kept_connection_while_connecting_elsewhere_stops_saying_connecting()
    {
        var gateway = new StubGateway();
        using var tui = await Running(gateway);
        gateway.Open = new TaskCompletionSource().Task;
        await tui.Ui(() => tui.Shell.Keymap.RunCommand("ctx test"));
        await tui.Message("connecting to test…");

        await tui.Ui(() => tui.Shell.Keymap.RunCommand("ctx dev"));

        await tui.Until(() => tui.Shell.Message is null, "no message");
    }

    [Fact]
    public async Task A_kept_connection_the_cluster_turns_down_is_reported()
    {
        var gateway = new StubGateway();
        using var tui = await Running(gateway);
        // Only the check, so the page doesn't say so first.
        gateway.Status = path => path == "/$/GetClusterVersion" ? HttpStatusCode.Forbidden : HttpStatusCode.OK;

        await tui.Ui(() => tui.Shell.Keymap.RunCommand("ctx dev"));

        Assert.EndsWith("Switch to it again to reconnect.", await tui.Message("Lost dev: "));
    }

    private static readonly ApplicationRow App = new("App", "fabric:/App", "AppType", "1.0", "Ready", HealthState.Ok);

    /// <summary>A cluster with no nodes, one application besides the system one and no services, counting each read.</summary>
    private static FakeCluster Listing() => new FakeCluster()
        .Paged<NodeInfo>("GetNodeInfoListAsync")
        .Paged("GetApplicationInfoListAsync", CliTests.Orders)
        .Paged<ServiceInfo>("GetServiceInfoListAsync");

    /// <summary>A shell on <paramref name="session"/>, refreshed only when asked.</summary>
    private static TuiHarness Showing(ClusterSession session) =>
        new((app, store) => new Shell(app, session, new SessionPool(new ClusterConnector(BuiltInAuth.Providers)), store, TimeSpan.Zero));

    [Fact]
    public async Task Switching_back_to_a_kept_connection_returns_to_its_pages_as_they_were()
    {
        var dev = Session("dev", Listing());
        using var tui = Showing(dev);
        var shown = await tui.Ui(() =>
        {
            tui.Shell.Show([tui.Shell.Views.Applications(), tui.Shell.Views.Services(App)], replace: true);
            tui.Shell.Pages[^1].Filter = "svc";
            return tui.Shell.Pages;
        });

        await tui.Ui(() => tui.Shell.Use(Session("prod", Listing()), power: false));
        var onProd = await tui.Ui(() => tui.Shell.Pages);
        await tui.Ui(() => tui.Shell.Use(dev, power: false));

        Assert.Equal("nodes", Assert.Single(onProd).Crumb);
        Assert.Equal(shown, await tui.Ui(() => tui.Shell.Pages));
        Assert.Equal("svc", shown[^1].Filter);
    }

    [Fact]
    public async Task A_new_connection_opens_on_its_nodes_even_to_a_context_shown_before()
    {
        using var tui = Showing(Session("dev", Listing()));
        await tui.Ui(() => tui.Shell.Keymap.RunCommand("apps"));

        await tui.Ui(() => tui.Shell.Use(Session("dev", Listing()), power: false));

        Assert.Equal("nodes", Assert.Single(await tui.Ui(() => tui.Shell.Pages)).Crumb);
    }

    [Fact]
    public async Task Pages_of_a_connection_switched_away_from_are_read_again_only_once_switched_back()
    {
        var service = new StatefulServiceInfo("App~Svc", new ServiceName("fabric:/App/Svc"), "SvcType", serviceStatus: ServiceStatus.Active);
        var (devCluster, prodCluster) = (Listing().Paged<ServiceInfo>("GetServiceInfoListAsync", service), Listing());
        var dev = Session("dev", devCluster);
        using var tui = Showing(dev);
        // Services aren't cached, so each load asks the cluster.
        int Reads(FakeCluster cluster) => cluster.CallsTo("GetServiceInfoListAsync").Count;
        await tui.Ui(() => tui.Shell.Show([tui.Shell.Views.Services(App)], replace: true));
        await tui.Until(() => ((ResourceView<ServiceRow>)tui.Shell.Pages[^1]).Table.Rows.Count > 0, "dev's services");
        var read = Reads(devCluster);

        await tui.Ui(() =>
        {
            tui.Shell.Use(Session("prod", prodCluster), power: false);
            tui.Shell.Show([tui.Shell.Views.Services(App)], replace: true);
        });
        for (var refreshes = 1; refreshes <= 3; refreshes++)
        {
            await tui.Ui(() => tui.Shell.Keymap.RunCommand("refresh"));
            await tui.Until(() => Reads(prodCluster) > refreshes, "prod's services read again");
        }
        Assert.Equal(read, Reads(devCluster));

        await tui.Ui(() => tui.Shell.Use(dev, power: false));
        await tui.Until(() => Reads(devCluster) > read, "dev's services read again");
    }
}
