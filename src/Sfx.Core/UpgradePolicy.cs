using System.Globalization;

namespace Sfx.Core;

/// <summary>How an application or cluster upgrade is paced and judged. Anything null is left to the cluster's default.</summary>
/// <param name="ReplicaSetCheckTimeout">How long to wait for a replica set to be safe before upgrading a domain anyway.</param>
/// <param name="ForceRestart">Restart processes even when only configuration or data changed.</param>
/// <param name="MaxPercentUnhealthyNodes">Cluster upgrades only.</param>
/// <param name="MaxPercentUnhealthyApplications">Cluster upgrades only.</param>
public sealed record UpgradePolicy(
    TimeSpan? HealthCheckWait = null,
    TimeSpan? HealthCheckStable = null,
    TimeSpan? HealthCheckRetry = null,
    TimeSpan? UpgradeDomainTimeout = null,
    TimeSpan? UpgradeTimeout = null,
    TimeSpan? ReplicaSetCheckTimeout = null,
    bool? ForceRestart = null,
    bool? ConsiderWarningAsError = null,
    int? MaxPercentUnhealthyDeployedApplications = null,
    int? MaxPercentUnhealthyServices = null,
    int? MaxPercentUnhealthyPartitionsPerService = null,
    int? MaxPercentUnhealthyReplicasPerPartition = null,
    int? MaxPercentUnhealthyNodes = null,
    int? MaxPercentUnhealthyApplications = null)
{
    /// <summary>Whether any health check timing or upgrade timeout is set; those only apply to monitored upgrades.</summary>
    public bool HasMonitoring =>
        HealthCheckWait is not null || HealthCheckStable is not null || HealthCheckRetry is not null
        || UpgradeDomainTimeout is not null || UpgradeTimeout is not null;

    /// <summary>Whether any part of an application upgrade's health policy is set; it only applies to monitored upgrades.</summary>
    public bool HasHealthPolicy => HasServiceTypeHealthPolicy || ConsiderWarningAsError is not null || MaxPercentUnhealthyDeployedApplications is not null;

    /// <summary>Whether any part of a cluster upgrade's health policy is set; it only applies to monitored upgrades.</summary>
    public bool HasClusterHealthPolicy =>
        ConsiderWarningAsError is not null || MaxPercentUnhealthyNodes is not null || MaxPercentUnhealthyApplications is not null;

    public bool HasServiceTypeHealthPolicy =>
        MaxPercentUnhealthyServices is not null || MaxPercentUnhealthyPartitionsPerService is not null || MaxPercentUnhealthyReplicasPerPartition is not null;

    /// <summary>The fields of a policy form, as <see cref="Parse"/> reads them.</summary>
    public static IReadOnlyList<UpgradePolicyField> Fields { get; } =
    [
        new("healthCheckWait", "Health check wait", "seconds"),
        new("healthCheckStable", "Health check stable duration", "seconds"),
        new("healthCheckRetry", "Health check retry timeout", "seconds"),
        new("upgradeDomainTimeout", "Upgrade domain timeout", "seconds"),
        new("upgradeTimeout", "Upgrade timeout", "seconds"),
        new("replicaSetCheckTimeout", "Replica set check timeout", "seconds"),
        new("forceRestart", "Force restart", "flag"),
        new("considerWarningAsError", "Consider warnings as errors", "flag"),
        new("maxPercentUnhealthyDeployedApplications", "Max unhealthy deployed applications", "percent", Cluster: false),
        new("maxPercentUnhealthyServices", "Max unhealthy services", "percent", Cluster: false),
        new("maxPercentUnhealthyPartitionsPerService", "Max unhealthy partitions per service", "percent", Cluster: false),
        new("maxPercentUnhealthyReplicasPerPartition", "Max unhealthy replicas per partition", "percent", Cluster: false),
        new("maxPercentUnhealthyNodes", "Max unhealthy nodes", "percent", Cluster: true),
        new("maxPercentUnhealthyApplications", "Max unhealthy applications", "percent", Cluster: true),
    ];

    private static string Label(string name) => Fields.First(f => f.Name == name).Label;

    /// <summary>
    /// Refuses a policy the upgrade wouldn't use: limits of the other kind of upgrade, which the cluster would silently
    /// ignore, and timeouts or health checks on an unmonitored upgrade.
    /// </summary>
    public void Require(bool monitored, bool cluster)
    {
        (bool Set, string Name)[] other = cluster
            ?
            [
                (MaxPercentUnhealthyDeployedApplications is not null, "maxPercentUnhealthyDeployedApplications"),
                (MaxPercentUnhealthyServices is not null, "maxPercentUnhealthyServices"),
                (MaxPercentUnhealthyPartitionsPerService is not null, "maxPercentUnhealthyPartitionsPerService"),
                (MaxPercentUnhealthyReplicasPerPartition is not null, "maxPercentUnhealthyReplicasPerPartition"),
            ]
            :
            [
                (MaxPercentUnhealthyNodes is not null, "maxPercentUnhealthyNodes"),
                (MaxPercentUnhealthyApplications is not null, "maxPercentUnhealthyApplications"),
            ];
        if (other.FirstOrDefault(o => o.Set) is { Set: true, Name: var name })
        {
            throw OnlyFor(name, cluster);
        }
        if (!monitored && (HasMonitoring || HasHealthPolicy || HasClusterHealthPolicy))
        {
            throw SfxException.Invalid("Timeouts and health checks only apply to monitored upgrades.");
        }
    }

    /// <summary>
    /// Reads a policy typed into a form, by the names of <see cref="Fields"/>. A missing or empty field leaves the
    /// cluster's default; null when none is set. Throws a <see cref="SfxException"/> naming the field it can't read.
    /// </summary>
    /// <param name="monitored">Whether the upgrade is monitored; timeouts, health checks and limits mean nothing otherwise.</param>
    /// <param name="cluster">
    /// Whether it's for a cluster upgrade, which judges nodes and applications rather than services, partitions and replicas.
    /// </param>
    public static UpgradePolicy? Parse(IReadOnlyDictionary<string, string> fields, bool monitored, bool cluster = false)
    {
        string? Field(string name) => fields.TryGetValue(name, out var value) && value.Length > 0 ? value : null;

        // A limit the upgrade doesn't use would be silently ignored by the cluster; say so instead.
        if (Fields.FirstOrDefault(f => !f.AppliesTo(cluster) && Field(f.Name) is not null) is { } other)
        {
            throw OnlyFor(other.Name, cluster);
        }

        TimeSpan? Seconds(string name) =>
            Field(name) is not { } text ? null
            : uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ? TimeSpan.FromSeconds(seconds)
            : throw SfxException.Invalid($"{Label(name)} must be a whole number of seconds.");

        bool? Bool(string name) => Field(name) switch
        {
            null => null,
            "true" => true,
            "false" => false,
            _ => throw SfxException.Invalid($"{Label(name)} must be true or false."),
        };

        int? Percent(string name) =>
            Field(name) is not { } text ? null
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var percent) && percent <= 100 ? percent
            : throw SfxException.Invalid($"{Label(name)} must be a percentage from 0 to 100.");

        var policy = new UpgradePolicy(
            HealthCheckWait: Seconds("healthCheckWait"),
            HealthCheckStable: Seconds("healthCheckStable"),
            HealthCheckRetry: Seconds("healthCheckRetry"),
            UpgradeDomainTimeout: Seconds("upgradeDomainTimeout"),
            UpgradeTimeout: Seconds("upgradeTimeout"),
            ReplicaSetCheckTimeout: Seconds("replicaSetCheckTimeout"),
            ForceRestart: Bool("forceRestart"),
            ConsiderWarningAsError: Bool("considerWarningAsError"),
            MaxPercentUnhealthyDeployedApplications: Percent("maxPercentUnhealthyDeployedApplications"),
            MaxPercentUnhealthyServices: Percent("maxPercentUnhealthyServices"),
            MaxPercentUnhealthyPartitionsPerService: Percent("maxPercentUnhealthyPartitionsPerService"),
            MaxPercentUnhealthyReplicasPerPartition: Percent("maxPercentUnhealthyReplicasPerPartition"),
            MaxPercentUnhealthyNodes: Percent("maxPercentUnhealthyNodes"),
            MaxPercentUnhealthyApplications: Percent("maxPercentUnhealthyApplications"));

        policy.Require(monitored, cluster);
        return policy == new UpgradePolicy() ? null : policy;
    }

    private static SfxException OnlyFor(string name, bool cluster) =>
        SfxException.Invalid($"{Label(name)} only applies to {(cluster ? "application" : "cluster")} upgrades.");
}

/// <summary>A field of an upgrade policy form.</summary>
/// <param name="Kind">"seconds" (whole), "flag" (true or false) or "percent" (0 to 100).</param>
/// <param name="Cluster">Whether only cluster upgrades (true) or only application upgrades (false) use it; null: both.</param>
public sealed record UpgradePolicyField(string Name, string Label, string Kind, bool? Cluster = null)
{
    public bool AppliesTo(bool cluster) => Cluster is not { } only || only == cluster;
}
