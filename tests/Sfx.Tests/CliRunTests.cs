using System.Text.Json.Nodes;
using Microsoft.ServiceFabric.Common;
using Sfx.Cli;
using Sfx.Core;
using Sfx.Core.Actions;
using Sfx.Web;
using static Sfx.Tests.CliTests;
using StoreFile = Microsoft.ServiceFabric.Common.FileInfo;

namespace Sfx.Tests;

/// <summary>sfx run, wait and store upload/rm, over a fake cluster.</summary>
public sealed class CliRunTests : IDisposable
{
    private readonly string _scratch = Path.Combine(AppContext.BaseDirectory, "scratch", $"run-{Guid.NewGuid():N}");

    public CliRunTests() => Directory.CreateDirectory(_scratch);

    public void Dispose()
    {
        if (Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    /// <summary>A session as the CLI makes it, polling fast.</summary>
    private UiSession Session(FakeCluster cluster, bool readOnly = false)
    {
        var session = cluster.Session(readOnly, log: Path.Combine(_scratch, "actions.log"), via: "sfx cli");
        session.KnowSystemServices(new SystemServices(EventStore: false, RepairManager: false, FaultAnalysis: true));
        session.FirstPoll = session.PollInterval = TimeSpan.FromMilliseconds(10);
        return session;
    }

    private static NodeInfo Node(string name, NodeStatus status) => new(name: new NodeName(name), nodeStatus: status, healthState: HealthState.Ok);

    /// <summary>Nodes that deactivate: _Node_0 reaches <paramref name="reached"/> once asked to.</summary>
    private static FakeCluster Deactivating(NodeStatus reached, List<object?[]> calls)
    {
        var status = NodeStatus.Up;
        return Cluster()
            .OnCall("DisableNodeAsync", args =>
            {
                calls.Add(args);
                status = reached;
            })
            .On("GetNodeInfoAsync", _ => Node("_Node_0", status));
    }

    [Fact]
    public async Task Run_deactivates_a_node_with_the_intent_given_and_logs_it_as_from_the_cli()
    {
        var calls = new List<object?[]>();
        var session = Session(Deactivating(NodeStatus.Disabled, calls));

        var result = await Run(session, "run", "node.deactivate", "--arg", "intent=restart", "--yes", "node/_Node_0");

        Assert.Equal((0, ""), (result.Code, result.Error));
        Assert.Equal("Deactivate _Node_0 (restart): running.\n", result.Out);
        Assert.Equal(DeactivationIntent.Restart, ((DeactivationIntentDescription)Assert.Single(calls)[1]!).DeactivationIntent);
        var entry = session.ReadLog(10).First();
        Assert.Equal(("Deactivate _Node_0 (restart)", "ok", "sfx cli"), (entry.Action, entry.Outcome, entry.Via));
    }

    /// <summary>fabric:/orders/Counter with its one partition, its two replicas and what the detail reads around them.</summary>
    private static FakeCluster Placed() => Partitioned()
        .On("GetServiceDescriptionAsync", new StatefulServiceDescription(
            new ServiceName("fabric:/orders/Counter"),
            "CounterType",
            new SingletonPartitionSchemeDescription(),
            targetReplicaSetSize: 3,
            minReplicaSetSize: 2,
            hasPersistedState: true))
        .On("GetServiceHealthAsync", new ServiceHealth(HealthState.Ok))
        .On("GetPartitionHealthAsync", new PartitionHealth(HealthState.Ok))
        .On("GetPartitionLoadInformationAsync", new PartitionLoadInformation());

    [Fact]
    public async Task Run_moves_a_replica_to_the_node_given()
    {
        var cluster = Placed().OnCall("MoveSecondaryReplicaAsync");

        var result = await Run(Session(cluster), "run", "replica.move", $"replica/{CliTests.PartitionId}/2", "--arg", "node=_Node_0", "--yes");

        Assert.Equal((0, ""), (result.Code, result.Error));
        Assert.Equal("Move activesecondary replica 2 from _Node_1 to _Node_0: running.\n", result.Out);
        Assert.Equal(["_Node_1", "_Node_0"], cluster.CallsTo("MoveSecondaryReplicaAsync").Single()[1..3].Select(n => n!.ToString()));
    }

    [Fact]
    public async Task Run_scales_a_service()
    {
        var cluster = Placed().OnCall("UpdateServiceAsync");

        var result = await Run(Session(cluster), "run", "service.scale", "fabric:/orders/Counter", "--arg", "count=5", "--yes");

        Assert.Equal((0, ""), (result.Code, result.Error));
        Assert.Equal("Scale fabric:/orders/Counter to 5 replicas (min 2): running.\n", result.Out);
        var update = (StatefulServiceUpdateDescription)cluster.CallsTo("UpdateServiceAsync").Single()[1]!;
        Assert.Equal(5, update.TargetReplicaSetSize);
    }

    private const string Manifest = """
        <ApplicationManifest xmlns="http://schemas.microsoft.com/2011/01/fabric" ApplicationTypeName="OrdersType" ApplicationTypeVersion="2.0.0">
          <Parameters>
            <Parameter Name="Greeting" DefaultValue="hi" />
            <Parameter Name="Size" DefaultValue="3" />
            <Parameter Name="Color" DefaultValue="blue" />
          </Parameters>
        </ApplicationManifest>
        """;

    /// <summary>fabric:/orders at 1.0.0 with Greeting, Size and Color set, and 2.0.0 provisioned.</summary>
    private static FakeCluster Upgradable()
    {
        var defaults = new Dictionary<string, string> { ["Greeting"] = "hi", ["Size"] = "3", ["Color"] = "blue" };
        var colorless = new Dictionary<string, string> { ["Greeting"] = "hi", ["Size"] = "3" };
        var current = new Dictionary<string, string> { ["Greeting"] = "hey", ["Size"] = "5", ["Color"] = "red" };
        return Cluster()
            .On("GetApplicationInfoAsync", new ApplicationInfo("orders", new ApplicationName("fabric:/orders"), "OrdersType", "1.0.0", parameters: current))
            .Paged(
                "GetApplicationTypeInfoListByNameAsync",
                new ApplicationTypeInfo("OrdersType", "1.0.0", defaults, ApplicationTypeStatus.Available),
                new ApplicationTypeInfo("OrdersType", "2.0.0", defaults, ApplicationTypeStatus.Available),
                new ApplicationTypeInfo("OrdersType", "3.0.0", colorless, ApplicationTypeStatus.Available))
            .On("GetApplicationManifestAsync", new ApplicationTypeManifest(Manifest))
            .On("GetClusterManifestAsync", new ClusterManifest("<ClusterManifest xmlns=\"http://schemas.microsoft.com/2011/01/fabric\" />"))
            .On("GetApplicationUpgradeAsync", new ApplicationUpgradeProgressInfo(upgradeState: UpgradeState.RollingForwardCompleted))
            .OnCall("StartApplicationUpgradeAsync");
    }

    [Fact]
    public async Task Run_upgrades_an_application_keeping_the_parameters_not_given_unless_reset()
    {
        var cluster = Upgradable();

        var result = await Run(
            Session(cluster),
            "run",
            "application.upgrade",
            "fabric:/orders",
            "--arg",
            "version=2.0.0",
            "--arg",
            "param.Greeting=hello",
            "--reset-param",
            "Color",
            "--yes");

        Assert.Equal((0, ""), (result.Code, result.Error));
        var upgrade = (ApplicationUpgradeDescription)cluster.CallsTo("StartApplicationUpgradeAsync").Single()[1]!;
        Assert.Equal(new Dictionary<string, string> { ["Greeting"] = "hello", ["Size"] = "5" }, upgrade.Parameters);
        Assert.Equal("2.0.0", upgrade.TargetApplicationTypeVersion);
    }

    [Fact]
    public async Task Run_upgrades_an_application_with_the_policy_given()
    {
        var cluster = Upgradable();
        string[] args = ["run", "application.upgrade", "fabric:/orders", "--arg", "version=2.0.0", "--arg", "policy.upgradeTimeout=3600"];

        var dry = await Run(Session(cluster), [.. args, "--arg", "policy.forceRestart=yes", "--dry-run"]);
        var run = await Run(Session(cluster), [.. args, "--arg", "policy.forceRestart=yes", "--yes"]);

        Assert.Equal((0, "Upgrade fabric:/orders to 2.0.0 (monitored, roll back on failure), custom policy: dry-run. Nothing changed.\n"), (dry.Code, dry.Out));
        Assert.Equal(0, run.Code);
        var upgrade = (ApplicationUpgradeDescription)cluster.CallsTo("StartApplicationUpgradeAsync").Single()[1]!;
        Assert.Equal("3600000", upgrade.MonitoringPolicy.UpgradeTimeoutInMilliseconds);
        Assert.True(upgrade.ForceRestart);
    }

    [Theory]
    [InlineData("Upgrade timeout must be a whole number of seconds.", "policy.upgradeTimeout=soon")]
    [InlineData("Max unhealthy services must be a percentage from 0 to 100.", "policy.maxPercentUnhealthyServices=120")]
    [InlineData("Timeouts and health checks only apply to monitored upgrades.", "mode=unmonitored-auto", "policy.upgradeTimeout=60")]
    public async Task A_policy_the_upgrade_cannot_take_is_refused_by_a_dry_run(string error, params string[] given)
    {
        string[] args = ["run", "application.upgrade", "fabric:/orders", "--arg", "version=2.0.0", .. given.SelectMany(g => new[] { "--arg", g }), "--dry-run"];

        var result = await Run(Session(Upgradable()), args);

        Assert.Equal((2, $"sfx: {error}\n"), (result.Code, result.Error));
    }

    /// <summary>A cluster on 10.0, with 10.1 provisioned and no upgrade under way.</summary>
    private static FakeCluster ClusterOn10() => Cluster()
        .On("GetClusterVersionAsync", new ClusterVersion("10.0"))
        .On("GetClusterHealthAsync", new ClusterHealth(HealthState.Ok))
        .On("GetClusterManifestAsync", new ClusterManifest("<ClusterManifest xmlns=\"http://schemas.microsoft.com/2011/01/fabric\" Version=\"1.0\" />"))
        .On("GetProvisionedFabricCodeVersionInfoListAsync", (IEnumerable<FabricCodeVersionInfo>)[new FabricCodeVersionInfo("10.1")])
        .On("GetApplicationUpgradeAsync", new ApplicationUpgradeProgressInfo(upgradeState: UpgradeState.RollingForwardCompleted))
        .On("GetClusterUpgradeProgressAsync", new ClusterUpgradeProgressObject(upgradeState: UpgradeState.RollingForwardCompleted));

    [Fact]
    public async Task Run_upgrades_the_cluster_with_its_own_health_limits_and_refuses_an_application_s()
    {
        var cluster = ClusterOn10().OnCall("StartClusterUpgradeAsync");

        string[] upgrade = ["run", "cluster.upgrade", "cluster", "--arg", "codeVersion=10.1", "--yes", "--arg"];

        var run = await Run(Session(cluster), [.. upgrade, "policy.maxPercentUnhealthyNodes=10"]);
        var wrong = await Run(Session(cluster), [.. upgrade, "policy.maxPercentUnhealthyServices=10"]);

        Assert.Equal((0, ""), (run.Code, run.Error));
        var started = (StartClusterUpgradeDescription)cluster.CallsTo("StartClusterUpgradeAsync").Single()[0]!;
        Assert.Equal(10, started.ClusterHealthPolicy.MaxPercentUnhealthyNodes);
        Assert.Equal(2, wrong.Code);
        Assert.StartsWith("sfx: cluster.upgrade takes no policy.maxPercentUnhealthyServices; it takes ", wrong.Error);
    }

    [Theory]
    [InlineData(3, "sfx: Code version 9.9 isn't provisioned in this cluster.\n", "cluster.upgrade", "cluster", "codeVersion=9.9")]
    [InlineData(2, "sfx: Must be more than 0.\n", "node.stop", "node/_Node_0", "seconds=0")]
    public async Task A_dry_run_refuses_what_the_run_would(int code, string error, string action, string entity, string arg)
    {
        var result = await Run(Session(ClusterOn10()), "run", action, entity, "--arg", arg, "--dry-run");

        Assert.Equal((code, error), (result.Code, result.Error));
    }

    [Fact]
    public async Task Run_says_which_parameters_an_upgrade_drops_dry_or_not()
    {
        var cluster = Upgradable();

        var dry = await Run(Session(cluster), "run", "application.upgrade", "fabric:/orders", "--arg", "version=3.0.0", "--dry-run");
        var run = await Run(Session(cluster), "run", "application.upgrade", "fabric:/orders", "--arg", "version=3.0.0", "--yes");

        Assert.Equal((0, "Drops Color (not in 3.0.0)\n"), (dry.Code, dry.Error));
        Assert.Equal((0, "Drops Color (not in 3.0.0)\n"), (run.Code, run.Error));
        var upgrade = (ApplicationUpgradeDescription)cluster.CallsTo("StartApplicationUpgradeAsync").Single()[1]!;
        Assert.Equal(new Dictionary<string, string> { ["Greeting"] = "hey", ["Size"] = "5" }, upgrade.Parameters);
    }

    [Fact]
    public async Task Run_refuses_parameters_the_target_version_lacks_before_upgrading()
    {
        var cluster = Upgradable();

        var unknown = await Run(Session(cluster), "run", "application.upgrade", "fabric:/orders", "--arg", "version=2.0.0", "--arg", "param.Nope=1", "--yes");
        var missing = await Run(Session(cluster), "run", "application.upgrade", "fabric:/orders", "--arg", "version=9.0.0", "--dry-run");

        Assert.Equal((2, "sfx: Version 2.0.0 has no parameter 'Nope'.\n"), (unknown.Code, unknown.Error));
        Assert.Equal((2, "sfx: Version 9.0.0 of OrdersType isn't provisioned.\n"), (missing.Code, missing.Error));
        Assert.Empty(cluster.CallsTo("StartApplicationUpgradeAsync"));
    }

    [Fact]
    public async Task A_dry_run_describes_the_change_and_changes_and_logs_nothing()
    {
        var calls = new List<object?[]>();
        var session = Session(Deactivating(NodeStatus.Disabled, calls));

        var text = await Run(session, "run", "node.deactivate", "node/_Node_0", "--dry-run");
        var json = await Run(session, "run", "node.deactivate", "node/_Node_0", "--dry-run", "-o", "json");

        Assert.Equal((0, "Deactivate _Node_0 (pause): dry-run. Nothing changed.\n"), (text.Code, text.Out));
        Assert.Equal("dry-run", (string?)JsonNode.Parse(json.Out)!["state"]);
        Assert.Empty(calls);
        Assert.Empty(session.ReadLog(10));
        Assert.Empty(session.GetOperations());
    }

    [Fact]
    public async Task Off_a_terminal_a_change_needs_yes()
    {
        var calls = new List<object?[]>();

        var result = await Run(Session(Deactivating(NodeStatus.Disabled, calls)), "run", "node.deactivate", "node/_Node_0");

        Assert.Equal((3, "sfx: Deactivate _Node_0 (pause): pass --yes to confirm it; there's no terminal to ask.\n"), (result.Code, result.Error));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task On_a_terminal_a_change_is_asked_about_first()
    {
        var calls = new List<object?[]>();
        var cluster = Deactivating(NodeStatus.Disabled, calls);

        var yes = await Ask(Session(cluster), "y\n", "run", "node.deactivate", "node/_Node_0");
        var no = await Ask(Session(cluster), "\n", "run", "node.deactivate", "node/_Node_0");

        Assert.Equal(0, yes.Code);
        Assert.StartsWith("Pause stops placing replicas on it", yes.Error);
        Assert.EndsWith("test: Deactivate _Node_0 (pause)? [y/N] ", yes.Error);
        Assert.Equal((3, "sfx: Not confirmed; nothing changed.\n"), (no.Code, no.Error[no.Error.IndexOf("sfx:", StringComparison.Ordinal)..]));
        Assert.Single(calls);
    }

    private static readonly ImageStoreContent Logs = new([new StoreFile("1", null, null, @"Logs\x.log")], []);

    /// <summary>The image store, where Logs is gone once deleted.</summary>
    private static FakeCluster Deletable()
    {
        var deleted = false;
        return Store()
            .OnCall("DeleteImageStoreContentAsync", _ => deleted = true)
            .On("GetImageStoreContentAsync", args => (string)args[0]! == "Logs" && !deleted ? Logs : null);
    }

    [Fact]
    public async Task A_destructive_change_has_its_name_typed()
    {
        var cluster = Deletable();

        var wrong = await Ask(Session(cluster), "logs\n", "run", "store.delete", "store:/Logs");
        var typed = await Ask(Session(cluster), "Logs\n", "run", "store.delete", "store:/Logs", "--wait");
        var yes = await Run(Session(cluster), "store", "rm", "store:/Logs", "--yes");

        Assert.Equal(3, wrong.Code);
        Assert.Contains("test: Delete Logs from the image store. Type Logs to confirm: ", wrong.Error);
        Assert.Equal((0, "Delete Logs from the image store: done. Gone.\n"), (typed.Code, typed.Out));
        Assert.Equal(0, yes.Code);
        Assert.Equal(["Logs", "Logs"], cluster.CallsTo("DeleteImageStoreContentAsync").Select(a => a[0]));
    }

    [Fact]
    public async Task An_action_not_offered_on_the_entity_is_refused_saying_why()
    {
        var session = Session(Cluster());

        var kind = await Run(session, "run", "node.deactivate", "fabric:/orders", "--yes");
        var state = await Run(session, "run", "node.activate", "node/_Node_0", "--yes");
        var readOnly = await Run(Session(Cluster(), readOnly: true), "run", "node.deactivate", "node/_Node_0", "--yes");

        Assert.Equal((3, "sfx: node.deactivate acts on a node, and fabric:/orders is an application.\n"), (kind.Code, kind.Error));
        Assert.Equal(3, state.Code);
        Assert.Equal("sfx: node.activate doesn't apply to node/_Node_0 as it is now; sfx actions node/_Node_0 lists what does.\n", state.Error);
        Assert.Equal((3, "sfx: test is read-only; it changes nothing.\n"), (readOnly.Code, readOnly.Error));
    }

    [Fact]
    public async Task An_unknown_action_is_a_usage_error_naming_close_ones()
    {
        var result = await Run(null, "run", "node.reboot", "node/_Node_0");

        Assert.Equal(2, result.Code);
        Assert.False(result.Connected);
        Assert.StartsWith("sfx: No action 'node.reboot'; did you mean node.activate, node.deactivate, ", result.Error);
    }

    [Theory]
    [InlineData("--arg", "colour=red", "node.deactivate takes no colour")]
    [InlineData("--arg", "intent=nap", "intent is one of Pause, Restart, not 'nap'")]
    [InlineData("--reset-param", "Greeting", "node.deactivate has no application parameters to reset")]
    public async Task Inputs_are_checked_before_anything_runs(string option, string value, string why)
    {
        var calls = new List<object?[]>();

        var result = await Run(Session(Deactivating(NodeStatus.Disabled, calls)), "run", "node.deactivate", "node/_Node_0", option, value, "--yes");

        Assert.Equal((2, $"sfx: {why}; it takes [intent=Pause|Restart].\n"), (result.Code, result.Error));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task A_required_input_left_out_or_a_number_that_isnt_one_is_a_usage_error()
    {
        var missing = await Run(Session(Store()), "run", "type.create-application", "type/OrdersType@1.0.0", "--yes");
        var number = await Run(Session(Placed()), "run", "service.scale", "fabric:/orders/Counter", "--arg", "count=many", "--yes");

        Assert.Equal((2, "sfx: type.create-application needs name; it takes name=<text>.\n"), (missing.Code, missing.Error));
        Assert.Equal((2, "sfx: count is a whole number, not 'many'; it takes [count=<number>] [min=<number>].\n"), (number.Code, number.Error));
    }

    [Fact]
    public async Task Inputs_come_from_a_file_with_the_keys_actions_lists()
    {
        var calls = new List<object?[]>();
        var file = Path.Combine(_scratch, "args.json");
        await File.WriteAllTextAsync(file, """{ "intent": "Restart" }""");

        var result = await Run(Session(Deactivating(NodeStatus.Disabled, calls)), "run", "node.deactivate", "node/_Node_0", "--args-file", file, "--yes");

        Assert.Equal(0, result.Code);
        Assert.Equal(DeactivationIntent.Restart, ((DeactivationIntentDescription)Assert.Single(calls)[1]!).DeactivationIntent);
    }

    [Fact]
    public async Task Wait_follows_the_change_until_it_is_done()
    {
        var session = Session(Deactivating(NodeStatus.Disabled, []));

        var result = await Run(session, "run", "node.deactivate", "node/_Node_0", "--yes", "--wait", "-o", "json");

        Assert.Equal((0, ""), (result.Code, result.Error));
        var json = JsonNode.Parse(result.Out)!.AsObject();
        Assert.Equal(["action", "entity", "context", "description", "state", "detail", "started", "finished"], json.Select(p => p.Key));
        Assert.Equal("node.deactivate", (string?)json["action"]);
        Assert.Equal("node/_Node_0", (string?)json["entity"]);
        Assert.Equal("done", (string?)json["state"]);
        Assert.Equal("Node is Disabled.", (string?)json["detail"]);
        Assert.NotNull(json["finished"]);
        Assert.Equal(["ok", "done"], session.ReadLog(10).Select(e => e.Outcome));
    }

    [Fact]
    public async Task Wait_exits_4_when_the_change_takes_longer_and_logs_no_failure()
    {
        var session = Session(Deactivating(NodeStatus.Disabling, []));

        var result = await Run(session, "run", "node.deactivate", "node/_Node_0", "--yes", "--wait", "1s", "-o", "json");

        Assert.Equal(4, result.Code);
        Assert.Equal("timed-out", (string?)JsonNode.Parse(result.Out)!["state"]);
        Assert.Equal("{\"error\":\"Deactivate _Node_0 (pause): not done within 1s; it may still be going on.\"}\n", result.Error);
        Assert.Equal(["ok"], session.ReadLog(10).Select(e => e.Outcome));
        Assert.Equal(OperationPhase.Running, session.GetOperations().Single().Phase);
    }

    [Fact]
    public async Task Wait_says_why_it_stopped_watching_when_the_follow_gives_up_early()
    {
        var calls = new List<object?[]>();
        var session = Session(Deactivating(NodeStatus.Disabled, calls).Throws(
            "GetNodeInfoAsync",
            new Microsoft.ServiceFabric.Common.Exceptions.ServiceFabricException("Invalid argument.", FabricErrorCodes.E_INVALIDARG, false)));

        var result = await Run(session, "run", "node.deactivate", "node/_Node_0", "--yes", "--wait", "1h");

        Assert.Equal(4, result.Code);
        Assert.Equal("sfx: Deactivate _Node_0 (pause): timed-out. Stopped watching: Invalid argument; check the cluster.\n", result.Error);
    }

    [Fact]
    public async Task Wait_does_not_take_the_upgrade_reported_before_the_change_for_the_one_it_started()
    {
        var earlier = new ApplicationUpgradeProgressInfo(
            targetApplicationTypeVersion: "2.0.0",
            upgradeState: UpgradeState.RollingForwardCompleted,
            startTimestampUtc: DateTime.UtcNow.AddSeconds(-30).ToString("o"));
        var cluster = Upgradable().On("GetApplicationUpgradeAsync", earlier);

        var result = await Run(Session(cluster), "run", "application.upgrade", "fabric:/orders", "--arg", "version=2.0.0", "--yes", "--wait", "1s");

        Assert.Equal(4, result.Code);
        Assert.Single(cluster.CallsTo("StartApplicationUpgradeAsync"));
    }

    [Fact]
    public async Task Wait_exits_1_when_the_change_fails()
    {
        var cluster = Upgradable().On("GetApplicationUpgradeAsync", _ => new ApplicationUpgradeProgressInfo(
            targetApplicationTypeVersion: "2.0.0",
            upgradeState: UpgradeState.RollingBackCompleted,
            startTimestampUtc: DateTime.UtcNow.AddMinutes(1).ToString("o"),
            failureReason: FailureReason.HealthCheck));

        var result = await Run(Session(cluster), "run", "application.upgrade", "fabric:/orders", "--arg", "version=2.0.0", "--yes", "--wait");

        Assert.Equal((1, ""), (result.Code, result.Out));
        Assert.StartsWith("sfx: Upgrade fabric:/orders to 2.0.0", result.Error);
        Assert.EndsWith(": failed. Rolled back: HealthCheck.\n", result.Error);
    }

    [Fact]
    public async Task Wait_healthy_returns_once_it_is_and_exits_4_when_it_never_is()
    {
        var session = Session(Cluster());

        var healthy = await Run(session, "wait", "fabric:/orders", "--healthy");
        var warning = await Run(session, "wait", "--healthy", "node/_Node_1", "--timeout", "1s");

        Assert.Equal((0, "fabric:/orders: Healthy.\n"), (healthy.Code, healthy.Out));
        Assert.Equal((4, "sfx: node/_Node_1: not healthy after 1s (Warning).\n"), (warning.Code, warning.Error));
    }

    [Fact]
    public async Task Wait_timeout_counts_the_time_spent_finding_the_entity()
    {
        var cluster = Cluster().On("GetApplicationInfoAsync", _ =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(1.5));
            return Orders;
        });

        var result = await Run(Session(cluster), "wait", "fabric:/orders", "--healthy", "--timeout", "1s");

        Assert.Equal(4, result.Code);
        Assert.StartsWith("sfx: fabric:/orders: not healthy after 1s", result.Error);
    }

    [Fact]
    public async Task Wait_gone_for_a_code_package_asks_its_node_and_waits_out_one_that_is_down()
    {
        var asked = 0;
        var node = new NodeInfo(name: new NodeName("_Node_0"), nodeStatus: NodeStatus.Down);
        var cluster = Cluster()
            .On("GetNodeInfoAsync", _ => ++asked == 1 ? node : new NodeInfo(name: new NodeName("_Node_0"), nodeStatus: NodeStatus.Up))
            .On("GetDeployedCodePackageInfoListAsync", _ => asked < 3 ? new[] { new DeployedCodePackageInfo(name: "Code") } : []);

        var result = await Run(Session(cluster), "wait", "codepackage/_Node_0/orders/CounterPkg/Code", "--gone");

        Assert.Equal((0, "codepackage/_Node_0/orders/CounterPkg/Code: Gone.\n"), (result.Code, result.Out));
        Assert.Equal(3, asked);
        Assert.Equal(2, cluster.CallsTo("GetDeployedCodePackageInfoListAsync").Count);
    }

    [Fact]
    public async Task Wait_gone_returns_once_the_cluster_no_longer_has_it()
    {
        var asked = 0;
        var cluster = Cluster().On("GetApplicationInfoAsync", _ => ++asked < 3 ? Orders : null);

        var result = await Run(Session(cluster), "wait", "fabric:/orders", "--gone");

        Assert.Equal((0, "fabric:/orders: Gone.\n"), (result.Code, result.Out));
        Assert.Equal(3, asked);
    }

    [Fact]
    public async Task Wait_placed_refuses_an_instance_on_every_node_which_it_cannot_count()
    {
        var cluster = Placed().On(
            "GetServiceDescriptionAsync",
            new StatelessServiceDescription(new ServiceName("fabric:/orders/Counter"), "CounterType", new SingletonPartitionSchemeDescription(), -1));

        var result = await Run(Session(cluster), "wait", "fabric:/orders/Counter", "--placed", "--timeout", "1s");

        Assert.Equal(
            (2, "sfx: An instance on every node (-1) can't be counted as placed; wait for the service to be healthy instead.\n"),
            (result.Code, result.Error));
    }

    [Fact]
    public async Task Wait_gone_counts_a_store_path_gone_with_its_folder()
    {
        var cluster = Store().On("GetImageStoreContentAsync", _ => null);

        var result = await Run(Session(cluster), "wait", "store:/Logs/x.log", "--gone", "--timeout", "1s");

        Assert.Equal((0, "store:/Logs/x.log: Gone.\n"), (result.Code, result.Out));
    }

    [Fact]
    public async Task Wait_gone_for_an_ambiguous_name_is_a_usage_error_not_a_wait()
    {
        var result = await Run(Session(Cluster()), "wait", "Counter", "--gone", "--timeout", "1s");

        Assert.Equal(2, result.Code);
        Assert.Equal("sfx: 'Counter' could be any of fabric:/orders/Counter, fabric:/shop/orders/Counter; give the full name.\n", result.Error);
    }

    private static readonly DateTime LongAgo = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    /// <summary>An upgrade of fabric:/orders to 2.0.0 that started <paramref name="started"/> (default: long ago).</summary>
    [Fact]
    public async Task Changing_an_upgrade_plan_needs_the_plan()
    {
        var calls = new List<object?[]>();
        var cluster = Upgradable()
            .On("GetApplicationUpgradeAsync", Upgrade(UpgradeState.RollingForwardInProgress))
            .On("UpdateApplicationUpgradeAsync", args =>
            {
                calls.Add(args);
                return null;
            });

        var result = await Run(Session(cluster), "run", "upgrade.change-plan", "upgrade/fabric:/orders", "--yes");

        Assert.Equal(2, result.Code);
        Assert.StartsWith("sfx: upgrade.change-plan needs plan; it takes plan=", result.Error);
        Assert.Empty(calls);
    }

    private static ApplicationUpgradeProgressInfo Upgrade(UpgradeState state, DateTime? started = null) =>
        new(
            targetApplicationTypeVersion: "2.0.0",
            upgradeState: state,
            nextUpgradeDomain: "UD1",
            startTimestampUtc: (started ?? LongAgo).ToString("o"),
            failureReason: FailureReason.HealthCheck);

    /// <summary>Answers with each report in turn, then the last one.</summary>
    private static FakeCluster Upgrades(params ApplicationUpgradeProgressInfo[] reports)
    {
        var left = new Queue<ApplicationUpgradeProgressInfo>(reports);
        return Cluster().On("GetApplicationUpgradeAsync", _ => left.Count > 1 ? left.Dequeue() : left.Peek());
    }

    [Fact]
    public async Task Wait_upgraded_follows_the_upgrade_in_progress_and_exits_1_when_one_just_started_rolled_back()
    {
        var done = Upgrades(Upgrade(UpgradeState.RollingForwardInProgress), Upgrade(UpgradeState.RollingForwardCompleted));
        var rolledBack = Upgrades(Upgrade(UpgradeState.RollingBackCompleted, DateTime.UtcNow));

        var completed = await Run(Session(done), "wait", "upgrade/fabric:/orders", "--upgraded");
        var failed = await Run(Session(rolledBack), "wait", "fabric:/orders", "--upgraded");

        Assert.Equal((0, "upgrade/fabric:/orders: Upgrade completed.\n"), (completed.Code, completed.Out));
        Assert.Equal((1, "sfx: fabric:/orders: Rolled back: HealthCheck.\n"), (failed.Code, failed.Error));
    }

    [Fact]
    public async Task Wait_upgraded_ignores_an_upgrade_that_ended_before_and_waits_for_the_one_starting()
    {
        var afterCompleted = Upgrades(
            Upgrade(UpgradeState.RollingForwardCompleted),
            Upgrade(UpgradeState.RollingForwardCompleted),
            Upgrade(UpgradeState.RollingForwardInProgress, DateTime.UtcNow),
            Upgrade(UpgradeState.RollingForwardCompleted, DateTime.UtcNow));
        var afterRollback = Upgrades(Upgrade(UpgradeState.RollingBackCompleted), Upgrade(UpgradeState.RollingForwardCompleted, DateTime.UtcNow));

        var completed = await Run(Session(afterCompleted), "wait", "fabric:/orders", "--upgraded");
        var rolledBack = await Run(Session(afterRollback), "wait", "fabric:/orders", "--upgraded");
        var none = await Run(Session(Upgrades(Upgrade(UpgradeState.RollingBackCompleted))), "wait", "fabric:/orders", "--upgraded", "--timeout", "1s");

        Assert.Equal((0, "fabric:/orders: Upgrade completed.\n"), (completed.Code, completed.Out));
        Assert.Equal(4, afterCompleted.CallsTo("GetApplicationUpgradeAsync").Count);
        Assert.Equal((0, "fabric:/orders: Upgrade completed.\n"), (rolledBack.Code, rolledBack.Out));
        Assert.Equal((4, "sfx: fabric:/orders: not upgraded after 1s (Waiting for the upgrade to start).\n"), (none.Code, none.Error));
    }

    [Fact]
    public async Task Wait_placed_returns_once_every_partition_has_its_target_count_ready()
    {
        var replicas = new List<ReplicaInfo> { Replica(1, "_Node_0", ReplicaRole.Primary), Replica(2, "_Node_1", ReplicaRole.ActiveSecondary) };
        var asked = 0;
        var cluster = Placed().On("GetReplicaInfoListAsync", _ =>
        {
            if (++asked == 3)
            {
                replicas.Add(Replica(3, "_Node_2", ReplicaRole.ActiveSecondary));
            }
            return new PagedData<ReplicaInfo>(new ContinuationToken(""), [.. replicas]);
        });

        var service = await Run(Session(cluster), "wait", "fabric:/orders/Counter", "--placed");
        var partition = await Run(Session(cluster), "wait", $"partition/{CliTests.PartitionId}", "--placed");

        Assert.Equal((0, ""), (service.Code, service.Error));
        Assert.StartsWith("fabric:/orders/Counter: ", service.Out);
        Assert.Equal(0, partition.Code);
    }

    private static StatefulServiceReplicaInfo Replica(long id, string node, ReplicaRole role) =>
        new(ReplicaStatus.Ready, HealthState.Ok, new NodeName(node), $"addr{id}", replicaRole: role, replicaId: new ReplicaId(id));

    [Theory]
    [InlineData("Wait for what? Give --healthy, --upgraded, --placed or --gone.", "wait", "fabric:/orders")]
    [InlineData("--healthy or --gone: sfx wait waits for one condition.", "wait", "fabric:/orders", "--healthy", "--gone")]
    [InlineData("Only a service or a partition is placed, and node/_Node_0 is neither.", "wait", "node/_Node_0", "--placed")]
    [InlineData("--timeout expects a time like 90s, 10m or 2h, got 'soon'.", "wait", "fabric:/orders", "--gone", "--timeout", "soon")]
    [InlineData("--timeout waits 7d at most, not '8d'.", "wait", "fabric:/orders", "--gone", "--timeout", "8d")]
    [InlineData("--wait waits 7d at most, not '50d'.", "run", "node.activate", "node/_Node_0", "--wait", "50d")]
    [InlineData("--wait waits 7d at most, not '99999999999999d'.", "run", "node.activate", "node/_Node_0", "--wait=99999999999999d")]
    public async Task Wait_and_time_usage_errors_exit_2(string error, params string[] args)
    {
        var result = await Run(Session(Cluster()), args);

        Assert.Equal((2, $"sfx: {error}\n"), (result.Code, result.Error));
    }

    [Fact]
    public async Task Store_upload_copies_a_local_folder_and_logs_it()
    {
        var package = Directory.CreateDirectory(Path.Combine(_scratch, "OrdersPkg"));
        await File.WriteAllTextAsync(Path.Combine(package.FullName, "ApplicationManifest.xml"), "<ApplicationManifest />");
        var cluster = Store().OnCall("UploadFileAsync");
        var session = Session(cluster);

        var dry = await Run(session, "store", "upload", package.FullName, "--dry-run");
        var result = await Run(session, "store", "upload", package.FullName, "store:/Orders/1.0", "--yes");

        Assert.Equal((0, $"Upload {package.FullName} to store:/OrdersPkg: dry-run. Nothing changed.\n"), (dry.Code, dry.Out));
        Assert.Equal((0, $"Upload {package.FullName} to store:/Orders/1.0: done. Uploaded to Orders/1.0.\n"), (result.Code, result.Out));
        Assert.Contains(cluster.CallsTo("UploadFileAsync"), a => (string?)a[1] == "Orders/1.0/ApplicationManifest.xml");
        Assert.Equal(
            [($"Upload {package.FullName} to store:/Orders/1.0", "ok"), ($"Upload {package.FullName} to store:/Orders/1.0", "done")],
            session.ReadLog(10).Select(e => (e.Action, e.Outcome)));
    }

    [Theory]
    [InlineData("conflict", 3, "sfx: The share is read-only.\n", "failed: The share is read-only.")]
    [InlineData("timeout", 4, "sfx: the cluster didn't answer: ", "failed: The upload failed: ")]
    public async Task A_failed_upload_is_logged_and_exits_with_what_its_failure_means(string failure, int code, string error, string outcome)
    {
        var package = Directory.CreateDirectory(Path.Combine(_scratch, "OrdersPkg"));
        await File.WriteAllTextAsync(Path.Combine(package.FullName, "ApplicationManifest.xml"), "<ApplicationManifest />");
        Exception thrown = failure == "conflict" ? SfxException.Conflict("The share is read-only.") : new TimeoutException("No answer.");
        var session = Session(Store().Throws("UploadFileAsync", thrown));

        var result = await Run(session, "store", "upload", package.FullName, "--yes");

        Assert.Equal(code, result.Code);
        Assert.StartsWith(error, result.Error);
        Assert.StartsWith(outcome, session.ReadLog(1).Single().Outcome);
    }

    [Fact]
    public async Task Store_upload_dry_run_refuses_a_file_share_this_machine_cannot_reach()
    {
        var package = Directory.CreateDirectory(Path.Combine(_scratch, "OrdersPkg"));
        var share = Path.Combine(_scratch, "missing-share");
        var cluster = Store().On("GetImageStoreConnectionStringAsync", "file:" + share).OnCall("UploadFileAsync");

        var result = await Run(Session(cluster), "store", "upload", package.FullName, "--dry-run");

        Assert.Equal((3, $"sfx: This cluster keeps packages in a file share ({share}) that this machine can't reach.\n"), (result.Code, result.Error));
        Assert.Empty(cluster.CallsTo("UploadFileAsync"));
    }

    [Fact]
    public async Task Store_upload_refuses_a_folder_named_as_a_reserved_store_path_before_anything()
    {
        var store = Directory.CreateDirectory(Path.Combine(_scratch, "Store")).FullName;

        var result = await Run(Session(Store()), "store", "upload", store, "--dry-run");

        Assert.Equal((2, "sfx: Store is reserved for the cluster's own copies; upload somewhere else.\n"), (result.Code, result.Error));
        Assert.False(result.Connected);
    }

    [Fact]
    public async Task Store_rm_is_run_store_delete()
    {
        var result = await Run(Session(Deletable()), "store", "rm", "Logs", "--yes", "-o", "json");

        Assert.Equal(0, result.Code);
        var json = JsonNode.Parse(result.Out)!;
        Assert.Equal(("store.delete", "store:/Logs", "running"), ((string?)json["action"], (string?)json["entity"], (string?)json["state"]));
    }

    [Fact]
    public async Task Actions_lists_inputs_as_run_takes_them()
    {
        var node = await Run(Session(Cluster()), "actions", "node/_Node_0");
        var app = await Run(Session(Upgradable()), "actions", "fabric:/orders");

        Assert.Contains("[intent=Pause|Restart]", node.Out);
        Assert.Contains("[version=<version>] [mode=monitored-rollback|monitored-manual|unmonitored-auto|unmonitored-manual]", app.Out);
        Assert.Contains("[param.<name>=<value>]", app.Out);
        Assert.Contains("[policy.upgradeTimeout=<seconds>]", app.Out);
        Assert.Contains("[policy.forceRestart=true|false]", app.Out);
        Assert.Contains("[policy.maxPercentUnhealthyServices=<percent>]", app.Out);
        Assert.DoesNotContain("policy.maxPercentUnhealthyNodes", app.Out);
    }

    [Fact]
    public async Task A_cluster_with_no_upgrade_to_report_still_offers_one()
    {
        var cluster = ClusterOn10().Throws(
            "GetClusterUpgradeProgressAsync",
            new Microsoft.ServiceFabric.Common.Exceptions.ServiceFabricException("No upgrade yet.", FabricErrorCodes.FABRIC_E_FABRIC_VERSION_NOT_FOUND, false));

        var result = await Run(Session(cluster), "actions", "cluster");

        Assert.Equal((0, ""), (result.Code, result.Error));
        Assert.Contains("cluster.upgrade ", result.Out);
        Assert.DoesNotContain("upgrade.rollback ", result.Out);
    }

    [Fact]
    public void Application_parameters_are_matched_by_their_exact_case()
    {
        var create = new ActionDto(
            "type.create-application",
            "Create application",
            "confirm",
            null,
            null,
            new Dictionary<string, string>(),
            [new("param:Foo", "Foo", "text", Default: "a"), new("param:foo", "foo", "text", Default: "b")],
            "",
            Form: true);

        var args = RunInputs.For(create, new Dictionary<string, string> { ["param:foo"] = "changed" });

        Assert.Equal(("a", "changed"), (args["param:Foo"], args["param:foo"]));
    }

    [Theory]
    [InlineData(new[] { "run", "a", "--wait", "e" }, 600, new[] { "run", "a", "e" })]
    [InlineData(new[] { "run", "a", "--wait", "90s", "e" }, 90, new[] { "run", "a", "e" })]
    [InlineData(new[] { "run", "a", "e", "--wait=2h" }, 7200, new[] { "run", "a", "e" })]
    [InlineData(new[] { "run", "a", "e", "--wait", "7d" }, 604800, new[] { "run", "a", "e" })]
    public void Wait_takes_a_time_only_when_one_follows(string[] args, int seconds, string[] rest)
    {
        var (options, left) = CliOptions.Split(args);

        Assert.Equal(TimeSpan.FromSeconds(seconds), options.Wait);
        Assert.Equal(rest, left);
    }

    [Fact]
    public void Code_packages_and_upgrades_are_named_like_the_rest()
    {
        var code = Assert.IsType<EntityRef.CodePackage>(EntityRef.Parse("codepackage/_Node_0/shop/orders/CounterPkg/Code"));

        Assert.Equal(("_Node_0", "fabric:/shop/orders", "CounterPkg", "Code"), (code.NodeName, code.App.Name, code.ServicePackage, code.Name));
        Assert.IsType<EntityRef.Cluster>(Assert.IsType<EntityRef.Upgrade>(EntityRef.Parse("upgrade/cluster")).Of);
        Assert.Equal("fabric:/orders", Assert.IsType<EntityRef.Named>(Assert.IsType<EntityRef.Upgrade>(EntityRef.Parse("upgrade/fabric:/orders")).Of).Name);
        Assert.Equal(2, Assert.Throws<CliFailure>(() => EntityRef.Parse("codepackage/_Node_0/CounterPkg/Code")).Code);
        Assert.Equal(2, Assert.Throws<CliFailure>(() => EntityRef.Parse("upgrade/node/_Node_0")).Code);
    }

    [Fact]
    public async Task An_upgrade_is_described_and_offers_its_actions()
    {
        var cluster = Upgradable().On("GetApplicationUpgradeAsync", Upgrade(UpgradeState.RollingForwardPending)).OnCall("ResumeApplicationUpgradeAsync");
        var session = Session(cluster);

        var describe = await Run(session, "describe", "upgrade/fabric:/orders");
        var actions = await Run(session, "actions", "upgrade/fabric:/orders");
        var resume = await Run(session, "run", "upgrade.resume", "upgrade/fabric:/orders", "--yes");

        Assert.Contains("Version:  1.0.0 -> 2.0.0\nMode:     UnmonitoredAuto\nState:    RollingForwardPending\n", describe.Out);
        Assert.Contains("upgrade.resume ", actions.Out);
        Assert.Contains("upgrade.rollback ", actions.Out);
        Assert.Equal((0, ""), (resume.Code, resume.Error));
        Assert.Equal("UD1", ((ResumeApplicationUpgradeDescription)cluster.CallsTo("ResumeApplicationUpgradeAsync").Single()[1]!).UpgradeDomainName);
    }
}
