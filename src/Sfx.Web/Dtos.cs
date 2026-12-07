using Microsoft.ServiceFabric.Common;
using Sfx.Core;
using Sfx.Core.Actions;

namespace Sfx.Web;

// Health is always one of the UI's words: Healthy, Warning, Error or Unknown.

/// <param name="Id">The connection the tab shows; it sends this back with every request, and changes need it to be current.</param>
/// <param name="EventStore">Whether the cluster runs the event store; without it there are no events to show.</param>
/// <param name="RepairManager">Whether it runs the repair manager; without it there are no repair tasks.</param>
/// <param name="FaultAnalysis">Whether it runs the Fault Analysis Service, which stopping nodes and restarting partitions need.</param>
/// <param name="Notices">See <see cref="UiSession.Notices"/>.</param>
/// <param name="ImageStore">
/// Whether the image store can be browsed through the cluster: false only when the cluster refuses because its store
/// isn't the native one (a file share or Azure blob storage).
/// </param>
public sealed record SessionDto(
    string Id,
    string Context,
    string Endpoint,
    bool ReadOnly,
    bool Power,
    string Version,
    bool EventStore,
    string? Folder,
    string? Label,
    string? Color,
    bool RepairManager,
    bool FaultAnalysis,
    IReadOnlyList<NoticeDto> Notices,
    bool ImageStore = true);

public sealed record NoticeDto(long Id, string Text, bool Error);

public sealed record EvaluationDto(int Depth, string Kind, string Health, string Description);

public sealed record HealthEventDto(string Source, string Property, string Health, string Description, DateTime? Modified, bool Expired);

public sealed record HealthDto(string Health, IReadOnlyList<EvaluationDto> Evaluations, IReadOnlyList<HealthEventDto> Events);

public sealed record ClusterDto(string Name, string Endpoint, string CodeVersion, HealthDto Health, IReadOnlyList<ActionDto> Actions);

/// <summary>How many entities of one <paramref name="Kind"/> (Node, Application, Service, Partition or Replica) are in each state.</summary>
public sealed record HealthCountDto(string Kind, long Healthy, long Warning, long Error);

/// <summary>One load metric across the cluster, without each node's load.</summary>
/// <param name="ClusterCapacity">Null when unlimited.</param>
/// <param name="Balanced">Whether the resource balancer found the metric balanced on its last run.</param>
/// <param name="MinNode">
/// The least loaded node's name (its id when the node isn't known); null when the cluster doesn't say or no node has
/// any of this load.
/// </param>
/// <param name="MaxNode">The most loaded node's name, likewise.</param>
public sealed record LoadSummaryDto(
    string Name,
    double ClusterLoad,
    double? ClusterCapacity,
    bool? Balanced,
    string? MinNode,
    double? MinLoad,
    string? MaxNode,
    double? MaxLoad);

/// <summary>The cluster at a glance, cheap to ask even of a large cluster.</summary>
/// <param name="Health">The cluster's evaluations and unhealthy events.</param>
/// <param name="RunningUpgrades">The cluster's upgrade when it's running, pending or failed, and the applications' that are running.</param>
public sealed record OverviewDto(
    string Name,
    string Endpoint,
    string CodeVersion,
    HealthDto Health,
    IReadOnlyList<HealthCountDto> Counts,
    IReadOnlyList<LoadSummaryDto> Load,
    IReadOnlyList<UpgradeDto> RunningUpgrades);

public sealed record NodeDto(
    string Name,
    string Address,
    string NodeType,
    string Status,
    string Health,
    string UpgradeDomain,
    string FaultDomain,
    bool IsSeed,
    string CodeVersion,
    long? UptimeSeconds,
    IReadOnlyList<ActionDto> Actions,
    string? Reason = null);

public sealed record MetricDto(string Name, double Value, double? Capacity);

public sealed record DeployedReplicaDto(
    string Application,
    string ApplicationId,
    string Service,
    string PartitionId,
    string Id,
    string Role,
    string Status,
    string CodePackage);

public sealed record NodeDetailDto(NodeDto Node, HealthDto Health, IReadOnlyList<MetricDto> Load, IReadOnlyList<DeployedReplicaDto> Replicas);

public sealed record ApplicationDto(string Id, string Name, string TypeName, string TypeVersion, string Status, string Health, string? Reason = null);

/// <param name="Overridden">Set on the application, rather than taken from the version's default.</param>
public sealed record ParameterDto(string Name, string Value, string? Default, bool Overridden);

/// <summary>A provisioned version of the type, with its parameters' defaults.</summary>
public sealed record VersionDto(string Version, IReadOnlyDictionary<string, string> Defaults);

public sealed record ServiceDto(string Id, string Name, string TypeName, string Kind, string Status, string Health, string? Reason = null);

public sealed record ApplicationDetailDto(
    ApplicationDto Application,
    HealthDto Health,
    IReadOnlyList<ParameterDto> Parameters,
    IReadOnlyList<VersionDto> Versions,
    UpgradeDto? Upgrade,
    IReadOnlyList<ServiceDto> Services,
    IReadOnlyList<ActionDto> Actions,
    DefaultServicesDto DefaultServices,
    UpgradeDefaultsDto UpgradeDefaults);

/// <summary>What an upgrade of this application uses for anything its policy leaves out. Times in seconds; null is no limit.</summary>
public sealed record UpgradeDefaultsDto(
    long HealthCheckWait,
    long HealthCheckStable,
    long HealthCheckRetry,
    long? UpgradeDomainTimeout,
    long? UpgradeTimeout,
    long? ReplicaSetCheckTimeout,
    HealthPolicyDefaults HealthPolicy)
{
    public static UpgradeDefaultsDto For(string applicationManifest) => new(
        (long)UpgradeDefaults.HealthCheckWait.TotalSeconds,
        (long)UpgradeDefaults.HealthCheckStable.TotalSeconds,
        (long)UpgradeDefaults.HealthCheckRetry.TotalSeconds,
        null,
        null,
        null,
        UpgradeDefaults.HealthPolicy(applicationManifest));
}

/// <param name="UpgradeEnabled">ClusterManager/EnableDefaultServicesUpgrade: whether upgrades may change default services.</param>
/// <param name="Uses">Which parameters the current version's default services use, and for what.</param>
public sealed record DefaultServicesDto(bool UpgradeEnabled, IReadOnlyList<DefaultServiceUse> Uses);

public sealed record ServiceDetailDto(
    ServiceDto Service,
    string ApplicationId,
    HealthDto Health,
    IReadOnlyList<FieldDto> Description,
    IReadOnlyList<PartitionDto> Partitions,
    IReadOnlyList<ActionDto> Actions);

public sealed record FieldDto(string Name, string Value);

/// <param name="Scheme">Singleton, Int64Range or Named.</param>
/// <param name="LowKey">An Int64Range partition's lowest key, as a string (it may not fit a JavaScript number); else null.</param>
/// <param name="HighKey">An Int64Range partition's highest key.</param>
/// <param name="Name">A Named partition's name; else null.</param>
public sealed record PartitionDto(
    string Id,
    string Kind,
    string Scheme,
    string Status,
    string Health,
    string ReplicaSet,
    string? Reason = null,
    string? LowKey = null,
    string? HighKey = null,
    string? Name = null);

public sealed record ReplicaDto(string Id, string NodeName, string Role, string Status, string Health, string Address, IReadOnlyList<ActionDto> Actions);

/// <summary>One replica or instance anywhere in the cluster, with where it lives.</summary>
public sealed record ClusterReplicaDto(
    string ApplicationId,
    string Application,
    string ServiceId,
    string Service,
    string ServiceKind,
    string PartitionId,
    string PartitionStatus,
    string PartitionHealth,
    string ReplicaId,
    string Node,
    string Role,
    string Status,
    string Health);

public sealed record PartitionDetailDto(
    PartitionDto Partition,
    ServiceDto Service,
    HealthDto Health,
    IReadOnlyList<MetricDto> Load,
    IReadOnlyList<ReplicaDto> Replicas,
    IReadOnlyList<ActionDto> Actions);

public sealed record DomainDto(string Name, string State);

public sealed record UpgradingNodeDto(string Node, string Phase, IReadOnlyList<string> PendingSafetyChecks);

/// <param name="Actions">upgrade.resume, upgrade.rollback and upgrade.change-plan, where they apply.</param>
/// <param name="Plan">The id of the <see cref="UpgradePlan"/> it follows (e.g. "monitored-manual"); null when it doesn't say.</param>
public sealed record UpgradeDto(
    string Name,
    string Kind,
    string? ApplicationId,
    string From,
    string Target,
    string State,
    string Mode,
    DateTime? Started,
    string CurrentDomain,
    string NextDomain,
    IReadOnlyList<DomainDto> Domains,
    IReadOnlyList<UpgradingNodeDto> Nodes,
    string FailureReason,
    string HealthCheckPhase,
    IReadOnlyList<EvaluationDto> Evaluations,
    IReadOnlyList<ActionDto> Actions,
    string? Plan = null);

/// <param name="EntityKind">What <paramref name="Entity"/> is: cluster, node, application, service, partition or replica.</param>
public sealed record EventDto(DateTime Time, string Kind, string EntityKind, string Category, string Entity, string Details);

public sealed record EventsDto(IReadOnlyList<EventDto> Events, string? Unavailable);

/// <param name="Result">"ok", "failed", or "unknown" when sfx stopped watching before the cluster was done.</param>
/// <param name="Via">The front end that made the change, when the log says: "sfx cli".</param>
public sealed record ActivityDto(DateTimeOffset Time, string User, string Context, string Action, string Outcome, string Result, string? Via = null);

public sealed record TextDto(string Text, string Format);

internal static class Dto
{
    public static string Health(HealthState? state) => state switch
    {
        HealthState.Ok => "Healthy",
        HealthState.Warning => "Warning",
        HealthState.Error => "Error",
        _ => "Unknown",
    };

    public static HealthDto Health(HealthReport report) => new(
        Health(report.State),
        report.Evaluations.Select(Evaluation).ToList(),
        report.Events
            .OrderBy(e => e.State switch { HealthState.Error => 0, HealthState.Warning => 1, HealthState.Ok => 2, _ => 3 })
            .ThenByDescending(e => e.LastModifiedUtc)
            .Select(e => new HealthEventDto(e.Source, e.Property, Health(e.State), e.Description, e.LastModifiedUtc, e.IsExpired))
            .ToList());

    /// <summary>Nodes, applications, services, partitions and replicas, in that order; other kinds are left out.</summary>
    public static IReadOnlyList<HealthCountDto> HealthCounts(HealthStatistics? statistics) => HealthCounts(ClusterOverview.Counts(statistics));

    public static IReadOnlyList<HealthCountDto> HealthCounts(IReadOnlyList<HealthCount> counts) =>
        counts.Select(c => new HealthCountDto(c.Kind, c.Healthy, c.Warning, c.Error)).ToList();

    public static EvaluationDto Evaluation(HealthEvaluationRow e) => new(e.Depth, e.Kind, Health(e.State), e.Description);

    public static ApplicationDto Application(ApplicationRow a) => new(a.Id, a.Name, a.TypeName, a.TypeVersion, a.Status, Health(a.Health));

    public static ServiceDto Service(ServiceRow s) => new(s.Id, s.Name, s.TypeName, s.Kind, s.Status, Health(s.Health));

    public static PartitionDto Partition(PartitionRow p) => new(
        p.Id.ToString(),
        p.Kind,
        p.PartitionKind,
        p.Status,
        Health(p.Health),
        p.ReplicaSet,
        LowKey: p.LowKey,
        HighKey: p.HighKey,
        Name: p.Name);

    public static UpgradeDto Upgrade(UpgradeRow row, IReadOnlyList<ActionDto> actions)
    {
        var r = row.Report;
        return new UpgradeDto(
            row.Name,
            row.Kind,
            row.ApplicationId,
            row.From,
            r.Target,
            r.State,
            r.Mode,
            row.StartedUtc,
            r.CurrentDomain,
            r.NextDomain,
            r.Domains.Select(d => new DomainDto(d.Name, d.State)).ToList(),
            r.CurrentNodes.Select(n => new UpgradingNodeDto(n.Node, n.Phase, n.PendingSafetyChecks)).ToList(),
            r.FailureReason,
            r.HealthCheckPhase,
            r.Evaluations.Select(Evaluation).ToList(),
            actions,
            UpgradePlan.Of(r)?.Id);
    }
}
