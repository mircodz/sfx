using static Sfx.Core.Actions.OperationPhase;

namespace Sfx.Core.Actions;

/// <summary>Whether a change the cluster accepted has been carried out. Each check takes data already fetched, so they stay easy to test.</summary>
public static class Settle
{
    /// <summary>How far the cluster's clock may be behind ours before an upgrade it started for us looks older than the request.</summary>
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    /// <summary>A replica or instance moved off <paramref name="fromNode"/> (to <paramref name="toNode"/>, if one was asked for).</summary>
    public static (OperationPhase Phase, string Detail) ReplicaMove(
        string role,
        string replicaId,
        string fromNode,
        string? toNode,
        IReadOnlyList<ReplicaRow> replicas)
    {
        // Moving a primary swaps roles with a secondary, so its replica id may change: follow the role instead.
        if (role == "Primary")
        {
            if (replicas.FirstOrDefault(r => r.Role == "Primary") is not { } primary)
            {
                return (Running, "Waiting for a new primary.");
            }
            var moved = toNode is null ? primary.NodeName != fromNode : primary.NodeName == toNode;
            return moved ? (Done, $"Primary on {primary.NodeName}.") : (Running, $"Primary still on {primary.NodeName}.");
        }

        if (replicas.Any(r => r.Id == replicaId && r.NodeName == fromNode))
        {
            return (Running, $"Still on {fromNode}.");
        }
        if (toNode is not null && !replicas.Any(r => r.NodeName == toNode))
        {
            return (Running, $"Not on {toNode} yet.");
        }
        return (Done, toNode is null ? $"Moved off {fromNode}." : $"On {toNode}.");
    }

    /// <summary>Every partition has the requested number of ready replicas or instances.</summary>
    /// <param name="requested">The target count; -1 (an instance on every node) can't be counted, so it never is.</param>
    /// <param name="partitions">Per partition: its status and how many of its replicas or instances are ready.</param>
    public static (OperationPhase Phase, string Detail) Scale(int requested, IReadOnlyList<(string Status, int Ready)> partitions, bool stateful)
    {
        var at = AtScale(requested, partitions);
        var detail = $"{at} of {Catalogue.Count(partitions.Count, "partition")} at {Catalogue.Count(requested, stateful ? "replica" : "instance")}.";
        return partitions.Count > 0 && at == partitions.Count ? (Done, detail) : (Running, detail);
    }

    /// <summary>How many of <paramref name="partitions"/> are ready with the <paramref name="requested"/> count.</summary>
    public static int AtScale(int requested, IReadOnlyList<(string Status, int Ready)> partitions) =>
        partitions.Count(p => p.Status == "Ready" && p.Ready == requested);

    /// <summary>A node reached <paramref name="expected"/> (Up, Down or Disabled).</summary>
    public static (OperationPhase Phase, string Detail) NodeStatus(string expected, string actual) =>
        actual == expected ? (Done, $"Node is {actual}.") : (Running, $"Node is {(actual.Length > 0 ? actual : "Unknown")}.");

    /// <summary>A node is up again, and has been up for less time than since the restart was asked for.</summary>
    public static (OperationPhase Phase, string Detail) NodeRestart(string status, TimeSpan? uptime, TimeSpan sinceRequested)
    {
        if (status != "Up")
        {
            return (Running, $"Node is {(status.Length > 0 ? status : "Unknown")}.");
        }
        return uptime is { } up && up < sinceRequested ? (Done, "Node is Up again.") : (Running, "Waiting for the node to restart.");
    }

    /// <summary>Whether the reported upgrade is the one the operation started, not an earlier one.</summary>
    public static bool IsThisUpgrade(DateTime? upgradeStartedUtc, DateTime operationStartedUtc) =>
        upgradeStartedUtc is { } at && at >= operationStartedUtc - ClockSkew;

    /// <summary>The upgrade started at <paramref name="started"/>, once the cluster reports it (<paramref name="matches"/> the request).</summary>
    public static (OperationPhase Phase, string Detail) UpgradeSince(UpgradeReport report, bool matches, DateTime started) =>
        matches && IsThisUpgrade(new UpgradeRow("", "", null, "", report).StartedUtc, started)
            ? UpgradeOutcome(report)
            : (Running, "Waiting for the upgrade to start.");

    /// <summary>An upgrade going forward: done when it completes, failed when it rolls back or fails.</summary>
    public static (OperationPhase Phase, string Detail) UpgradeOutcome(
        string state,
        string failureReason,
        string currentDomain,
        string nextDomain,
        int domainsDone,
        int domains) => state switch
    {
        "RollingForwardCompleted" => (Done, "Upgrade completed."),
        "RollingBackCompleted" => (Failed, Reason("Rolled back", failureReason)),
        "RollingBackInProgress" => (Running, Reason("Rolling back", failureReason)),
        "Failed" => (Failed, Reason("Failed", failureReason)),
        "RollingForwardPending" => (Running, $"Waiting to be resumed into UD {nextDomain}."),
        _ => (Running, $"UD {(currentDomain.Length > 0 ? currentDomain : "-")}, {domainsDone} of {Catalogue.Count(domains, "domain")} done."),
    };

    /// <summary>An upgrade going forward, as its report says.</summary>
    public static (OperationPhase Phase, string Detail) UpgradeOutcome(UpgradeReport report) =>
        UpgradeOutcome(
            report.State,
            report.FailureReason,
            report.CurrentDomain,
            report.NextDomain,
            report.Domains.Count(d => d.State == "Completed"),
            report.Domains.Count);

    /// <summary>
    /// A manual upgrade resumed into <paramref name="domain"/>: done once it has moved past that domain (a later one, or
    /// completed), as it then waits to be resumed again; failed when it rolls back or fails.
    /// </summary>
    public static (OperationPhase Phase, string Detail) Resumed(UpgradeReport report, string domain)
    {
        var outcome = UpgradeOutcome(report);
        return report.State switch
        {
            "RollingBackInProgress" => (Failed, outcome.Detail),
            _ when outcome.Phase != Running => outcome,
            _ when MovedPast(report, domain) => (Done, $"UD {domain} done. {outcome.Detail}"),
            _ => outcome,
        };
    }

    /// <summary>The domain's done, as the domains say; when they don't list it, the upgrade is at (or waits for) another.</summary>
    private static bool MovedPast(UpgradeReport report, string domain) =>
        report.Domains.FirstOrDefault(d => d.Name == domain) is { } resumed
            ? resumed.State == "Completed"
            : (report.State == "RollingForwardPending" ? report.NextDomain : report.CurrentDomain) is { Length: > 0 } now && now != domain;

    /// <summary>An upgrade rolling back: done once it's back on the previous version.</summary>
    public static (OperationPhase Phase, string Detail) RollbackOutcome(string state, string failureReason, string currentDomain) => state switch
    {
        "RollingBackCompleted" => (Done, "Rolled back."),
        "RollingForwardCompleted" => (Failed, "The upgrade completed before it could roll back."),
        "Failed" => (Failed, Reason("Failed", failureReason)),
        _ => (Running, currentDomain.Length > 0 ? $"Rolling back, UD {currentDomain}." : "Rolling back."),
    };

    /// <summary>How long a provisioned type may take to be listed at all before the provisioning counts as lost.</summary>
    public static readonly TimeSpan ListingWait = TimeSpan.FromMinutes(2);

    /// <summary>Something deleted is no longer there.</summary>
    public static (OperationPhase Phase, string Detail) Gone(bool exists) => exists ? (Running, "Still there.") : (Done, "Gone.");

    /// <summary>A new application or service reached <paramref name="ready"/> (Ready, Active).</summary>
    /// <param name="status">Its status now; null while the cluster doesn't list it.</param>
    /// <param name="noun">"application" or "service".</param>
    public static (OperationPhase Phase, string Detail) EntityStatus(string? status, string ready, string noun) => status switch
    {
        null or "" => (Running, $"Waiting for the {noun} to appear."),
        _ when status == ready => (Done, $"{Capital(noun)} is {ready}."),
        "Failed" => (Failed, $"{Capital(noun)} failed."),
        _ => (Running, $"{Capital(noun)} is {status}."),
    };

    /// <summary>Done once Available; <paramref name="row"/> is null while the cluster doesn't list it.</summary>
    public static (OperationPhase Phase, string Detail) TypeProvisioned(
        ApplicationTypeRow? row,
        string name,
        string version,
        TimeSpan elapsed) => row?.Status switch
    {
        "Available" => (Done, $"{name} {version} is available."),
        "Failed" => (Failed, row.StatusDetails is { Length: > 0 } details ? $"Provisioning failed: {details.TrimEnd('.')}." : "Provisioning failed."),
        "Provisioning" => (Running, $"Provisioning {name} {version}."),
        null when elapsed >= ListingWait => (Failed, $"The cluster never listed {name} {version}; check the package's manifests."),
        null => (Running, $"Waiting for the cluster to list {name} {version}."),
        var other => (Running, $"{name} {version} is {other}."),
    };

    /// <summary>
    /// A package provisioned whose type and version weren't known up front: judged by the type versions the cluster
    /// lists now that it didn't before.
    /// </summary>
    public static (OperationPhase Phase, string Detail) NewTypeProvisioned(
        IReadOnlySet<(string Name, string Version)> before,
        IReadOnlyList<ApplicationTypeRow> now,
        TimeSpan elapsed)
    {
        var added = now.Where(t => !before.Contains((t.Name, t.Version))).ToList();
        if (added.FirstOrDefault(t => t.Status == "Provisioning") is { } provisioning)
        {
            return TypeProvisioned(provisioning, provisioning.Name, provisioning.Version, elapsed);
        }
        if (added.FirstOrDefault(t => t.Status == "Failed") is { } failed)
        {
            return TypeProvisioned(failed, failed.Name, failed.Version, elapsed);
        }
        if (added.FirstOrDefault(t => t.Status == "Available") is { } available)
        {
            return TypeProvisioned(available, available.Name, available.Version, elapsed);
        }
        return elapsed >= ListingWait
            ? (Failed, "The cluster never listed a new application type; check the package's manifests.")
            : (Running, "Waiting for the cluster to list the application type.");
    }

    /// <summary>A type version unprovisioned: no longer listed.</summary>
    public static (OperationPhase Phase, string Detail) TypeUnprovisioned(ApplicationTypeRow? row) => row?.Status switch
    {
        null => (Done, "Unprovisioned."),
        "Failed" => (Failed, row.StatusDetails is { Length: > 0 } details ? $"Failed: {details.TrimEnd('.')}." : "Failed."),
        var status => (Running, $"{status}."),
    };

    /// <summary>A running upgrade switched to the plan <paramref name="wanted"/>.</summary>
    /// <param name="current">The plan it follows now, by id; null when it doesn't say.</param>
    public static (OperationPhase Phase, string Detail) PlanSwitched(string? current, UpgradePlan wanted, bool inProgress) =>
        current == wanted.Id ? (Done, $"Now {wanted.Title.ToLowerInvariant()}.")
        : !inProgress ? (Done, "The upgrade is no longer running.")
        : (Running, "Waiting for the upgrade to switch.");

    private static string Capital(string noun) => noun.Length == 0 ? noun : char.ToUpperInvariant(noun[0]) + noun[1..];

    private static string Reason(string what, string failureReason) =>
        failureReason is { Length: > 0 } and not "None" ? $"{what}: {failureReason}." : $"{what}.";
}
