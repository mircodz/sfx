using System.Globalization;
using Microsoft.ServiceFabric.Client.Exceptions;
using Microsoft.ServiceFabric.Common;
using Microsoft.ServiceFabric.Common.Exceptions;
using Sfx.Cli;
using Sfx.Core;
using Sfx.Core.Actions;
using Sfx.Core.Auth;

namespace Sfx.Tests;

/// <summary>The runner's dry run and how a caller waits for what it started.</summary>
public sealed class ActionRunnerTests
{
    private static Args UpNode => new(new Dictionary<string, string> { ["node"] = "_Node_1", ["status"] = "Up" });

    private static Args Restart => new(new Dictionary<string, string> { ["intent"] = "Restart" });

    private static NodeInfo Node(NodeStatus status) => new(name: new NodeName("_Node_1"), nodeStatus: status);

    private static ActionSession Fast(FakeCluster cluster)
    {
        var session = cluster.Session();
        session.FirstPoll = session.PollInterval = TimeSpan.FromMilliseconds(10);
        return session;
    }

    [Fact]
    public async Task Describing_checks_like_running_but_changes_and_logs_nothing()
    {
        var cluster = new FakeCluster();
        var session = cluster.Session();
        var runner = new ActionRunner(session);

        var description = await runner.DescribeAsync("node.deactivate", UpNode, Restart, _ => { }, _ => true, default);
        var refused = await Assert.ThrowsAsync<SfxException>(() => runner.DescribeAsync("node.activate", UpNode, Restart, _ => { }, _ => true, default));

        Assert.Equal("Deactivate _Node_1 (restart)", description);
        Assert.Equal(ErrorKind.Conflict, refused.Kind);
        Assert.Empty(cluster.Calls);
        Assert.Empty(session.ReadLog(10));
        Assert.Empty(session.GetOperations());
    }

    [Fact]
    public async Task Waits_for_a_followed_change_to_finish()
    {
        var status = NodeStatus.Disabling;
        var cluster = new FakeCluster().OnCall("DisableNodeAsync", _ => status = NodeStatus.Disabled).On("GetNodeInfoAsync", _ => Node(status));
        var session = Fast(cluster);

        var started = await new ActionRunner(session).RunAsync("node.deactivate", UpNode, Restart, _ => { }, _ => true, default);
        var finished = await session.WhenFinishedAsync(started, Timeout.InfiniteTimeSpan, default);

        Assert.Equal(OperationPhase.Running, started.Phase);
        Assert.Equal((OperationPhase.Done, "Node is Disabled."), (finished.Phase, finished.Detail));
        Assert.NotNull(finished.Finished);
        Assert.Equal(["ok", "done"], session.ReadLog(10).Select(e => e.Outcome));
        Assert.Equal(finished, await session.WhenFinishedAsync(started, Timeout.InfiniteTimeSpan, default));
    }

    [Fact]
    public async Task A_change_that_takes_longer_than_the_follow_timeout_times_out()
    {
        var cluster = new FakeCluster().OnCall("DisableNodeAsync").On("GetNodeInfoAsync", _ => Node(NodeStatus.Disabling));
        var session = Fast(cluster);
        session.FollowTimeout = TimeSpan.FromMilliseconds(100);

        var started = await new ActionRunner(session).RunAsync("node.deactivate", UpNode, Restart, _ => { }, _ => true, default);
        var finished = await session.WhenFinishedAsync(started, Timeout.InfiniteTimeSpan, default);

        Assert.Equal(OperationPhase.TimedOut, finished.Phase);
        Assert.Equal("Didn't finish within 1 second; check the cluster.", finished.Detail);
    }

    [Fact]
    public async Task A_caller_that_goes_away_while_the_cluster_is_checked_changes_nothing()
    {
        using var caller = new CancellationTokenSource();
        var cluster = new FakeCluster()
            .On("GetClusterManifestAsync", new ClusterManifest("<ClusterManifest xmlns=\"http://schemas.microsoft.com/2011/01/fabric\" />"))
            .On("GetProvisionedFabricCodeVersionInfoListAsync", _ =>
            {
                caller.Cancel();
                return (IEnumerable<FabricCodeVersionInfo>)[new FabricCodeVersionInfo("10.1")];
            })
            .OnCall("StartClusterUpgradeAsync");
        var session = cluster.Session();
        var target = new Args(new Dictionary<string, string> { ["name"] = "test", ["azureManaged"] = "false" });
        var inputs = new Args(new Dictionary<string, string> { ["codeVersion"] = "10.1", ["mode"] = "monitored-rollback" });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new ActionRunner(session).RunAsync("cluster.upgrade", target, inputs, _ => { }, _ => true, caller.Token));

        Assert.Empty(cluster.CallsTo("StartClusterUpgradeAsync"));
        Assert.Empty(session.ReadLog(10));
    }

    [Fact]
    public async Task A_node_back_up_before_the_restart_request_answers_counts_as_restarted()
    {
        var back = DateTime.MaxValue;
        var cluster = new FakeCluster()
            .OnCall("RestartNodeAsync", _ =>
            {
                back = DateTime.UtcNow;
                Thread.Sleep(TimeSpan.FromSeconds(1.5));
            })
            .On("GetNodeInfoAsync", _ => new NodeInfo(
                name: new NodeName("_Node_1"),
                nodeStatus: NodeStatus.Up,
                instanceId: "7",
                nodeUpTimeInSeconds: ((long)(DateTime.UtcNow - back).TotalSeconds).ToString(CultureInfo.InvariantCulture)));
        var session = Fast(cluster);
        session.FollowTimeout = TimeSpan.FromSeconds(3);

        var started = await new ActionRunner(session).RunAsync(
            "node.restart",
            UpNode,
            new Args(new Dictionary<string, string>()),
            _ => { },
            _ => true,
            default);
        var finished = await session.WhenFinishedAsync(started, TimeSpan.FromSeconds(10), default);

        Assert.Equal((OperationPhase.Done, "Node is Up again."), (finished.Phase, finished.Detail));
    }

    [Theory]
    [InlineData("type.unprovision", "OrdersType 1.0.0 is still used by fabric:/orders. Upgrade or delete it first.")]
    [InlineData("type.create-application", "OrdersType 1.0.0 has no parameter 'Nope'.")]
    [InlineData("application.create-service", "OrdersType 1.0.0 has no service type Web.")]
    [InlineData("store.delete", "OrdersType 1.0.0 is still being provisioned from OrdersType_1.0.0; wait for it to finish.")]
    [InlineData("cluster.upgrade", "Code version 9.9 isn't provisioned in this cluster.")]
    [InlineData("node.stop", "Must be more than 0.")]
    public async Task Describing_refuses_what_running_would_without_changing_anything(string id, string refusal)
    {
        static Args Of(params (string Key, string Value)[] values) => new(values.ToDictionary(v => v.Key, v => v.Value));
        var orders = new ApplicationInfo("orders", new ApplicationName("fabric:/orders"), "OrdersType", "1.0.0");
        var type = new ApplicationTypeInfo("OrdersType", "1.0.0", new Dictionary<string, string> { ["A"] = "1" }, ApplicationTypeStatus.Provisioning);
        var cluster = new FakeCluster()
            .Paged("GetApplicationInfoListAsync", orders)
            .On("GetApplicationInfoAsync", orders)
            .Paged("GetApplicationTypeInfoListAsync", type)
            .Paged("GetApplicationTypeInfoListByNameAsync", type)
            .On("GetServiceTypeInfoListAsync", (IEnumerable<ServiceTypeInfo>)[])
            .On("GetClusterManifestAsync", new ClusterManifest("<ClusterManifest xmlns=\"http://schemas.microsoft.com/2011/01/fabric\" />"))
            .On("GetProvisionedFabricCodeVersionInfoListAsync", (IEnumerable<FabricCodeVersionInfo>)[new FabricCodeVersionInfo("10.1")]);
        var (target, inputs) = id switch
        {
            "type.unprovision" => (Of(("typeName", "OrdersType"), ("version", "1.0.0"), ("status", "Available"), ("inUse", "false")), Of()),
            "type.create-application" => (
                Of(("typeName", "OrdersType"), ("version", "1.0.0"), ("status", "Available"), ("default:A", "1")),
                Of(("name", "fabric:/new"), ("param:Nope", "1"))),
            "application.create-service" => (
                Of(("applicationId", "orders"), ("name", "fabric:/orders"), ("serviceTypes", "Web=Stateless")),
                Of(("name", "Svc"), ("type", "Web"), ("kind", "Stateless"), ("count", "1"), ("partitions", "1"), ("persisted", "no"))),
            "store.delete" => (Of(("path", "OrdersType_1.0.0"), ("name", "OrdersType_1.0.0")), Of()),
            "cluster.upgrade" => (Of(("name", "test"), ("azureManaged", "false")), Of(("codeVersion", "9.9"), ("mode", "monitored-rollback"))),
            _ => (UpNode, Of(("seconds", "0"))),
        };
        var session = cluster.Session();
        session.KnowSystemServices(new SystemServices(EventStore: false, RepairManager: false, FaultAnalysis: true));

        var refused = await Assert.ThrowsAsync<SfxException>(() => new ActionRunner(session).DescribeAsync(id, target, inputs, _ => { }, _ => true, default));

        Assert.Equal(refusal, refused.Message);
        Assert.Empty(session.ReadLog(10));
    }

    [Fact]
    public async Task A_follow_that_runs_out_logs_the_change_as_still_running_and_shows_it_as_unknown_not_failed()
    {
        var session = Fast(new FakeCluster());
        Sfx.Core.Actions.Probe probe = _ => Task.FromResult((OperationPhase.Running, "Upgrading."));

        var started = session.Track("application.upgrade", "application/orders", "Upgrade orders", probe, TimeSpan.FromMilliseconds(100));
        var finished = await session.WhenFinishedAsync(started, Timeout.InfiniteTimeSpan, default);

        Assert.Equal(OperationPhase.TimedOut, finished.Phase);
        Assert.Equal(["ok", "still running when sfx stopped watching"], session.ReadLog(10).Select(e => e.Outcome));
        Assert.Equal(["ok", "unknown"], session.ReadLog(10).Select(e => e.Result));
        Assert.Equal("unknown", Sfx.Web.OperationDto.From(finished).State);
    }

    [Theory]
    [InlineData("application.delete", "DeleteApplicationAsync", "GetApplicationInfoAsync")]
    [InlineData("service.delete", "DeleteServiceAsync", "GetServiceInfoAsync")]
    public async Task A_delete_is_followed_until_the_cluster_no_longer_has_it(string id, string delete, string get)
    {
        var looks = 0;
        object Shop() => get == "GetServiceInfoAsync"
            ? new StatelessServiceInfo("shop~Web", new ServiceName("fabric:/shop/Web"), "WebType")
            : new ApplicationInfo("shop", new ApplicationName("fabric:/shop"), "ShopType", "1.0.0");
        var cluster = new FakeCluster().OnCall(delete).On(get, _ => ++looks < 3 ? Shop() : null);
        var session = Fast(cluster);
        var target = new Args(new Dictionary<string, string> { ["applicationId"] = "shop", ["serviceId"] = "shop~Web", ["name"] = "fabric:/shop/Web" });

        var started = await new ActionRunner(session).RunAsync(id, target, new(new Dictionary<string, string>()), _ => { }, _ => true, default);
        var finished = await session.WhenFinishedAsync(started, Timeout.InfiniteTimeSpan, default);

        Assert.Equal(OperationPhase.Running, started.Phase);
        Assert.Equal((OperationPhase.Done, "Gone."), (finished.Phase, finished.Detail));
        Assert.Equal(3, looks);
    }

    [Fact]
    public void Upgrades_are_followed_for_longer_than_other_changes()
    {
        TimeSpan? For(string id) => Catalogue.Find(id)!.FollowFor;

        Assert.Equal(TimeSpan.FromHours(2), For("application.upgrade"));
        Assert.Equal(TimeSpan.FromHours(4), For("upgrade.rollback"));
        Assert.Equal(TimeSpan.FromHours(4), For("upgrade.resume"));
        Assert.Equal(TimeSpan.FromHours(4), For("cluster.upgrade"));
        Assert.Null(For("node.deactivate"));
        Assert.Equal(TimeSpan.FromMinutes(30), ActionSession.DefaultFollow);
    }

    [Fact]
    public async Task A_blip_as_time_runs_out_ends_as_timed_out()
    {
        var session = Fast(new FakeCluster());
        using var caller = new CancellationTokenSource();
        var asked = 0;
        // The second poll fails just after the time is up, the order Windows' coarse timers can produce.
        Sfx.Core.Actions.Probe probe = async ct =>
        {
            if (++asked == 1)
            {
                return (OperationPhase.Running, "Poll 1.");
            }
            await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            throw new HttpRequestException("blip");
        };

        var (phase, detail) = await session.PollAsync(probe, TimeSpan.Zero, TimeSpan.FromMilliseconds(50), _ => { }, caller.Token);

        Assert.Equal((OperationPhase.TimedOut, "Poll 1."), (phase, detail));
    }

    [Fact]
    public async Task Polling_reports_the_last_detail_on_timeout_and_stops_when_the_caller_cancels()
    {
        var session = Fast(new FakeCluster());
        var asked = 0;
        var answered = "";
        Sfx.Core.Actions.Probe probe = _ => Task.FromResult(
            ++asked == 2 ? throw new HttpRequestException("blip") : (OperationPhase.Running, answered = $"Poll {asked}."));

        var (phase, detail) = await session.PollAsync(probe, TimeSpan.Zero, TimeSpan.FromMilliseconds(100), _ => { }, default);
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        // The blip on the second poll keeps the detail before it, however the timeout falls.
        Assert.Equal(OperationPhase.TimedOut, phase);
        Assert.Equal(answered, detail);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => session.PollAsync(probe, TimeSpan.Zero, TimeSpan.FromMinutes(1), _ => { }, cancelled.Token));
    }

    [Fact]
    public async Task Polling_asks_again_after_a_blip_but_not_after_an_answer()
    {
        var session = Fast(new FakeCluster());
        var asked = 0;
        Sfx.Core.Actions.Probe Failing(Exception ex) => _ => ++asked == 1 ? throw ex : Task.FromResult((OperationPhase.Done, "Done."));

        var blip = await session.PollAsync(Failing(new HttpRequestException("blip")), TimeSpan.Zero, TimeSpan.FromMinutes(1), _ => { }, default);
        asked = 0;
        var refused = await Assert.ThrowsAsync<SfxException>(
            () => session.PollAsync(Failing(SfxException.Refused("No.")), TimeSpan.Zero, TimeSpan.FromMinutes(1), _ => { }, default));

        Assert.Equal((OperationPhase.Done, "Done."), blip);
        Assert.Equal(("No.", 1), (refused.Message, asked));
    }

    [Theory]
    [InlineData(true, "network")]
    [InlineData(true, "http")]
    [InlineData(true, "timeout")]
    [InlineData(true, "busy")]
    [InlineData(true, "too busy")]
    [InlineData(true, "internal")]
    [InlineData(true, "5xx")]
    [InlineData(true, "429")]
    [InlineData(true, "unavailable")]
    [InlineData(false, "403")]
    [InlineData(false, "invalid argument")]
    [InlineData(false, "invalid name")]
    [InlineData(false, "gone")]
    [InlineData(false, "not found")]
    [InlineData(false, "refused")]
    [InlineData(false, "credentials")]
    [InlineData(false, "sign in")]
    [InlineData(false, "ambiguous")]
    public void Everything_but_a_clearly_final_failure_is_asked_again(bool transient, string failure)
    {
        Exception ex = failure switch
        {
            "network" => new ServiceFabricRequestException("No route."),
            "http" => new HttpRequestException("Connection reset."),
            "timeout" => new TaskCanceledException("The request timed out.", new TimeoutException()),
            "busy" => new ServiceFabricException("Busy.", FabricErrorCodes.FABRIC_E_NOT_PRIMARY, false),
            // The client maps fabric codes it doesn't know, like FABRIC_E_SERVICE_TOO_BUSY, to UNKNOWN and keeps the body's message.
            "too busy" => new ServiceFabricException("The service is too busy."),
            "internal" => new ServiceFabricException("Internal failure.", FabricErrorCodes.E_FAIL, false),
            "5xx" => new ServiceFabricException("… Response Error Code ServiceUnavailable"),
            "429" => new ServiceFabricException("… Response Error Code TooManyRequests"),
            "unavailable" => SfxException.Unavailable("No answer."),
            "403" => new ServiceFabricException("… Response Error Code Forbidden"),
            "invalid argument" => new ServiceFabricException("Bad value.", FabricErrorCodes.E_INVALIDARG, false),
            "invalid name" => new ServiceFabricException("Bad name.", FabricErrorCodes.FABRIC_E_INVALID_NAME_URI, false),
            "gone" => new ServiceFabricException("Gone.", FabricErrorCodes.FABRIC_E_APPLICATION_NOT_FOUND, false),
            "not found" => SfxException.NotFound("No such node."),
            "refused" => SfxException.Refused("No."),
            "credentials" => new InvalidCredentialsException("Bad certificate."),
            "sign in" => new SignInNeedsPersonException("device code"),
            _ => CliFailure.Usage("Which one? fabric:/a and fabric:/b match."),
        };

        Assert.Equal(transient, ClusterQueries.IsTransient(ex));
    }

    [Fact]
    public async Task A_follow_that_cannot_ask_stops_watching_at_once()
    {
        var session = Fast(new FakeCluster());
        Sfx.Core.Actions.Probe probe = _ => throw SfxException.Refused("Access denied.");

        var started = session.Track("application.upgrade", "application/orders", "Upgrade orders", probe, TimeSpan.FromSeconds(1));
        var finished = await session.WhenFinishedAsync(started, Timeout.InfiniteTimeSpan, default);

        Assert.Equal((OperationPhase.TimedOut, "Stopped watching: Access denied; check the cluster."), (finished.Phase, finished.Detail));
    }

    [Fact]
    public async Task Placement_of_a_big_service_is_recounted_every_partitions_per_100_seconds()
    {
        var partitions = Enumerable.Range(0, 200)
            .Select(_ => new StatefulServicePartitionInfo(
                HealthState.Ok,
                ServicePartitionStatus.Ready,
                new SingletonPartitionInformation(new PartitionId(Guid.NewGuid())),
                targetReplicaSetSize: 3))
            .ToArray<ServicePartitionInfo>();
        var cluster = new FakeCluster().Paged("GetPartitionInfoListAsync", partitions).Paged<ReplicaInfo>("GetReplicaInfoListAsync");
        var probe = Catalogue.Placed(Fast(cluster), "orders~Counter", null, _ => Task.FromResult((3, true)));

        var first = await probe(default);
        var second = await probe(default);

        Assert.Equal(OperationPhase.Running, first.Phase);
        Assert.Equal(first, second);
        Assert.Equal(200, cluster.CallsTo("GetReplicaInfoListAsync").Count);
    }

    [Fact]
    public void The_log_marks_the_front_end_that_asked_for_it_after_the_user_keeping_six_fields()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sfx-via-{Guid.NewGuid():N}.log");
        try
        {
            new ActionLog(path).Append("dev", "http://dev/", "Restart replica 1", "ok");
            new ActionLog(path, "sfx cli").Append("dev", "http://dev/", "Restart replica 2", "ok");

            var entries = new ActionLog(path).ReadLast();
            var line = File.ReadLines(path).Last().Split('\t');

            Assert.Equal([(Environment.UserName, null), (Environment.UserName, "sfx cli")], entries.Select(e => (e.User, e.Via)));
            Assert.Equal(6, line.Length);
            Assert.Equal($"{Environment.UserName} (sfx cli)", line[1]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Tabs_and_line_breaks_in_a_field_do_not_split_the_log_record()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sfx-tabs-{Guid.NewGuid():N}.log");
        try
        {
            var written = new ActionLog(path).Append("dev", "http://dev/", "Upload /tmp/a\tb\nc to store:/x", "failed: no\r\nway");

            var read = Assert.Single(new ActionLog(path).ReadLast());

            Assert.Equal(("Upload /tmp/a b c to store:/x", "failed: no way"), (read.Action, read.Outcome));
            Assert.Equal(written, read);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
