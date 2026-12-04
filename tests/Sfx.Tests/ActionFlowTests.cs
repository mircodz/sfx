using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Cellar.Terminal;
using Cellar.Widgets;
using Microsoft.ServiceFabric.Common;
using Microsoft.ServiceFabric.Common.Exceptions;
using Sfx.Core;
using Sfx.Core.Actions;
using Sfx.Core.Auth;
using Sfx.Tui;

namespace Sfx.Tests;

/// <summary>Records what pages ask the screen to do; offers what the catalogue offers on its session.</summary>
internal sealed class FakeHost(ActionSession session) : IActionHost
{
    public FakeHost(bool readOnly = false)
        : this(new FakeCluster().Session(readOnly))
    {
    }

    public ActionSession Session => session;
    public bool Power { get; set; }
    public List<(ActionDef Action, Args Target)> Acts { get; } = [];
    public List<(ActionDef Action, IReadOnlyList<Args> Targets, string? Note)> Batches { get; } = [];
    public List<(string Local, string Folder)> Uploads { get; } = [];
    public List<Args> Upgrades { get; } = [];
    public List<(string Title, IReadOnlyList<Choice> Choices)> Picks { get; } = [];
    public List<(string Title, IReadOnlyList<IResourceView> Pages, bool Replace)> Opens { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Errors { get; } = [];
    public List<string> Commands { get; } = [];

    public bool Offers(ActionDef action, Args target) => (!action.Power || Power) && Catalogue.Offered(session, action.Kind, target).Contains(action);

    public void Act(ActionDef action, Args target) => Acts.Add((action, target));

    public void UpgradeToNewest(ActionDef action, Args application) => Upgrades.Add(application);

    public void ActOnAll(ActionDef action, IReadOnlyList<Args> targets, string? note, Action started)
    {
        Batches.Add((action, targets, note));
        started();
    }

    public void Upload(string local, string folder) => Uploads.Add((local, folder));

    /// <summary>Loads right away, as the screen would off the UI thread; a failure is recorded as an error.</summary>
    public void Load<T>(string title, Func<CancellationToken, Task<T>> load, Action<T> then)
    {
        T value;
        try
        {
            value = load(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Errors.Add($"{title}: {ex.GetBaseException().Message}");
            return;
        }
        then(value);
    }

    public void Pick(string title, Func<CancellationToken, Task<IReadOnlyList<Choice>>> load) => Load(title, load, choices => Picks.Add((title, choices)));

    public void Open(string title, Func<CancellationToken, Task<IReadOnlyList<IResourceView>>> load, bool replace = false) =>
        Load(title, load, pages => Opens.Add((title, pages, replace)));

    public void Warn(string message) => Warnings.Add(message);

    public void Command(string text) => Commands.Add(text);
}

/// <summary>Each page offers the catalogue's actions on its rows, on the targets the browser builds.</summary>
public class CatalogueMenuTests
{
    private readonly FakeHost _host = new();
    private readonly Views _views;

    public CatalogueMenuTests() => _views = new Views(_host.Session, _host);

    private static NodeRow Node(string status) => new("_Node_1", "host", "NodeType0", status, HealthState.Ok, "1", "fd:/1", false, "10.0", null);

    private static ServiceRow Service(string kind) => new("App~Svc", "fabric:/App/Svc", "SvcType", kind, "Active", HealthState.Ok);

    private static readonly PartitionRow Partition = new(PartitionId.Parse(Guid.NewGuid().ToString()), "Stateful", "Singleton", "Ready", HealthState.Ok, "3/2");

    private static readonly ApplicationRow App = new("App", "fabric:/App", "AppType", "1.0", "Ready", HealthState.Ok);

    private static List<string> Offered<T>(IEnumerable<EntityAction<T>> actions, T subject) =>
        actions.Where(a => a.Applies(subject)).Select(a => a.Id).ToList();

    [Fact]
    public void Node_actions_follow_the_node_status()
    {
        var up = Offered(_views.NodeActions(), Node("Up"));
        Assert.Contains("node.restart", up);
        Assert.Contains("node.deactivate", up);
        Assert.Contains("node.remove-data", up);
        Assert.DoesNotContain("node.activate", up);
        Assert.DoesNotContain("node.remove-state", up);

        var disabled = Offered(_views.NodeActions(), Node("Disabled"));
        Assert.Contains("node.activate", disabled);
        Assert.DoesNotContain("node.restart", disabled);

        Assert.DoesNotContain("node.remove-state", Offered(_views.NodeActions(), Node("Down")));
        _host.Power = true;
        Assert.Contains("node.remove-state", Offered(_views.NodeActions(), Node("Down")));
    }

    [Fact]
    public void Stateless_instances_move_and_remove_but_do_not_restart()
    {
        var instance = new ReplicaRow("132", "_Node_1", "Instance", "Ready", HealthState.Ok, "addr");
        var offered = Offered(_views.ReplicaActions(Service("Stateless"), Partition), instance);

        Assert.DoesNotContain("replica.restart", offered);
        Assert.Contains("replica.remove", offered);
        Assert.Contains("replica.move", offered);
    }

    [Fact]
    public void Removing_a_replica_runs_on_the_browser_s_target_and_asks_to_type_its_id()
    {
        var primary = new ReplicaRow("131", "_Node_2", "Primary", "Ready", HealthState.Ok, "addr");

        _views.ReplicaActions(Service("Stateful"), Partition).Single(a => a.Id == "replica.remove").Run(primary);

        var (action, target) = Assert.Single(_host.Acts);
        Assert.Equal(new Args(Targets.Replica(Partition.Id.ToString(), primary, "App~Svc", "Stateful")).Values, target.Values);
        Assert.Equal(Risk.Destructive, action.Risk);
        Assert.Equal("131", action.ConfirmText!(target));
        Assert.Equal("Remove primary replica 131 from _Node_2", action.Describe(target, new Args(new Dictionary<string, string>())));
    }

    [Fact]
    public void System_application_and_its_services_cannot_be_deleted()
    {
        _host.Power = true;
        var system = App with { Id = ClusterQueries.SystemApplicationId, Name = "fabric:/System" };

        Assert.Empty(Offered(_views.ApplicationActions(), system));
        Assert.Contains("application.delete", Offered(_views.ApplicationActions(), App));
        Assert.DoesNotContain("service.delete", Offered(_views.ServiceActions(system), Service("Stateful")));
        Assert.Contains("service.delete", Offered(_views.ServiceActions(App), Service("Stateful")));
    }

    [Fact]
    public void Every_quorum_loss_recovery_is_a_power_action_confirmed_by_typing_its_target()
    {
        _host.Power = true;
        var service = Service("Stateful");
        List<string> recoveries =
        [
            .. Offered(_views.ServiceActions(App), service),
            .. Offered(_views.PartitionActions(service), Partition),
            .. Offered(_views.ClusterActions(), "dev"),
        ];
        var definitions = recoveries.Where(id => id.Contains(".recover", StringComparison.Ordinal)).Select(id => Catalogue.Find(id)!).ToList();

        Assert.Equal(4, definitions.Count);
        Assert.All(definitions, d => Assert.Equal((Risk.Destructive, true), (d.Risk, d.Power)));

        _views.ServiceActions(App).Single(a => a.Id == "service.recover").Run(service);
        var (action, target) = Assert.Single(_host.Acts);
        Assert.Equal(service.Name, action.ConfirmText!(target));
    }

    [Fact]
    public void Restart_has_the_same_key_on_every_entity_and_the_rest_a_command()
    {
        var replica = _views.ReplicaActions(Service("Stateful"), Partition);
        var node = _views.NodeActions();

        Assert.Equal(KeySequence.Parse("ctrl+r"), replica.Single(a => a.Id == "replica.restart").Keys[0]);
        Assert.Equal(KeySequence.Parse("ctrl+r"), node.Single(a => a.Id == "node.restart").Keys[0]);
        Assert.Equal(["remove-force"], replica.Single(a => a.Id == "replica.force-remove").Commands);
        Assert.Equal(["stop"], node.Single(a => a.Id == "node.stop").Commands);
    }

    [Fact]
    public void A_read_only_session_offers_nothing()
    {
        var host = new FakeHost(readOnly: true) { Power = true };
        var views = new Views(host.Session, host);

        Assert.Empty(Offered(views.NodeActions(), Node("Up")));
        Assert.Empty(Offered(views.ServiceActions(App), Service("Stateful")));
    }
}

/// <summary>Asking, confirming and running a catalogue action on the screen, as typed.</summary>
public sealed class ActionFlowTests
{
    private static readonly ServiceRow Stateful = new("App~Svc", "fabric:/App/Svc", "SvcType", "Stateful", "Active", HealthState.Ok);

    private static readonly ApplicationRow App = new("App", "fabric:/App", "AppType", "1.0", "Ready", HealthState.Ok);

    private static readonly PartitionRow Partition = new(PartitionId.Parse(Guid.NewGuid().ToString()), "Stateful", "Singleton", "Ready", HealthState.Ok, "3/2");

    private static readonly ReplicaRow Secondary = new("2", "_Node_1", "ActiveSecondary", "Ready", HealthState.Ok, "addr");

    private static NodeRow Node(string name, string status = "Up") => new(name, "host", "NodeType0", status, HealthState.Ok, "1", "fd:/1", false, "10.0", null);

    private static NodeInfo NodeInfo(string name, NodeStatus status = NodeStatus.Up) =>
        new(name: new NodeName(name), ipAddressOrFQDN: "10.0.0.4", type: "NodeType0", nodeStatus: status, upgradeDomain: "0", faultDomain: "fd:/0");

    private static FakeCluster Cluster() => new FakeCluster()
        .Paged("GetNodeInfoListAsync", NodeInfo("_Node_0"), NodeInfo("_Node_1"))
        .On("GetNodeInfoAsync", args => NodeInfo(args[0]!.ToString()!));

    private static Task Run<T>(TuiHarness tui, Func<Views, IEnumerable<EntityAction<T>>> actions, string id, T subject) =>
        tui.Ui(() => actions(tui.Shell.Views).Single(a => a.Id == id).Run(subject));

    [Fact]
    public void Provisioning_is_offered_on_any_folder_that_may_hold_a_package_not_yet_provisioned()
    {
        using var tui = new TuiHarness(Cluster());
        var provision = tui.Shell.Views.StoreActions().Single(a => a.Id == "store.provision");
        static StoreEntry Folder(string path, ImageStorePackage? package = null, bool lookedIn = false) =>
            new(path, path, true, null, null, null, package, lookedIn);
        var available = new ApplicationTypeRow("ShopType", "2.0.0", "Available", new Dictionary<string, string>());

        Assert.True(provision.Applies(Folder(@"Apps\ShopType_2.0.0")));
        Assert.True(provision.Applies(Folder("ShopType_3.0.0", new("ShopType_3.0.0", "ShopType_3.0.0", "ShopType", null, null), lookedIn: true)));
        Assert.False(provision.Applies(Folder("ShopType_2.0.0", new("ShopType_2.0.0", "ShopType_2.0.0", "ShopType", "2.0.0", available), lookedIn: true)));
        Assert.False(provision.Applies(Folder("Logs", lookedIn: true)));
        Assert.False(provision.Applies(Folder(@"Store\ShopType")));
        Assert.False(provision.Applies(new StoreEntry(@"Apps
otes.txt", "notes.txt", false, 12, null, null, null, false)));
    }

    [Fact]
    public async Task A_plain_confirmation_runs_on_y_with_the_options_toggled_and_logs_the_outcome()
    {
        var cluster = Cluster()
            .OnCall("MoveSecondaryReplicaAsync")
            .Paged<ReplicaInfo>(
                "GetReplicaInfoListAsync",
                new StatefulServiceReplicaInfo(
                    ReplicaStatus.Ready,
                    HealthState.Ok,
                    new NodeName("_Node_0"),
                    "addr",
                    replicaRole: ReplicaRole.ActiveSecondary,
                    replicaId: new ReplicaId(7)));
        using var tui = new TuiHarness(cluster);

        await Run(tui, v => v.ReplicaActions(Stateful, Partition), "replica.move", Secondary);
        await tui.Dialog<CommandPalette>();
        tui.Type("\r");
        var dialog = await tui.Dialog<ConfirmDialog>();
        Assert.Equal("test: Move activesecondary replica 2 from _Node_1 to a node the cluster picks", dialog.Headline);
        Assert.Equal(ConfirmRisk.Normal, dialog.Risk);
        tui.Type("i");
        tui.Type("y");

        await tui.Until(() => cluster.CallsTo("MoveSecondaryReplicaAsync").Count == 1, "the move");
        var args = cluster.CallsTo("MoveSecondaryReplicaAsync")[0];
        Assert.Null(args[2]);
        Assert.Equal(true, args[3]);
        await tui.Until(() => tui.Log.Length == 2, "the outcome in the log");
        Assert.EndsWith("\tok", tui.Log[0]);
        Assert.EndsWith("\tdone", tui.Log[1]);
    }

    [Fact]
    public async Task A_destructive_confirmation_needs_the_exact_name_and_options_take_alt()
    {
        var cluster = Cluster().OnCall("DeleteServiceAsync");
        using var tui = new TuiHarness(cluster, power: true);

        await Run(tui, v => v.ServiceActions(App), "service.delete", Stateful);
        var dialog = await tui.Dialog<ConfirmDialog>();
        Assert.Equal(ConfirmRisk.Destructive, dialog.Risk);
        Assert.Equal("fabric:/App/Svc", dialog.ConfirmText);
        // y is just a character here, not a yes.
        tui.Type("y");
        tui.Type("\r");
        tui.Type("\x7f");
        tui.Type("\u001bf");
        tui.Type("fabric:/App/Svc");
        tui.Type("\r");

        await tui.Until(() => cluster.CallsTo("DeleteServiceAsync").Count == 1, "the delete");
        Assert.Equal(["App~Svc", true], cluster.CallsTo("DeleteServiceAsync")[0].Take(2));
    }

    [Fact]
    public async Task Escape_cancels_and_nothing_is_logged()
    {
        var cluster = Cluster().OnCall("RemoveReplicaAsync");
        using var tui = new TuiHarness(cluster);

        await Run(tui, v => v.ReplicaActions(Stateful, Partition), "replica.remove", Secondary);
        await tui.Dialog<ConfirmDialog>();
        tui.Type("\x1b");

        await tui.Until(() => tui.App.TopOverlay is null, "the dialog to close");
        Assert.Empty(cluster.CallsTo("RemoveReplicaAsync"));
        Assert.Empty(tui.Log);
    }

    [Fact]
    public async Task A_choice_is_picked_from_a_list_before_the_confirmation()
    {
        using var tui = new TuiHarness(Cluster());

        await Run(tui, v => v.NodeActions(), "node.deactivate", Node("_Node_1"));
        await tui.Dialog<CommandPalette>();
        tui.Type("restart");
        tui.Type("\r");

        Assert.Equal("test: Deactivate _Node_1 (restart)", (await tui.Dialog<ConfirmDialog>()).Headline);
    }

    [Fact]
    public async Task A_number_is_asked_in_the_footer_and_must_be_whole()
    {
        using var tui = new TuiHarness(Cluster(), power: true);

        await Run(tui, v => v.NodeActions(), "node.stop", Node("_Node_1"));
        tui.Type("\x7f\x7f\x7f");
        tui.Type("ten");
        tui.Type("\r");
        tui.Type("\x7f\x7f\x7f");
        tui.Type("60");
        tui.Type("\r");

        var dialog = await tui.Dialog<ConfirmDialog>();
        Assert.Equal("test: Stop _Node_1 for 60s", dialog.Headline);
        Assert.Equal("_Node_1", dialog.ConfirmText);
    }

    [Fact]
    public async Task A_new_plan_is_picked_from_the_others_than_the_one_it_runs()
    {
        var report = new UpgradeReport("RollingForwardPending", "Monitored", "2.0.0", "UD2", "", null, "None", "", "", [], "UD1", [], [], "Manual");
        using var tui = new TuiHarness(Cluster());

        await Run(tui, v => v.UpgradeActions(), "upgrade.change-plan", new UpgradeRow("fabric:/App", "application", "App", "1.0.0", report));
        var palette = await tui.Dialog<CommandPalette>();
        tui.Type("stop on failure");
        await tui.Until(() => palette.Query == "stop on failure", "the query");
        Assert.Null(await tui.Ui(() => palette.Selected));
        tui.Type(new string('\x7f', "stop on failure".Length));
        tui.Type("\r");

        Assert.Equal("test: Switch the upgrade of fabric:/App to monitored, roll back on failure", (await tui.Dialog<ConfirmDialog>()).Headline);
    }

    [Fact]
    public async Task Nothing_that_throws_on_the_screen_ends_it()
    {
        using var tui = new TuiHarness(Cluster());

        tui.App.Post((Action)(() => throw new InvalidOperationException("boom")));

        await tui.Message("boom");
        Assert.True(await tui.Ui(() => true));
    }

    [Fact]
    public async Task Rolling_back_the_cluster_with_applications_asks_to_type_how_many_and_applications_alone_a_yes()
    {
        var report = new UpgradeReport("RollingForwardPending", "Monitored", "2.0.0", "UD2", "", null, "None", "", "", [], "UD1", [], []);
        UpgradeRow Upgrading(string kind, string name) => new(name, kind, kind == "cluster" ? null : name, "1.0.0", report);
        using var tui = new TuiHarness(Cluster());
        var rollback = await tui.Ui(() => tui.Shell.Views.UpgradeActions().Single(a => a.Id == "upgrade.rollback"));

        await tui.Ui(() => rollback.RunAll!([Upgrading("cluster", "cluster"), Upgrading("application", "fabric:/App")], null, () => { }));
        var mixed = await tui.Dialog<ConfirmDialog>();
        Assert.Equal((ConfirmRisk.Destructive, "2"), (mixed.Risk, mixed.ConfirmText));
        tui.Type("\x1b");
        await tui.Until(() => tui.App.TopOverlay is null, "the dialog to close");

        await tui.Ui(() => rollback.RunAll!([Upgrading("application", "fabric:/A"), Upgrading("application", "fabric:/B")], null, () => { }));
        Assert.Equal(ConfirmRisk.Normal, (await tui.Dialog<ConfirmDialog>()).Risk);
    }

    [Fact]
    public async Task Marked_rows_are_listed_and_a_destructive_batch_asks_to_type_how_many()
    {
        using var tui = new TuiHarness(Cluster());
        var nodes = Enumerable.Range(1, 10).Select(i => Node($"_Node_{i}")).ToList();

        var restart = await tui.Ui(() => tui.Shell.Views.NodeActions().Single(a => a.Id == "node.restart"));
        await tui.Ui(() => restart.RunAll!(nodes, "1 marked row is left out: it doesn't apply to it.", () => { }));
        var dialog = await tui.Dialog<ConfirmDialog>();
        var details = dialog.Details.Select(line => line.PlainText).ToList();

        Assert.Equal("test: Restart node: 10 marked rows", dialog.Headline);
        Assert.Equal(ConfirmRisk.Destructive, dialog.Risk);
        Assert.Equal("10", dialog.ConfirmText);
        Assert.Equal(10, details.Count);
        Assert.Equal("  Restart _Node_1", details[0]);
        Assert.Equal("  and 2 more", details[8]);
        Assert.Contains("left out", details[^1]);
        Assert.Contains("stop at the first that fails", dialog.Warning);
    }

    [Fact]
    public async Task A_batch_of_plain_changes_runs_each_on_y()
    {
        var cluster = Cluster().OnCall("EnableNodeAsync");
        using var tui = new TuiHarness(cluster);
        var started = false;

        await tui.Ui(() => tui.Shell.Views.NodeActions().Single(a => a.Id == "node.activate").RunAll!(
            [Node("_Node_0", "Disabled"), Node("_Node_1", "Disabled")],
            null,
            () => started = true));
        Assert.Equal(ConfirmRisk.Normal, (await tui.Dialog<ConfirmDialog>()).Risk);
        tui.Type("y");

        await tui.Until(() => cluster.CallsTo("EnableNodeAsync").Count == 2, "both nodes");
        Assert.True(started);
    }

    [Fact]
    public async Task Marked_nodes_restart_one_at_a_time_each_settled_before_the_next()
    {
        TuiHarness? tui = null;
        string[]? logOnSecond = null;
        var cluster = new FakeCluster()
            .OnCall("RestartNodeAsync", args => logOnSecond ??= args[0]!.ToString() == "_Node_1" ? tui!.Log : null)
            .On("GetNodeInfoAsync", args => UpSinceNow(args[0]!.ToString()!));
        using (tui = new TuiHarness(cluster))
        {
            await RestartAll(tui, "_Node_0", "_Node_1");

            var batch = await Finished(tui);
            Assert.Equal((ActivityState.Succeeded, "2 of 2 done"), (batch.State, batch.Message));
            Assert.Contains("Restart _Node_0\tdone", string.Join('\n', logOnSecond!), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_batch_stops_at_a_change_it_can_no_longer_follow_and_says_it_may_still_be_running()
    {
        FakeCluster cluster = null!;
        cluster = new FakeCluster()
            .OnCall("RestartNodeAsync")
            .On("GetNodeInfoAsync", args => cluster.CallsTo("RestartNodeAsync").Count == 0
                ? UpSinceNow(args[0]!.ToString()!)
                : throw new ServiceFabricException("… Response Error Code Forbidden"));
        using var tui = new TuiHarness(cluster);

        await RestartAll(tui, "_Node_0", "_Node_1");

        var batch = await Finished(tui);
        Assert.Equal(ActivityState.Canceled, batch.State);
        Assert.Equal("Stopped watching Restart _Node_0; it may still be running (0 of 2 done)", batch.Message);
        Assert.Single(cluster.CallsTo("RestartNodeAsync"));
    }

    [Fact]
    public async Task Resuming_marked_manual_upgrades_moves_on_once_each_is_past_its_domain_not_once_it_completes()
    {
        var resumed = new ConcurrentBag<string>();
        var cluster = new FakeCluster()
            .OnCall("ResumeApplicationUpgradeAsync", args => resumed.Add(args[0]!.ToString()!))
            .On("GetApplicationUpgradeAsync", args => resumed.Contains(args[0]!.ToString()!)
                ? Pending("2", UpgradeDomainState.Completed, UpgradeDomainState.Completed, UpgradeDomainState.Pending)
                : Pending("1", UpgradeDomainState.Completed, UpgradeDomainState.Pending, UpgradeDomainState.Pending));
        using var tui = new TuiHarness(cluster);
        var report = new UpgradeReport("RollingForwardPending", "UnmonitoredManual", "2.0.0", "1", "", null, "None", "", "", [], "", [], []);
        UpgradeRow Waiting(string app) => new(app, "application", app, "1.0.0", report);

        var resume = await tui.Ui(() => tui.Shell.Views.UpgradeActions().Single(a => a.Id == "upgrade.resume"));
        await tui.Ui(() => resume.RunAll!([Waiting("fabric:/A"), Waiting("fabric:/B")], null, () => { }));
        await tui.Dialog<ConfirmDialog>();
        tui.Type("y");

        var batch = await Finished(tui);
        Assert.Equal((ActivityState.Succeeded, "2 of 2 done"), (batch.State, batch.Message));
        Assert.Equal(["fabric:/A", "fabric:/B"], cluster.CallsTo("ResumeApplicationUpgradeAsync").Select(args => args[0]));
    }

    private static ApplicationUpgradeProgressInfo Pending(string next, params UpgradeDomainState[] domains) => new(
        upgradeDomains: [.. domains.Select((state, i) => new UpgradeDomainInfo(i.ToString(CultureInfo.InvariantCulture), state))],
        upgradeState: UpgradeState.RollingForwardPending,
        nextUpgradeDomain: next);

    private static NodeInfo UpSinceNow(string name) =>
        new(name: new NodeName(name), nodeStatus: NodeStatus.Up, instanceId: "1", nodeUpTimeInSeconds: "0");

    private static async Task RestartAll(TuiHarness tui, params string[] nodes)
    {
        var restart = await tui.Ui(() => tui.Shell.Views.NodeActions().Single(a => a.Id == "node.restart"));
        await tui.Ui(() => restart.RunAll!(nodes.Select(n => Node(n)).ToList(), null, () => { }));
        await tui.Dialog<ConfirmDialog>();
        tui.Type(nodes.Length.ToString(CultureInfo.InvariantCulture));
        tui.Type("\r");
    }

    private static async Task<ActivitySnapshot> Finished(TuiHarness tui)
    {
        await tui.Until(() => tui.Shell.Activity.Tasks.Snapshot().Any(t => t.State != ActivityState.Running), "the batch to end");
        return await tui.Ui(() => tui.Shell.Activity.Tasks.Snapshot().Single());
    }

    [Fact]
    public async Task An_action_needing_a_row_at_a_time_refuses_marked_rows()
    {
        using var tui = new TuiHarness(Cluster());

        await tui.Ui(() => tui.Shell.Views.NodeActions().Single(a => a.Id == "node.deactivate").RunAll!([Node("_Node_0"), Node("_Node_1")], null, () => { }));

        await tui.Message("that action works on one row at a time");
    }

    [Fact]
    public async Task A_form_is_reviewed_with_what_changed_and_sent_once_confirmed()
    {
        var cluster = Cluster()
            .On(
                "GetServiceDescriptionAsync",
                new StatefulServiceDescription(new ServiceName("fabric:/App/Svc"), "SvcType", new SingletonPartitionSchemeDescription(), 3, 2, true))
            .OnCall("UpdateServiceAsync");
        using var tui = new TuiHarness(cluster);
        await tui.Until(() => tui.Shell.Views.ServiceActions(App).Single(a => a.Id == "service.scale").Applies(Stateful), "the service's counts");

        await Run(tui, v => v.ServiceActions(App), "service.scale", Stateful);
        var form = await tui.Dialog<FormDialog>();
        await tui.Ui(() => form.Form.Fields.Single(f => f.Key == "count").Value = "5");
        tui.Type("\x13");

        var review = await tui.Dialog<ConfirmDialog>();
        Assert.Equal("test: Scale fabric:/App/Svc to 5 replicas (min 2)", review.Headline);
        Assert.Equal(["Target replica set size  3 → 5"], review.Details.Select(d => d.PlainText));
        tui.Type("y");
        await tui.Until(() => cluster.CallsTo("UpdateServiceAsync").Count == 1, "the update");
    }

    [Fact]
    public async Task A_form_the_catalogue_refuses_says_why_and_opens_again_with_what_was_typed()
    {
        var cluster = Cluster()
            .On(
                "GetServiceDescriptionAsync",
                new StatefulServiceDescription(new ServiceName("fabric:/App/Svc"), "SvcType", new SingletonPartitionSchemeDescription(), 3, 2, true))
            .OnCall("UpdateServiceAsync");
        using var tui = new TuiHarness(cluster);
        await tui.Until(() => tui.Shell.Views.ServiceActions(App).Single(a => a.Id == "service.scale").Applies(Stateful), "the service's counts");

        await Run(tui, v => v.ServiceActions(App), "service.scale", Stateful);
        var form = await tui.Dialog<FormDialog>();
        await tui.Ui(() => form.Form.Fields.Single(f => f.Key == "min").Value = "4");
        tui.Type("\x13");

        await tui.Message("Min replicas (4) can't be more than target replicas (3).");
        var again = await tui.Dialog<FormDialog>();
        Assert.Equal("4", again.Form.Fields.Single(f => f.Key == "min").Value);
        Assert.Empty(cluster.CallsTo("UpdateServiceAsync"));
    }

    private static readonly ApplicationRow Application = new("App", "fabric:/App", "AppType", "1.0.0", "Ready", HealthState.Ok);

    [Fact]
    public async Task Parameters_the_new_version_does_not_define_are_said_to_be_dropped()
    {
        var v1 = new ApplicationTypeInfo("AppType", "1.0.0", new Dictionary<string, string> { ["A"] = "1", ["B"] = "2" }, ApplicationTypeStatus.Available);
        var v2 = new ApplicationTypeInfo("AppType", "2.0.0", new Dictionary<string, string> { ["B"] = "2" }, ApplicationTypeStatus.Available);
        var current = new Dictionary<string, string> { ["A"] = "x" };
        var cluster = Cluster()
            .Paged("GetApplicationTypeInfoListAsync", v1, v2)
            .Paged("GetApplicationTypeInfoListByNameAsync", v1, v2)
            .On("GetApplicationInfoAsync", new ApplicationInfo("App", new ApplicationName("fabric:/App"), "AppType", "1.0.0", parameters: current))
            .Paged<ServiceInfo>("GetServiceInfoListAsync")
            .On("GetApplicationManifestAsync", new ApplicationTypeManifest("<ApplicationManifest xmlns=\"http://schemas.microsoft.com/2011/01/fabric\" />"));
        using var tui = new TuiHarness(cluster);

        await Run(tui, v => v.ApplicationActions(), "application.upgrade", Application);
        var form = await tui.Dialog<FormDialog>();
        await tui.Ui(() => form.Form.Fields.Single(f => f.Key == "version").Value = "2.0.0");
        tui.Type("\x13");

        var review = await tui.Dialog<ConfirmDialog>();
        Assert.Equal("test: Upgrade fabric:/App to 2.0.0 (monitored, roll back on failure)", review.Headline);
        Assert.Equal("Drops A (not in 2.0.0)", review.Details[^1].PlainText);
    }

    [Fact]
    public async Task A_read_only_context_refuses_before_asking_anything()
    {
        var cluster = Cluster().OnCall("RemoveReplicaAsync");
        using var tui = new TuiHarness(cluster, readOnly: true);

        await Run(tui, v => v.ReplicaActions(Stateful, Partition), "replica.remove", Secondary);

        await tui.Message("test is read-only");
        Assert.Null(await tui.Ui(() => tui.App.TopOverlay));
    }
}

public class ReportTests
{
    [Fact]
    public void Upgrade_report_reads_domains_and_the_nodes_being_upgraded()
    {
        var progress = new ApplicationUpgradeProgressInfo(
            "fabric:/App",
            "AppType",
            "2.0.0",
            [new UpgradeDomainInfo("0", UpgradeDomainState.Completed), new UpgradeDomainInfo(
                "1",
                UpgradeDomainState.InProgress), new UpgradeDomainInfo("2", UpgradeDomainState.Pending)],
            null,
            UpgradeState.RollingForwardInProgress,
            "2",
            UpgradeMode.Monitored,
            null,
            "65000",
            null,
            null,
            new CurrentUpgradeDomainProgressInfo(
                "1",
                [new NodeUpgradeProgressInfo(new NodeName("_Node_1"), NodeUpgradePhase.PreUpgradeSafetyCheck, [], "00:01:00")]),
            null,
            "2026-11-19T12:00:00Z",
            null,
            null,
            null,
            null,
            false,
            null,
            null,
            null);

        var report = UpgradeReport.From(progress);
        var text = string.Join('\n', Lines.Upgrade(report).Select(l => l.PlainText));

        Assert.True(report.InProgress);
        Assert.Equal(TimeSpan.FromSeconds(65), report.Duration);
        Assert.Contains("1  in progress", text);
        Assert.Contains("Upgrading in 1", text);
        Assert.Contains("_Node_1  PreUpgradeSafetyCheck", text);
    }

    [Fact]
    public void Cluster_settings_come_from_the_manifest_fabric_settings()
    {
        const string manifest = """
            <ClusterManifest xmlns="http://schemas.microsoft.com/2011/01/fabric" Name="Dev">
              <FabricSettings>
                <Section Name="Setup"><Parameter Name="FabricDataRoot" Value="C:\SfDevCluster\Data" /></Section>
                <Section Name="Security"><Parameter Name="ClusterCredentialType" Value="None" /><Parameter Name="Secret" Value="x" IsEncrypted="true" /></Section>
              </FabricSettings>
            </ClusterManifest>
            """;

        var sections = ClusterSettings.Parse(manifest);
        var text = string.Join('\n', Lines.Settings(sections).Select(l => l.PlainText));

        Assert.Equal(["Setup", "Security"], sections.Select(s => s.Name));
        Assert.True(sections[1].Parameters[1].IsEncrypted);
        Assert.Contains("ClusterCredentialType  None", text);
        Assert.Contains("Secret                 (encrypted)", text);
    }

    [Fact]
    public void Action_log_appends_one_tab_separated_line_per_action()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sfx-{Guid.NewGuid():N}", "actions.log");
        try
        {
            var log = new ActionLog(path);
            log.Append("local", "http://localhost:19080/", "Restart replica 1", "ok");
            log.Append("local", "http://localhost:19080/", "Remove replica 2", "failed: nope\nreally");

            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            Assert.EndsWith("\tlocal\thttp://localhost:19080/\tRemove replica 2\tfailed: nope really", lines[1]);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }
}

public class ContextModeTests
{
    [Fact]
    public void Read_only_and_power_round_trip_without_becoming_auth_options()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sfx-{Guid.NewGuid():N}", "config.toml");
        try
        {
            var store = ContextStore.Load(path);
            store.Set(new ClusterContext("prod", "https://prod", ["cert"], new AuthOptions(), ReadOnly: true));
            store.Set(new ClusterContext("dev", "localhost", [], new AuthOptions(), Power: true));
            store.Save();

            var reloaded = ContextStore.Load(path);
            Assert.True(reloaded.Find("prod")!.ReadOnly);
            Assert.True(reloaded.Find("dev")!.Power);
            Assert.Empty(reloaded.Find("prod")!.Options.Keys);
            Assert.DoesNotContain(new ClusterConnector(BuiltInAuth.Providers).Resolve(reloaded.Find("dev")!), p => p.Name != "none");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Command_line_reads_readonly_and_power_flags()
    {
        var options = Sfx.Tui.CommandLine.Parse(["localhost", "--readonly", "--power"], new HashSet<string>());

        Assert.True(options.ReadOnly);
        Assert.True(options.Power);
        Assert.Equal(["localhost"], options.Arguments);
    }
}
