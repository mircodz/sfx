using Sfx.Core;
using Sfx.Core.Actions;

namespace Sfx.Tui;

/// <summary>
/// The terminal's checks for whether a change the cluster accepted has been carried out: <see cref="Settle"/>'s where
/// they're shared, and its own for what only the terminal follows.
/// </summary>
public static class Tracking
{
    public static OperationState ReplicaMove(string role, string replicaId, string fromNode, string? toNode, IReadOnlyList<ReplicaRow> replicas) =>
        From(Settle.ReplicaMove(role, replicaId, fromNode, toNode, replicas));

    public static OperationState Scale(int requested, IReadOnlyList<(string Status, int Ready)> partitions, bool stateful) =>
        From(Settle.Scale(requested, partitions, stateful), partitions.Count == 0 ? null : (double)Settle.AtScale(requested, partitions) / partitions.Count);

    public static OperationState NodeStatus(string expected, string actual) => From(Settle.NodeStatus(expected, actual));

    public static OperationState NodeRestart(NodeRow? node, TimeSpan sinceRequested) =>
        From(Settle.NodeRestart(node?.Status ?? "", node?.Uptime, sinceRequested));

    public static OperationState Gone(bool stillListed) =>
        stillListed ? OperationState.Running("still there") : OperationState.Finished("gone");

    /// <summary>
    /// A provisioned type version is available. Without a name (a package in the image store whose type isn't known),
    /// any type version that wasn't listed <paramref name="before"/> counts.
    /// </summary>
    /// <param name="before">"name version" of the types listed when provisioning was asked for.</param>
    public static OperationState TypeProvisioned(string? name, string? version, IReadOnlySet<string> before, IReadOnlyList<ApplicationTypeRow> now)
    {
        var candidates = name is not null && version is not null
            ? now.Where(t => t.Name == name && t.Version == version).ToList()
            : now.Where(t => !before.Contains(Key(t)) || t.Status != "Available").ToList();
        if (candidates.FirstOrDefault(t => t.Status == "Failed") is { } failed)
        {
            return OperationState.Failure($"{failed.Name} {failed.Version} failed to provision" + (failed.StatusDetails.Length > 0 ? $": {failed.StatusDetails}" : ""));
        }
        if (candidates.FirstOrDefault(t => t.Status != "Available") is { } busy)
        {
            return OperationState.Running($"{busy.Name} {busy.Version} is {busy.Status.ToLowerInvariant()}");
        }
        return candidates.FirstOrDefault() is { } done
            ? OperationState.Finished($"{done.Name} {done.Version} is available")
            : OperationState.Running("waiting for the type to show up");
    }

    /// <summary>How a type version is known in <see cref="TypeProvisioned"/>'s list of what was there before.</summary>
    public static string Key(ApplicationTypeRow type) => $"{type.Name} {type.Version}";

    /// <summary>
    /// An upgrade to <paramref name="target"/> has rolled through every domain; rolling back or failing ends it too.
    /// Until the cluster reports the new target (or a new start time), the upgrade it shows is the previous one.
    /// </summary>
    /// <param name="startedBefore">When the upgrade the cluster showed before this one started, if any.</param>
    public static OperationState Upgrade(UpgradeReport report, string? target, string? startedBefore = null)
    {
        if ((target is not null && report.Target.Length > 0 && report.Target != target)
            || (startedBefore is { Length: > 0 } && report.Started == startedBefore))
        {
            return OperationState.Running("waiting for the upgrade to start");
        }

        var done = report.Domains.Count(d => d.State == "Completed");
        var progress = report.Domains.Count == 0 ? (double?)null : (double)done / report.Domains.Count;
        var domains = report.Domains.Count == 0 ? "" : $"{done} of {report.Domains.Count} domains";
        return report.State switch
        {
            "RollingForwardCompleted" => OperationState.Finished("upgraded" + (domains.Length > 0 ? $", {domains}" : "")),
            "RollingBackCompleted" => OperationState.Failure("rolled back" + (report.FailureReason is { Length: > 0 } and not "None" ? $": {report.FailureReason}" : "")),
            "Failed" => OperationState.Failure("failed" + (report.FailureReason is { Length: > 0 } and not "None" ? $": {report.FailureReason}" : "")),
            "RollingBackInProgress" => OperationState.Running("rolling back", progress),
            "RollingForwardPending" => OperationState.Running(
                $"waiting to start {(report.NextDomain.Length > 0 ? "domain " + report.NextDomain : "the next domain")}" + (domains.Length > 0 ? $" ({domains})" : ""),
                progress),
            _ => OperationState.Running(domains.Length > 0 ? domains : "upgrading", progress),
        };
    }

    public static OperationState Created(bool listed) =>
        listed ? OperationState.Finished("created") : OperationState.Running("not listed yet");

    /// <summary>A shared check in the terminal's words: lowercase, without the full stop.</summary>
    private static OperationState From((OperationPhase Phase, string Detail) settled, double? fraction = null)
    {
        var detail = char.ToLowerInvariant(settled.Detail[0]) + settled.Detail[1..].TrimEnd('.');
        return settled.Phase switch
        {
            OperationPhase.Done => OperationState.Finished(detail),
            OperationPhase.Failed => OperationState.Failure(detail),
            _ => OperationState.Running(detail, fraction),
        };
    }
}
