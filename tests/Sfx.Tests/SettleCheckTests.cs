using System.Globalization;
using Microsoft.ServiceFabric.Common;
using Sfx.Core;
using Sfx.Core.Actions;
using static Sfx.Core.Actions.OperationPhase;

namespace Sfx.Tests;

public class SettleCheckTests
{
    private static List<ReplicaRow> Replicas(params (string Id, string Node, string Role)[] replicas) =>
        replicas.Select(r => new ReplicaRow(r.Id, r.Node, r.Role, "Ready", HealthState.Ok, "addr")).ToList();

    [Fact]
    public void A_secondary_is_moving_while_it_is_still_on_its_node()
    {
        var replicas = Replicas(("1", "_Node_0", "Primary"), ("2", "_Node_1", "ActiveSecondary"));

        Assert.Equal((Running, "Still on _Node_1."), Settle.ReplicaMove("ActiveSecondary", "2", "_Node_1", null, replicas));
    }

    [Fact]
    public void A_secondary_has_moved_once_it_is_off_its_node()
    {
        // The replacement gets a new replica id.
        var replicas = Replicas(("1", "_Node_0", "Primary"), ("7", "_Node_3", "ActiveSecondary"));

        Assert.Equal((Done, "Moved off _Node_1."), Settle.ReplicaMove("ActiveSecondary", "2", "_Node_1", null, replicas));
        Assert.Equal((Done, "On _Node_3."), Settle.ReplicaMove("ActiveSecondary", "2", "_Node_1", "_Node_3", replicas));
    }

    [Fact]
    public void A_move_to_a_node_waits_for_that_node()
    {
        var replicas = Replicas(("1", "_Node_0", "Primary"));

        Assert.Equal((Running, "Not on _Node_3 yet."), Settle.ReplicaMove("Instance", "2", "_Node_1", "_Node_3", replicas));
    }

    [Fact]
    public void A_primary_move_follows_the_role()
    {
        var before = Replicas(("1", "_Node_0", "Primary"), ("2", "_Node_1", "ActiveSecondary"));
        var after = Replicas(("1", "_Node_0", "ActiveSecondary"), ("2", "_Node_1", "Primary"));
        var none = Replicas(("1", "_Node_0", "ActiveSecondary"));

        Assert.Equal((Running, "Primary still on _Node_0."), Settle.ReplicaMove("Primary", "1", "_Node_0", null, before));
        Assert.Equal((Done, "Primary on _Node_1."), Settle.ReplicaMove("Primary", "1", "_Node_0", null, after));
        Assert.Equal((Done, "Primary on _Node_1."), Settle.ReplicaMove("Primary", "1", "_Node_0", "_Node_1", after));
        Assert.Equal((Running, "Primary still on _Node_1."), Settle.ReplicaMove("Primary", "1", "_Node_0", "_Node_2", after));
        Assert.Equal((Running, "Waiting for a new primary."), Settle.ReplicaMove("Primary", "1", "_Node_0", null, none));
    }

    [Fact]
    public void Scaling_counts_partitions_at_the_requested_size()
    {
        var partitions = new List<(string, int)> { ("Ready", 5), ("Ready", 5), ("Ready", 3) };

        Assert.Equal((Running, "2 of 3 partitions at 5 replicas."), Settle.Scale(5, partitions, stateful: true));
        Assert.Equal((Running, "2 of 3 partitions at 5 instances."), Settle.Scale(5, partitions, stateful: false));
    }

    [Fact]
    public void Scaling_is_done_when_every_ready_partition_has_the_count()
    {
        Assert.Equal((Done, "2 of 2 partitions at 3 replicas."), Settle.Scale(3, [("Ready", 3), ("Ready", 3)], stateful: true));
        Assert.Equal((Done, "1 of 1 partition at 1 instance."), Settle.Scale(1, [("Ready", 1)], stateful: false));
        Assert.Equal((Running, "0 of 1 partition at 1 replica."), Settle.Scale(1, [("Ready", 3)], stateful: true));
        Assert.Equal(Running, Settle.Scale(3, [("Ready", 3), ("Reconfiguring", 3)], stateful: true).Phase);
        Assert.Equal(Running, Settle.Scale(3, [], stateful: true).Phase);
    }

    [Fact]
    public void Scaling_to_every_node_is_neither_counted_as_placed_nor_followed()
    {
        var session = new FakeCluster().Session();
        var stateless = new Args(new Dictionary<string, string> { ["serviceId"] = "orders~Web", ["kind"] = "Stateless" });

        Assert.Equal(Running, Settle.Scale(-1, [("Ready", 2)], stateful: false).Phase);
        Assert.Null(Catalogue.ScaleFollow(session, stateless, new Args(new Dictionary<string, string> { ["count"] = "-1" })));
        Assert.NotNull(Catalogue.ScaleFollow(session, stateless, new Args(new Dictionary<string, string> { ["count"] = "2" })));
    }

    [Theory]
    [InlineData("Disabled", "Disabled", Done, "Node is Disabled.")]
    [InlineData("Disabled", "Disabling", Running, "Node is Disabling.")]
    [InlineData("Up", "Enabling", Running, "Node is Enabling.")]
    [InlineData("Down", "", Running, "Node is Unknown.")]
    public void A_node_is_done_at_the_expected_status(string expected, string actual, OperationPhase state, string detail)
    {
        Assert.Equal((state, detail), Settle.NodeStatus(expected, actual));
    }

    [Fact]
    public void A_restart_is_done_when_the_node_came_up_since()
    {
        var since = TimeSpan.FromMinutes(2);

        Assert.Equal((Done, "Node is Up again."), Settle.NodeRestart("Up", TimeSpan.FromSeconds(30), since));
        Assert.Equal((Running, "Waiting for the node to restart."), Settle.NodeRestart("Up", TimeSpan.FromDays(3), since));
        Assert.Equal((Running, "Waiting for the node to restart."), Settle.NodeRestart("Up", null, since));
        Assert.Equal((Running, "Node is Down."), Settle.NodeRestart("Down", null, since));
    }

    [Fact]
    public void An_upgrade_is_this_one_when_it_started_after_the_request()
    {
        var requested = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(Settle.IsThisUpgrade(requested.AddSeconds(1), requested));
        Assert.True(Settle.IsThisUpgrade(requested.AddSeconds(-30), requested));
        Assert.False(Settle.IsThisUpgrade(requested.AddHours(-1), requested));
        Assert.False(Settle.IsThisUpgrade(null, requested));
    }

    [Theory]
    [InlineData("RollingForwardCompleted", "None", Done, "Upgrade completed.")]
    [InlineData("RollingBackCompleted", "HealthCheck", Failed, "Rolled back: HealthCheck.")]
    [InlineData("RollingBackCompleted", "None", Failed, "Rolled back.")]
    [InlineData("Failed", "UpgradeDomainTimeout", Failed, "Failed: UpgradeDomainTimeout.")]
    [InlineData("Failed", "", Failed, "Failed.")]
    [InlineData("RollingBackInProgress", "HealthCheck", Running, "Rolling back: HealthCheck.")]
    [InlineData("RollingForwardPending", "", Running, "Waiting to be resumed into UD 2.")]
    [InlineData("RollingForwardInProgress", "", Running, "UD 1, 1 of 3 domains done.")]
    public void An_upgrade_settles_when_it_completes_or_fails(string state, string reason, OperationPhase expected, string detail)
    {
        Assert.Equal((expected, detail), Settle.UpgradeOutcome(state, reason, "1", "2", 1, 3));
    }

    [Fact]
    public void An_upgrade_says_its_domain_and_how_many_are_done()
    {
        Assert.Equal((Running, "UD -, 0 of 3 domains done."), Settle.UpgradeOutcome("RollingForwardInProgress", "", "", "0", 0, 3));
        Assert.Equal((Running, "UD 0, 0 of 1 domain done."), Settle.UpgradeOutcome("RollingForwardInProgress", "", "0", "", 0, 1));
    }

    [Fact]
    public void A_resumed_upgrade_is_done_once_it_moves_past_the_domain_not_once_it_completes()
    {
        static UpgradeReport Report(string state, string current, string next, params string[] domains) => new(
            state,
            "UnmonitoredManual",
            "2.0.0",
            next,
            "",
            null,
            "",
            "",
            "",
            [.. domains.Select((d, i) => new UpgradeDomainRow(i.ToString(CultureInfo.InvariantCulture), d))],
            current,
            [],
            []);

        Assert.Equal(
            (Running, "Waiting to be resumed into UD 1."),
            Settle.Resumed(Report("RollingForwardPending", "", "1", "Completed", "Pending", "Pending"), "1"));
        Assert.Equal(
            (Running, "UD 1, 1 of 3 domains done."),
            Settle.Resumed(Report("RollingForwardInProgress", "1", "", "Completed", "InProgress", "Pending"), "1"));
        Assert.Equal(
            (Done, "UD 1 done. Waiting to be resumed into UD 2."),
            Settle.Resumed(Report("RollingForwardPending", "", "2", "Completed", "Completed", "Pending"), "1"));
        Assert.Equal(
            (Done, "UD 1 done. UD 2, 2 of 3 domains done."),
            Settle.Resumed(Report("RollingForwardInProgress", "2", "", "Completed", "Completed", "InProgress"), "1"));
        Assert.Equal((Done, "Upgrade completed."), Settle.Resumed(Report("RollingForwardCompleted", "", ""), "1"));
        Assert.Equal((Failed, "Rolling back."), Settle.Resumed(Report("RollingBackInProgress", "1", ""), "1"));
        Assert.Equal((Running, "Waiting to be resumed into UD 1."), Settle.Resumed(Report("RollingForwardPending", "", "1"), "1"));
        Assert.Equal(Done, Settle.Resumed(Report("RollingForwardPending", "", "2"), "1").Phase);
    }

    [Theory]
    [InlineData("RollingBackCompleted", "", "", Done, "Rolled back.")]
    [InlineData("RollingBackInProgress", "", "1", Running, "Rolling back, UD 1.")]
    [InlineData("RollingBackInProgress", "", "", Running, "Rolling back.")]
    [InlineData("RollingForwardCompleted", "", "", Failed, "The upgrade completed before it could roll back.")]
    [InlineData("Failed", "Interrupted", "", Failed, "Failed: Interrupted.")]
    public void A_rollback_settles_when_it_is_back(string state, string reason, string domain, OperationPhase expected, string detail)
    {
        Assert.Equal((expected, detail), Settle.RollbackOutcome(state, reason, domain));
    }
}

public class OperationTrackingTests
{
    [Fact]
    public void Actions_with_nothing_to_wait_for_are_done_when_requested()
    {
        var session = new FakeCluster().Session();

        var operation = session.Track("partition.reset-load", "partition/1", "Reset the load of partition 1", null);

        Assert.Equal(Done, operation.Phase);
        Assert.Equal("Requested.", operation.Detail);
        Assert.Equal(operation.Started, operation.Finished);
        Assert.Equal([operation], session.GetOperations());
    }

    [Fact]
    public void Keeps_the_last_50_newest_first()
    {
        var session = new FakeCluster().Session();

        for (var i = 0; i < 55; i++)
        {
            session.Track("partition.reset-load", "partition/1", $"Reset {i}", null);
        }

        var operations = session.GetOperations();
        Assert.Equal(50, operations.Count);
        Assert.Equal("Reset 54", operations[0].Description);
        Assert.Equal("Reset 5", operations[^1].Description);
    }

    [Theory]
    [InlineData("ok", "ok")]
    [InlineData("done", "ok")]
    [InlineData("failed: Rolled back.", "failed")]
    [InlineData("Access denied.", "failed")]
    [InlineData(ActionLogEntry.StoppedWatching, "unknown")]
    public void A_logged_outcome_is_ok_failed_or_unknown_once_sfx_stopped_watching(string outcome, string result) =>
        Assert.Equal(result, new ActionLogEntry(DateTimeOffset.Now, "u", "c", "e", "a", outcome).Result);
}
