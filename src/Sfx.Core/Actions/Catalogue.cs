using System.Globalization;
using Microsoft.ServiceFabric.Common;

namespace Sfx.Core.Actions;

/// <summary>
/// Everything sfx can change on a cluster, by entity kind. Read-only sessions get none; each front end gates the power
/// actions and confirms before running one.
/// </summary>
public static class Catalogue
{
    private static readonly string[] CountedRoles = ["Primary", "ActiveSecondary", "Instance"];

    private const string NotForProduction = "Uses the Fault Analysis Service; meant for testing, not production.";

    private static readonly ActionChoice[] UpgradeModes = UpgradePlan.All.Select(p => new ActionChoice(p.Id, p.Title)).ToArray();

    // A cluster upgrade, or a rollback undoing one, can walk every domain with health checks in between.
    private static readonly TimeSpan UpgradeFollow = TimeSpan.FromHours(4);

    public static IReadOnlyList<ActionDef> All { get; } =
    [
        // Replicas: target partitionId, replicaId, node, role, serviceId, serviceKind

        new(
            "replica.restart",
            "replica",
            "Restart",
            Risk.Confirm,
            (t, _) => $"Restart replica {t["replicaId"]} on {t["node"]}",
            (s, t, _, ct) => s.Operations.RestartReplicaAsync(t["node"], t.Partition("partitionId"), t["replicaId"], ct),
            "Its process restarts; a primary hands over to a secondary first.",
            Applies: t => t["serviceKind"] == nameof(ServiceKind.Stateful)),

        new(
            "replica.move",
            "replica",
            "Move",
            Risk.Confirm,
            (t, i) => $"Move {Describe(t)} from {t["node"]} to {i.Optional("node") ?? "a node the cluster picks"}",
            (s, t, i, ct) => s.Operations.MoveReplicaAsync(
                t["role"],
                t["serviceId"],
                t.Partition("partitionId"),
                t["node"],
                i.Optional("node"),
                i.Flag("ignoreConstraints"),
                ct),
            Applies: t => ClusterOperations.CanMove(t["role"]),
            Inputs: t =>
            [
                new("node", "Move to", "node", Default: ""),
                new("ignoreConstraints", "Ignore placement constraints", "flag"),
            ],
            Follow: (s, t, i, _) => async ct => Settle.ReplicaMove(
                t["role"],
                t["replicaId"],
                t["node"],
                i.Optional("node"),
                await s.Queries.GetReplicasAsync(t.Partition("partitionId"), ct))),

        new(
            "replica.remove",
            "replica",
            "Remove",
            Risk.Destructive,
            (t, _) => $"Remove {Describe(t)} from {t["node"]}",
            (s, t, _, ct) => s.Operations.RemoveReplicaAsync(t["node"], t.Partition("partitionId"), t["replicaId"], force: false, ct),
            "The cluster closes it and builds a replacement elsewhere.",
            ConfirmText: t => t["replicaId"]),

        new(
            "replica.force-remove",
            "replica",
            "Force remove",
            Risk.Destructive,
            (t, _) => $"Force-remove {Describe(t)} from {t["node"]}",
            (s, t, _, ct) => s.Operations.RemoveReplicaAsync(t["node"], t.Partition("partitionId"), t["replicaId"], force: true, ct),
            "Skips the graceful close: whatever state is on that node is dropped.",
            Power: true,
            ConfirmText: t => t["replicaId"]),

        // Nodes: target node, status

        new(
            "node.activate",
            "node",
            "Activate",
            Risk.Confirm,
            (t, _) => $"Activate {t["node"]}",
            (s, t, _, ct) => s.Operations.ActivateNodeAsync(t["node"], ct),
            "The cluster starts placing replicas on it again.",
            Applies: t => t["status"] is nameof(NodeStatus.Disabled) or nameof(NodeStatus.Disabling),
            Follow: (s, t, _, _) => NodeReaches(s, t["node"], nameof(NodeStatus.Up))),

        new(
            "node.deactivate",
            "node",
            "Deactivate",
            Risk.Confirm,
            (t, i) => $"Deactivate {t["node"]} ({i["intent"].ToLowerInvariant()})",
            (s, t, i, ct) => s.Operations.DeactivateNodeAsync(t["node"], Enum.Parse<DeactivationIntent>(i["intent"]), ct),
            "Pause stops placing replicas on it; restart also moves primaries off and closes replicas.",
            Applies: t => t["status"] is nameof(NodeStatus.Up) or nameof(NodeStatus.Enabling),
            Inputs: _ =>
            [
                new(
                    "intent",
                    "Why",
                    "choice",
                    [
                        new(nameof(DeactivationIntent.Pause), "Pause", "Replicas stay."),
                        new(nameof(DeactivationIntent.Restart), "Restart", "For a restart."),
                    ],
                    nameof(DeactivationIntent.Pause)),
            ],
            Follow: (s, t, _, _) => NodeReaches(s, t["node"], nameof(NodeStatus.Disabled))),

        new(
            "node.remove-data",
            "node",
            "Deactivate and remove data",
            Risk.Destructive,
            (t, _) => $"Deactivate {t["node"]} (remove data)",
            (s, t, _, ct) => s.Operations.DeactivateNodeAsync(t["node"], DeactivationIntent.RemoveData, ct),
            "Moves every replica off: the node's data is expected to be lost, e.g. for a reimage.",
            Applies: t => t["status"] is nameof(NodeStatus.Up) or nameof(NodeStatus.Enabling),
            ConfirmText: t => t["node"],
            Follow: (s, t, _, _) => NodeReaches(s, t["node"], nameof(NodeStatus.Disabled))),

        new(
            "node.restart",
            "node",
            "Restart",
            Risk.Destructive,
            (t, _) => $"Restart {t["node"]}",
            (s, t, _, ct) => s.Operations.RestartNodeAsync(t["node"], ct),
            "Every replica on it restarts or fails over to another node.",
            Applies: t => t["status"] == nameof(NodeStatus.Up),
            ConfirmText: t => t["node"],
            Follow: (s, t, _, started) => async ct =>
            {
                var node = await s.Inspector.GetNodeAsync(t["node"], ct);
                TimeSpan? uptime = long.TryParse(node.NodeUpTimeInSeconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                    ? TimeSpan.FromSeconds(seconds)
                    : null;
                return Settle.NodeRestart(node.NodeStatus?.ToString() ?? "", uptime, DateTime.UtcNow - started);
            }),

        new(
            "node.stop",
            "node",
            "Stop for a while",
            Risk.Destructive,
            (t, i) => $"Stop {t["node"]} for {Positive(i.Int("seconds"))}s",
            (s, t, i, ct) => s.Operations.StopNodeAsync(t["node"], TimeSpan.FromSeconds(i.Int("seconds")), ct),
            NotForProduction,
            NeedsFaultAnalysis: true,
            Power: true,
            Applies: t => t["status"] == nameof(NodeStatus.Up),
            ConfirmText: t => t["node"],
            Inputs: _ => [new("seconds", "Seconds", "number", Default: "600")],
            Follow: (s, t, _, _) => NodeReaches(s, t["node"], nameof(NodeStatus.Down))),

        new(
            "node.start",
            "node",
            "Start",
            Risk.Confirm,
            (t, _) => $"Start {t["node"]}",
            (s, t, _, ct) => s.Operations.StartNodeAsync(t["node"], ct),
            NotForProduction,
            NeedsFaultAnalysis: true,
            Power: true,
            Applies: t => t["status"] == nameof(NodeStatus.Down),
            Follow: (s, t, _, _) => NodeReaches(s, t["node"], nameof(NodeStatus.Up))),

        new(
            "node.remove-state",
            "node",
            "Remove node state",
            Risk.Destructive,
            (t, _) => $"Remove the state of {t["node"]}",
            (s, t, _, ct) => s.Operations.RemoveNodeStateAsync(t["node"], ct),
            "Tells the cluster the node and its data are gone for good; replicas on it are treated as lost.",
            Power: true,
            Applies: t => t["status"] == nameof(NodeStatus.Down),
            ConfirmText: t => t["node"]),

        // Code packages: target node, applicationId, application, servicePackage, codePackage, instanceId, activationId

        new(
            "codepackage.restart",
            "codepackage",
            "Restart",
            Risk.Confirm,
            (t, _) => $"Restart code package {t["codePackage"]} of {t["application"]} on {t["node"]}",
            (s, t, _, ct) => s.Operations.RestartCodePackageAsync(
                t["node"],
                t["applicationId"],
                t["servicePackage"],
                t["codePackage"],
                t["instanceId"],
                t["activationId"],
                ct),
            "Its process is killed and started again; replicas in it fail over.",
            Applies: t => t.Optional("instanceId") is not null),

        // Partitions: target partitionId, serviceId

        new(
            "partition.reset-load",
            "partition",
            "Reset load",
            Risk.Confirm,
            (t, _) => $"Reset the load of partition {t["partitionId"]}",
            (s, t, _, ct) => s.Operations.ResetPartitionLoadAsync(t.Partition("partitionId"), ct),
            "Reported load goes back to the service's defaults."),

        new(
            "partition.restart",
            "partition",
            "Restart",
            Risk.Confirm,
            (t, i) => $"Restart partition {t["partitionId"]} ("
                + (i["mode"] == nameof(RestartPartitionMode.OnlyActiveSecondaries) ? "only active secondaries" : "all replicas or instances")
                + ")",
            (s, t, i, ct) => s.Operations.RestartPartitionAsync(t["serviceId"], t.Partition("partitionId"), Enum.Parse<RestartPartitionMode>(i["mode"]), ct),
            NotForProduction,
            NeedsFaultAnalysis: true,
            Power: true,
            Inputs: _ =>
            [
                new(
                    "mode",
                    "Restart",
                    "choice",
                    [
                        new(nameof(RestartPartitionMode.AllReplicasOrInstances), "All replicas or instances"),
                        new(nameof(RestartPartitionMode.OnlyActiveSecondaries), "Only active secondaries"),
                    ],
                    nameof(RestartPartitionMode.AllReplicasOrInstances)),
            ]),

        new(
            "partition.recover",
            "partition",
            "Recover from quorum loss",
            Risk.Destructive,
            (t, _) => $"Recover partition {t["partitionId"]}",
            (s, t, _, ct) => s.Operations.RecoverPartitionAsync(t.Partition("partitionId"), ct),
            "Forces the partition out of quorum loss with the replicas that are left; recent writes may be lost.",
            Power: true,
            ConfirmText: t => t["partitionId"]),

        // Services: target serviceId, applicationId, name, kind, count, min

        new(
            "service.scale",
            "service",
            "Scale",
            Risk.Confirm,
            DescribeScale,
            ScaleAsync,
            "The cluster adds or removes replicas to match; nothing restarts.",
            Applies: t => t["applicationId"] != ClusterQueries.SystemApplicationId && t["count"].Length > 0,
            Inputs: t => t["kind"] == nameof(ServiceKind.Stateful)
                ?
                [
                    new("count", "Target replica set size", "number", Default: t["count"]),
                    new("min", "Minimum replica set size", "number", Default: t["min"]),
                ]
                : [new("count", "Instance count (-1 for every node)", "number", Default: t["count"])],
            Form: true,
            Follow: (s, t, i, _) => ScaleFollow(s, t, i)),

        new(
            "service.recover",
            "service",
            "Recover partitions",
            Risk.Destructive,
            (t, _) => $"Recover the partitions of {t["name"]}",
            (s, t, _, ct) => s.Operations.RecoverServicePartitionsAsync(t["serviceId"], ct),
            "Partitions stuck in quorum loss are forced out of it; recent writes may be lost.",
            Power: true,
            ConfirmText: t => t["name"]),

        new(
            "service.delete",
            "service",
            "Delete",
            Risk.Destructive,
            (t, i) => $"Delete {t["name"]}" + (i.Flag("force") ? " (force)" : ""),
            (s, t, i, ct) => s.Operations.DeleteServiceAsync(t["serviceId"], i.Flag("force"), ct),
            "Its replicas and their state are removed.",
            Power: true,
            Applies: t => t["applicationId"] != ClusterQueries.SystemApplicationId,
            ConfirmText: t => t["name"],
            Inputs: _ => [new("force", "Force (skip graceful close)", "flag")],
            Follow: (s, t, _, _) => async ct => Settle.Gone(await s.Queries.GetServiceAsync(t["applicationId"], t["serviceId"], ct) is not null)),

        // Applications: target applicationId, name, typeName, version

        new(
            "application.upgrade",
            "application",
            "Edit",
            Risk.Confirm,
            (t, i) => ApplicationLifecycle.Describe(t["name"], UpgradeRequest(i)),
            null,
            "Services restart domain by domain with the new version or parameters.",
            Applies: t => t["applicationId"] != ClusterQueries.SystemApplicationId,
            Inputs: t =>
            [
                new("version", "Version", "version", Default: t["version"]),
                new("mode", "Upgrade mode", "choice", UpgradeModes, "monitored-rollback"),
                new("parameters", "Parameters", "parameters"),
                .. PolicyInputs(cluster: false),
            ],
            Form: true,
            Check: (s, t, i, ct) => s.Lifecycle.CheckUpgradeAsync(t["applicationId"], UpgradeRequest(i), ct),
            Notes: async (s, t, i, ct) =>
                (await s.Lifecycle.DroppedAsync(t["applicationId"], i["version"], ct)).Select(p => $"Drops {p} (not in {i["version"]})").ToList(),
            Start: (s, t, i, ct) => StartUpgradeAsync(
                async ct =>
                {
                    var report = UpgradeReport.From(await s.Inspector.GetApplicationUpgradeAsync(t["applicationId"], ct));
                    return (report, report.Target == i["version"]);
                },
                ct => s.Lifecycle.UpgradeAsync(t["applicationId"], UpgradeRequest(i), ct),
                ct),
            FollowFor: TimeSpan.FromHours(2)),

        new(
            "application.delete",
            "application",
            "Delete",
            Risk.Destructive,
            (t, i) => $"Delete {t["name"]}" + (i.Flag("force") ? " (force)" : ""),
            (s, t, i, ct) => s.Operations.DeleteApplicationAsync(t["applicationId"], i.Flag("force"), ct),
            "All its services, replicas and their state are removed.",
            Power: true,
            Applies: t => t["applicationId"] != ClusterQueries.SystemApplicationId,
            ConfirmText: t => t["name"],
            Inputs: _ => [new("force", "Force (skip graceful close)", "flag")],
            Follow: (s, t, _, _) => async ct => Settle.Gone(await s.Queries.GetApplicationAsync(t["applicationId"], ct) is not null)),

        // Upgrades: target kind (cluster or application), applicationId, name, state, nextDomain

        new(
            "upgrade.resume",
            "upgrade",
            "Resume into next domain",
            Risk.Confirm,
            (t, _) => $"Resume the upgrade of {t["name"]} into {t["nextDomain"]}",
            (s, t, _, ct) => t["kind"] == "cluster"
                ? s.Operations.ResumeClusterUpgradeAsync(t["nextDomain"], ct)
                : s.Operations.ResumeApplicationUpgradeAsync(t["applicationId"], t["nextDomain"], ct),
            Applies: t => t["state"] == nameof(UpgradeState.RollingForwardPending) && t["nextDomain"].Length > 0,
            Follow: (s, t, _, _) => async ct => Settle.Resumed(await UpgradeAsync(s, t, ct), t["nextDomain"]),
            FollowFor: UpgradeFollow),

        new(
            "upgrade.rollback",
            "upgrade",
            "Roll back",
            Risk.Destructive,
            (t, _) => $"Roll back the upgrade of {t["name"]}",
            (s, t, _, ct) => t["kind"] == "cluster"
                ? s.Operations.RollbackClusterUpgradeAsync(ct)
                : s.Operations.RollbackApplicationUpgradeAsync(t["applicationId"], ct),
            "Domains already upgraded go back to the previous version.",
            Applies: t => t["state"] is nameof(UpgradeState.RollingForwardInProgress) or nameof(UpgradeState.RollingForwardPending),
            // An application's rollback is a y/n.
            ConfirmText: t => t["kind"] == "cluster" ? t["context"] : null,
            Follow: (s, t, _, _) => async ct =>
            {
                var report = await UpgradeAsync(s, t, ct);
                return Settle.RollbackOutcome(report.State, report.FailureReason, report.CurrentDomain);
            },
            FollowFor: UpgradeFollow),

        // Cluster: target name, azureManaged ("true", "false" or "unknown")

        new(
            "cluster.upgrade",
            "cluster",
            "Upgrade",
            Risk.Destructive,
            (_, i) => ClusterUpgrades.Describe(
                i.Optional("codeVersion"),
                i.Optional("configVersion"),
                UpgradePlan.Find(i["mode"]),
                ClusterPolicy(i) is not null),
            null,
            "Nodes restart domain by domain on the new version or configuration.",
            // Azure's resource provider owns the upgrades of the clusters it manages.
            Applies: t => t.Optional("azureManaged") == "false",
            ConfirmText: t => t["name"],
            Inputs: _ =>
            [
                new("codeVersion", "Code version", "version"),
                new("configVersion", "Config version", "version"),
                new("mode", "Upgrade mode", "choice", UpgradeModes, "monitored-rollback"),
                .. PolicyInputs(cluster: true),
            ],
            Form: true,
            Check: (s, _, i, ct) => s.ClusterUpgrades.CheckAsync(
                i.Optional("codeVersion"),
                i.Optional("configVersion"),
                UpgradePlan.Find(i["mode"]),
                ClusterPolicy(i),
                ct),
            Start: (s, _, i, ct) => StartUpgradeAsync(
                async ct => await s.Inspector.FindClusterUpgradeAsync(ct) is { } progress
                    ? (UpgradeReport.From(progress),
                        (i.Optional("codeVersion") is not { } code || progress.CodeVersion == code)
                        && (i.Optional("configVersion") is not { } config || progress.ConfigVersion == config))
                    : (null, false),
                ct => s.ClusterUpgrades.StartAsync(
                    i.Optional("codeVersion"),
                    i.Optional("configVersion"),
                    UpgradePlan.Find(i["mode"]),
                    ClusterPolicy(i),
                    ct),
                ct),
            FollowFor: UpgradeFollow),

        new(
            "cluster.recover-all",
            "cluster",
            "Recover every partition in quorum loss",
            Risk.Destructive,
            (_, _) => "Recover all partitions in quorum loss",
            (s, _, _, ct) => s.Operations.RecoverAllPartitionsAsync(ct),
            "Every partition stuck in quorum loss is forced out; recent writes may be lost.",
            Power: true,
            ConfirmText: t => t["name"]),

        new(
            "cluster.recover-system",
            "cluster",
            "Recover system partitions",
            Risk.Destructive,
            (_, _) => "Recover system partitions in quorum loss",
            (s, _, _, ct) => s.Operations.RecoverSystemPartitionsAsync(ct),
            "System services stuck in quorum loss are forced out; recent writes may be lost.",
            Power: true,
            ConfirmText: t => t["name"]),

        .. LifecycleActions.All,
    ];

    private static readonly Dictionary<string, ActionDef> ById = All.ToDictionary(a => a.Id);

    public static ActionDef? Find(string id) => ById.GetValueOrDefault(id);

    /// <summary>What an action runs on, named as the CLI names it; a missing key is left empty rather than refused.</summary>
    public static string EntityOf(string kind, Args target)
    {
        string Key(string name) => target.Optional(name) ?? "";
        return kind switch
        {
            "node" => $"node/{Key("node")}",
            "replica" => $"replica/{Key("partitionId")}/{Key("replicaId")}",
            "partition" => $"partition/{Key("partitionId")}",
            "codepackage" => $"codepackage/{Key("node")}/{Key("application")}/{Key("servicePackage")}/{Key("codePackage")}",
            "type" => $"type/{Key("typeName")}@{Key("version")}",
            "store" => $"store:/{ImageStore.Normalize(Key("path"))}",
            "upgrade" => $"upgrade/{(Key("kind") == "cluster" ? "cluster" : Key("name"))}",
            "application" or "service" => Key("name"),
            _ => kind,
        };
    }

    /// <summary>The actions that apply to one entity in this session, power actions included.</summary>
    public static IEnumerable<ActionDef> Offered(ActionSession session, string kind, Args target)
    {
        if (session.ReadOnly)
        {
            return [];
        }
        // Until the system services are known, offer these; running them checks again.
        var faultAnalysis = session.KnownSystemServices?.FaultAnalysis ?? true;
        return All.Where(a => a.Kind == kind && (!a.NeedsFaultAnalysis || faultAnalysis) && (a.Applies?.Invoke(target) ?? true));
    }

    private static string Describe(Args replica) =>
        replica["role"] == "Instance" ? $"instance {replica["replicaId"]}" : $"{replica["role"].ToLowerInvariant()} replica {replica["replicaId"]}";

    private static string DescribeScale(Args service, Args inputs)
    {
        var (count, min) = ScaleSizes(service, inputs);
        return service["kind"] == nameof(ServiceKind.Stateful)
            ? $"Scale {service["name"]} to {Count(count, "replica")}" + (min is { } m ? $" (min {m})" : "")
            : $"Scale {service["name"]} to {(count == -1 ? "every node" : Count(count, "instance"))}";
    }

    private static Task ScaleAsync(ActionSession s, Args service, Args inputs, CancellationToken ct)
    {
        var (count, min) = ScaleSizes(service, inputs);
        return service["kind"] == nameof(ServiceKind.Stateful)
            ? s.Operations.ScaleStatefulServiceAsync(service["serviceId"], count, min, ct)
            : s.Operations.ScaleStatelessServiceAsync(service["serviceId"], count, ct);
    }

    /// <summary>The scale's target count and minimum (stateful, when given), refusing sizes that can't work.</summary>
    private static (int Count, int? Min) ScaleSizes(Args service, Args inputs)
    {
        var stateful = service["kind"] == nameof(ServiceKind.Stateful);
        var count = inputs.Int("count");
        ApplicationLifecycle.CheckCount(stateful, count);
        int? min = stateful && inputs.Optional("min") is not null ? inputs.Int("min") : null;
        if (min < 1)
        {
            throw SfxException.Invalid("Min replicas must be at least 1.");
        }
        if (min > count)
        {
            throw SfxException.Invalid($"Min replicas ({min}) can't be more than target replicas ({count}).");
        }
        return (count, min);
    }

    internal static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static int Positive(int n) => n > 0 ? n : throw SfxException.Invalid("Must be more than 0.");

    /// <summary>The "policy.*" inputs, without the prefix.</summary>
    private static Dictionary<string, string> PolicyFields(Args inputs) => inputs.Values
        .Where(kv => kv.Key.StartsWith(PolicyPrefix, StringComparison.Ordinal))
        .ToDictionary(kv => kv.Key[PolicyPrefix.Length..], kv => kv.Value);

    private const string PolicyPrefix = "policy.";

    /// <summary>The policy fields the upgrade uses, as "policy.*" inputs; those left out keep the cluster's defaults.</summary>
    private static IEnumerable<ActionInputDto> PolicyInputs(bool cluster) =>
        UpgradePolicy.Fields.Where(f => f.AppliesTo(cluster)).Select(f => new ActionInputDto(PolicyPrefix + f.Name, f.Label, f.Kind));

    private static UpgradePolicy? ClusterPolicy(Args inputs) =>
        UpgradePolicy.Parse(PolicyFields(inputs), UpgradePlan.Find(inputs["mode"]).Monitored, cluster: true);

    /// <summary>An application upgrade from its form: "version", "mode", "param:{name}" to set, "reset:{name}" to reset, "policy.*".</summary>
    private static ApplicationUpgradeRequest UpgradeRequest(Args inputs)
    {
        var plan = UpgradePlan.Find(inputs["mode"]);
        var set = inputs.Values
            .Where(kv => kv.Key.StartsWith("param:", StringComparison.Ordinal))
            .ToDictionary(kv => kv.Key["param:".Length..], kv => kv.Value);
        var reset = inputs.Values.Keys.Where(k => k.StartsWith("reset:", StringComparison.Ordinal)).Select(k => k["reset:".Length..]).ToList();
        return new ApplicationUpgradeRequest(inputs["version"], plan, set, reset, UpgradePolicy.Parse(PolicyFields(inputs), plan.Monitored));
    }

    /// <summary>Follows a scale until <see cref="Placed"/>; a scale to every node (-1) isn't followed, as it can't be counted.</summary>
    internal static Probe? ScaleFollow(ActionSession s, Args target, Args inputs) => inputs.Int("count") is -1
        ? null
        : Placed(s, target["serviceId"], null, _ => Task.FromResult((inputs.Int("count"), target["kind"] == nameof(ServiceKind.Stateful))));

    /// <summary>
    /// Every partition of the service (or just <paramref name="partitionId"/>) has the <paramref name="requested"/> number of
    /// replicas or instances ready; refused for an instance on every node (-1). A big service costs a call per partition,
    /// so it's recounted every partitions/100 seconds (at least every <see cref="ActionSession.PollInterval"/>); polls in
    /// between get the last count.
    /// </summary>
    public static Probe Placed(ActionSession s, string serviceId, string? partitionId, Func<CancellationToken, Task<(int Count, bool Stateful)>> requested)
    {
        (OperationPhase Phase, string Detail)? last = null;
        var next = DateTime.MinValue;
        return async ct =>
        {
            if (last is { } previous && DateTime.UtcNow < next)
            {
                return previous;
            }
            var (count, stateful) = await requested(ct);
            if (count == -1)
            {
                // Which nodes may host one is placement's call (constraints, capacity, node state), not something sfx can count.
                throw SfxException.Invalid("An instance on every node (-1) can't be counted as placed; wait for the service to be healthy instead.");
            }
            var partitions = (await s.Queries.GetPartitionsAsync(serviceId, ct)).Where(p => partitionId is null || p.Id.ToString() == partitionId).ToList();
            var counts = await ReadyCountsAsync(s, partitions, ct);
            next = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(s.PollInterval.TotalSeconds, partitions.Count / 100.0));
            last = Settle.Scale(count, counts, stateful);
            return last.Value;
        };
    }

    /// <summary>Per partition: its status and how many of its replicas or instances are ready, as <see cref="Settle.Scale"/> takes them.</summary>
    private static async Task<IReadOnlyList<(string Status, int Ready)>> ReadyCountsAsync(
        ActionSession s,
        IReadOnlyList<PartitionRow> partitions,
        CancellationToken ct) =>
        await Bounded.SelectAsync(partitions, async p =>
        {
            var replicas = await s.Queries.GetReplicasAsync(p.Id, ct);
            return (p.Status, replicas.Count(r => r.Status == nameof(ReplicaStatus.Ready) && CountedRoles.Contains(r.Role)));
        });

    private static Probe NodeReaches(ActionSession s, string node, string expected) => async ct =>
        Settle.NodeStatus(expected, (await s.Inspector.GetNodeAsync(node, ct)).NodeStatus?.ToString() ?? "");

    /// <summary>
    /// Starts an upgrade and follows the one it started: the report the cluster had before (however recent, and whatever
    /// it upgraded to) doesn't count, so a quick earlier upgrade to the same version isn't taken for this one.
    /// </summary>
    private static async Task<Probe?> StartUpgradeAsync(
        Func<CancellationToken, Task<(UpgradeReport? Report, bool Matches)>> read,
        Func<CancellationToken, Task> start,
        CancellationToken ct)
    {
        var before = (await read(ct)).Report?.Started;
        var started = DateTime.UtcNow;
        await start(ct);
        return async probeCt => await read(probeCt) is ({ } report, var matches) && report.Started != before
            ? Settle.UpgradeSince(report, matches, started)
            : (OperationPhase.Running, "Waiting for the upgrade to start.");
    }

    internal static async Task<UpgradeReport> UpgradeAsync(ActionSession s, Args target, CancellationToken ct) =>
        target["kind"] == "cluster"
            ? UpgradeReport.From(await s.Inspector.GetClusterUpgradeAsync(ct))
            : UpgradeReport.From(await s.Inspector.GetApplicationUpgradeAsync(target["applicationId"], ct));
}
