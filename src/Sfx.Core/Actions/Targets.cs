using System.Globalization;
using Microsoft.ServiceFabric.Common;

namespace Sfx.Core.Actions;

/// <summary>The target each kind of <see cref="Catalogue"/> action runs on, built the same way by every front end.</summary>
public static class Targets
{
    /// <param name="azureManaged">Null while unknown; cluster upgrades are only offered once it's known to be false.</param>
    public static Dictionary<string, string> Cluster(string name, bool? azureManaged) => new()
    {
        ["name"] = name,
        ["azureManaged"] = azureManaged switch { true => "true", false => "false", null => "unknown" },
    };

    public static Dictionary<string, string> Node(NodeRow node) => new() { ["node"] = node.Name, ["status"] = node.Status };

    /// <param name="serviceTypes">Its version's service types, for creating a service; null when they couldn't be read.</param>
    public static Dictionary<string, string> Application(ApplicationRow app, IEnumerable<ServiceTypeRow>? serviceTypes) => new()
    {
        ["applicationId"] = app.Id,
        ["name"] = app.Name,
        ["typeName"] = app.TypeName,
        ["version"] = app.TypeVersion,
        ["serviceTypes"] = serviceTypes is null ? "" : LifecycleActions.ServiceTypesTarget(serviceTypes),
    };

    /// <param name="description">Where the replica or instance counts come from; without it, scaling isn't offered.</param>
    public static Dictionary<string, string> Service(string serviceId, string applicationId, string name, string kind, ServiceDescription? description)
    {
        var (count, min) = description switch
        {
            StatefulServiceDescription f => (Text(f.TargetReplicaSetSize), Text(f.MinReplicaSetSize)),
            StatelessServiceDescription l => (Text(l.InstanceCount), ""),
            _ => ("", ""),
        };
        return new() { ["serviceId"] = serviceId, ["applicationId"] = applicationId, ["name"] = name, ["kind"] = kind, ["count"] = count, ["min"] = min };
    }

    public static Dictionary<string, string> Partition(string partitionId, string serviceId) =>
        new() { ["partitionId"] = partitionId, ["serviceId"] = serviceId };

    public static Dictionary<string, string> Replica(string partitionId, ReplicaRow replica, string serviceId, string serviceKind) => new()
    {
        ["partitionId"] = partitionId,
        ["replicaId"] = replica.Id,
        ["node"] = replica.NodeName,
        ["role"] = replica.Role,
        ["serviceId"] = serviceId,
        ["serviceKind"] = serviceKind,
    };

    public static Dictionary<string, string> CodePackage(
        string node,
        string applicationId,
        string application,
        string servicePackage,
        DeployedCodePackageRow codePackage) => new()
    {
        ["node"] = node,
        ["applicationId"] = applicationId,
        ["application"] = application,
        ["servicePackage"] = servicePackage,
        ["codePackage"] = codePackage.Name,
        ["instanceId"] = codePackage.InstanceId,
        ["activationId"] = codePackage.ActivationId,
    };

    /// <param name="context">Typed to confirm rolling back the cluster's upgrade.</param>
    public static Dictionary<string, string> Upgrade(UpgradeRow upgrade, string context) => new()
    {
        ["kind"] = upgrade.Kind,
        ["context"] = context,
        ["applicationId"] = upgrade.ApplicationId ?? "",
        ["name"] = upgrade.Name,
        ["state"] = upgrade.Report.State,
        ["nextDomain"] = upgrade.Report.NextDomain,
        ["plan"] = UpgradePlan.Of(upgrade.Report)?.Id ?? "",
    };

    public static Dictionary<string, string> Type(ApplicationTypeRow type, bool inUse)
    {
        var target = new Dictionary<string, string>
        {
            ["typeName"] = type.Name,
            ["version"] = type.Version,
            ["status"] = type.Status,
            ["inUse"] = inUse ? "true" : "false",
        };
        foreach (var (name, value) in type.DefaultParameters)
        {
            target[LifecycleActions.DefaultPrefix + name] = value;
        }
        return target;
    }

    public static Dictionary<string, string> StoreFile(string path, string name) => new()
    {
        ["path"] = path,
        ["name"] = name,
        ["entry"] = "file",
    };

    /// <param name="package">The package it holds; null when it holds none or that isn't known.</param>
    /// <param name="lookedIn">Whether it was looked into for a package; only top-level folders are.</param>
    public static Dictionary<string, string> StoreFolder(string path, string name, ImageStorePackage? package, bool lookedIn) => new()
    {
        ["path"] = path,
        ["name"] = name,
        ["entry"] = "folder",
        ["package"] = package switch
        {
            { Provisioned: not null } => "provisioned",
            not null => "unprovisioned",
            null when lookedIn => "none",
            null => "unknown",
        },
    };

    private static string Text(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
}
