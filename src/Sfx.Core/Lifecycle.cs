using System.Globalization;
using Microsoft.ServiceFabric.Client;
using Microsoft.ServiceFabric.Common;

namespace Sfx.Core;

/// <summary>A service to create: partitions are a singleton when 1, else uniform Int64 ranges over all keys.</summary>
/// <param name="Name">Its full name (fabric:/app/svc), or a name relative to the application ("svc").</param>
/// <param name="Count">Target replica set size when stateful, instance count when stateless (-1: one on every node).</param>
/// <param name="Persisted">For stateful services: whether replicas keep their state on disk.</param>
public sealed record NewService(string Name, string TypeName, bool Stateful, int Count, int Partitions = 1, bool Persisted = true)
{
    /// <summary>One replica short of the target can still write, but never fewer than one.</summary>
    public int MinReplicas => Math.Max(1, Count - 1);
}

/// <summary>
/// An application upgrade or parameter change: to <paramref name="TargetVersion"/> (its current version to change only
/// parameters), with today's parameters kept where the target still defines them.
/// </summary>
/// <param name="Set">Parameters to give these values.</param>
/// <param name="Reset">Parameters to take off the application, so they follow the target version's default again.</param>
/// <param name="Policy">Timeouts and health limits; null keeps the cluster's defaults and the manifest's health policy.</param>
public sealed record ApplicationUpgradeRequest(
    string TargetVersion,
    UpgradePlan Plan,
    IReadOnlyDictionary<string, string>? Set = null,
    IReadOnlyCollection<string>? Reset = null,
    UpgradePolicy? Policy = null);

/// <summary>What a checked application upgrade sends: the application's name, its parameters, and the target version's manifest.</summary>
public sealed record CheckedUpgrade(string Name, IReadOnlyDictionary<string, string> Parameters, string TargetManifest);

/// <summary>The parameters an application upgrade sends, and today's ones it drops because the target version doesn't define them.</summary>
public sealed record UpgradeParameters(IReadOnlyDictionary<string, string> Parameters, IReadOnlyList<string> Dropped);

/// <summary>
/// Application types, applications and services: provisioning (from the image store or a local package), creating,
/// upgrading and changing parameters, and steering running upgrades.
/// </summary>
/// <param name="defaultServicesUpgradeEnabled">
/// Whether the cluster lets upgrades change default services (ClusterManager/EnableDefaultServicesUpgrade); read from
/// the cluster manifest when needed if not given, so a caller can cache it.
/// </param>
public sealed class ApplicationLifecycle(IServiceFabricClient client, Func<CancellationToken, Task<bool>>? defaultServicesUpgradeEnabled = null)
{
    private readonly ClusterInspector _inspector = new(client);
    private readonly ClusterQueries _queries = new(client);
    private readonly ClusterOperations _operations = new(client);

    /// <summary>Registers an application package already in the image store, at its path relative to the store's root.</summary>
    /// <remarks>Provisioning continues in the background; the type shows as Provisioning until it's done.</remarks>
    public Task ProvisionAsync(string imageStorePath, CancellationToken cancellationToken)
    {
        var path = ImageStore.Normalize(imageStorePath);
        return path.Length == 0
            ? throw SfxException.Invalid("Give the image store path of the application package to provision.")
            : client.ApplicationTypes.ProvisionApplicationTypeAsync(
                new ProvisionApplicationTypeDescription(path, async: true),
                cancellationToken: cancellationToken);
    }

    /// <summary>Removes a provisioned type version. Refuses while applications still use it, naming them.</summary>
    public async Task UnprovisionAsync(string typeName, string typeVersion, CancellationToken cancellationToken)
    {
        await CheckUnprovisionAsync(typeName, typeVersion, cancellationToken);
        await client.ApplicationTypes.UnprovisionApplicationTypeAsync(
            typeName,
            new UnprovisionApplicationTypeDescriptionInfo(typeVersion, async: true),
            cancellationToken: cancellationToken);
    }

    /// <summary>Refuses what <see cref="UnprovisionAsync"/> would, changing nothing: a version applications still use.</summary>
    public async Task CheckUnprovisionAsync(string typeName, string typeVersion, CancellationToken cancellationToken)
    {
        var users = (await _queries.GetApplicationsAsync(cancellationToken))
            .Where(a => a.TypeName == typeName && a.TypeVersion == typeVersion)
            .Select(a => a.Name)
            .ToList();
        if (users.Count > 0)
        {
            throw SfxException.Conflict(
                $"{typeName} {typeVersion} is still used by {string.Join(", ", users)}. Upgrade or delete {(users.Count == 1 ? "it" : "them")} first.");
        }
    }

    /// <summary>
    /// Creates an application of a provisioned type version. Parameters left out take the type's defaults; one the type
    /// doesn't define is refused before asking the cluster.
    /// </summary>
    /// <param name="name">Its name, with or without "fabric:/".</param>
    public async Task CreateApplicationAsync(
        string name,
        string typeName,
        string typeVersion,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        var applicationName = ApplicationName(name);
        await CheckParametersAsync(typeName, typeVersion, parameters, cancellationToken);
        await client.Applications.CreateApplicationAsync(
            new ApplicationDescription(new ApplicationName(applicationName), typeName, typeVersion, parameters),
            cancellationToken: cancellationToken);
    }

    /// <summary>Refuses a type version that isn't provisioned, or a parameter it doesn't define.</summary>
    public async Task CheckParametersAsync(
        string typeName,
        string typeVersion,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        var defaults = await DefaultsAsync(typeName, typeVersion, cancellationToken);
        if (parameters.Keys.FirstOrDefault(k => !defaults.ContainsKey(k)) is { } unknown)
        {
            throw SfxException.Invalid($"{typeName} {typeVersion} has no parameter '{unknown}'.");
        }
    }

    /// <summary>The parameters the application sets; the others take its version's defaults.</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetParametersAsync(string applicationId, CancellationToken cancellationToken) =>
        (await _inspector.GetApplicationAsync(applicationId, cancellationToken)).Parameters ?? new Dictionary<string, string>();

    /// <summary>What an upgrade does, for a confirmation or a log: "Upgrade fabric:/app to 2.0.0 (monitored, roll back on failure), setting a".</summary>
    public static string Describe(string applicationName, ApplicationUpgradeRequest request) =>
        $"Upgrade {applicationName} to {request.TargetVersion} ({request.Plan.Title.ToLowerInvariant()})"
        + (request.Set is { Count: > 0 } set ? $", setting {string.Join(", ", set.Keys)}" : "")
        + (request.Reset is { Count: > 0 } reset ? $", resetting {string.Join(", ", reset)}" : "")
        + (request.Policy is null ? "" : ", custom policy");

    /// <summary>
    /// Upgrades an application, or changes its parameters (the same version). Today's parameters are kept where the
    /// target still defines them. Refuses, before the cluster would, a target that isn't provisioned, an unknown
    /// parameter, and a change to a default service that the cluster can't make: one that repartitions an existing
    /// service, or any while EnableDefaultServicesUpgrade is off.
    /// </summary>
    public async Task UpgradeAsync(string applicationId, ApplicationUpgradeRequest request, CancellationToken cancellationToken)
    {
        var upgrade = await CheckUpgradeAsync(applicationId, request, cancellationToken);
        try
        {
            await _operations.UpgradeApplicationAsync(
                applicationId,
                upgrade.Name,
                request.TargetVersion,
                upgrade.Parameters,
                request.Plan.Mode,
                request.Plan.OnFailure,
                request.Policy,
                upgrade.TargetManifest,
                cancellationToken);
        }
        catch (Exception ex) when (DefaultServices.IsRefusal(ex))
        {
            throw SfxException.Conflict(
                $"The cluster refused: version {request.TargetVersion} changes a default service, and this cluster doesn't let upgrades " +
                "change default services (ClusterManager/EnableDefaultServicesUpgrade is off, see aka.ms/upgrade-defaultservices).",
                ex);
        }
    }

    /// <summary>Refuses what <see cref="UpgradeAsync"/> would, changing nothing; returns what the upgrade sends.</summary>
    public async Task<CheckedUpgrade> CheckUpgradeAsync(string applicationId, ApplicationUpgradeRequest request, CancellationToken cancellationToken)
    {
        request.Policy?.Require(request.Plan.Monitored, cluster: false);
        var version = request.TargetVersion;
        var current = await _inspector.GetApplicationAsync(applicationId, cancellationToken);
        var name = current.Name?.ToString() ?? ClusterInspector.NameOf(applicationId);
        var versions = await _inspector.GetApplicationTypeVersionsAsync(current.TypeName, cancellationToken);
        var target = versions.FirstOrDefault(v => v.Version == version)
            ?? throw SfxException.Invalid($"Version {version} of {current.TypeName} isn't provisioned.");

        var today = current.Parameters ?? new Dictionary<string, string>();
        var targetDefaults = target.DefaultParameterList ?? new Dictionary<string, string>();
        var parameters = MergeParameters(today, targetDefaults, request.Set ?? new Dictionary<string, string>(), request.Reset ?? [], version).Parameters;

        // What a parameter is worth before and after, defaults included: one left unset follows the target
        // version's default, so a default that changed between versions changes the services that use it too.
        var currentDefaults = versions.FirstOrDefault(v => v.Version == current.TypeVersion)?.DefaultParameterList ?? new Dictionary<string, string>();
        var changed = DefaultServices.ChangedParameters(today, currentDefaults, parameters, targetDefaults);

        // Catch what the cluster would refuse with only "aka.ms/upgrade-defaultservices", and say why.
        // Only services that exist can be refused; default services new in the target version are simply created.
        var existing = (await _queries.GetServicesAsync(applicationId, cancellationToken))
            .Where(s => s.Name.Length > name.Length)
            .Select(s => s.Name[(name.Length + 1)..])
            .ToHashSet();
        var targetManifest = await _inspector.GetApplicationManifestAsync(current.TypeName, version, cancellationToken);
        bool? enabled = null;
        foreach (var use in DefaultServices.ParameterUses(targetManifest).Where(u => changed.Contains(u.Parameter) && existing.Contains(u.Service)))
        {
            if (use.Partitioning)
            {
                throw SfxException.Conflict(
                    $"{use.Parameter} sets how {use.Service} is partitioned ({use.Setting}), which can't change once the service exists. " +
                    "Repartitioning means creating the service again.");
            }
            if (!(enabled ??= await DefaultServicesUpgradeEnabledAsync(cancellationToken)))
            {
                throw SfxException.Conflict(
                    $"{use.Parameter} sets the {use.Setting} of the default service {use.Service}, and this cluster doesn't let " +
                    "upgrades change default services (ClusterManager/EnableDefaultServicesUpgrade is off). " +
                    (use.Setting is "InstanceCount" or "TargetReplicaSetSize" or "MinReplicaSetSize"
                        ? $"Scale {use.Service} instead."
                        : "Turn that setting on, or change the service directly."));
            }
        }
        return new CheckedUpgrade(name, parameters, targetManifest);
    }

    /// <summary>
    /// The parameters to upgrade with: today's ones the target version still defines, then <paramref name="set"/>, less
    /// <paramref name="reset"/>. A name the target doesn't define, or one both set and reset, is refused.
    /// </summary>
    /// <param name="version">The target version, for messages.</param>
    public static UpgradeParameters MergeParameters(
        IReadOnlyDictionary<string, string> current,
        IReadOnlyDictionary<string, string> targetDefaults,
        IReadOnlyDictionary<string, string> set,
        IReadOnlyCollection<string> reset,
        string version)
    {
        string Known(string name) => targetDefaults.ContainsKey(name) ? name : throw SfxException.Invalid($"Version {version} has no parameter '{name}'.");

        // A parameter the target dropped would make the cluster refuse, so it goes.
        var parameters = current.Where(kv => targetDefaults.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var dropped = Dropped(current, targetDefaults);
        foreach (var (name, value) in set)
        {
            parameters[Known(name)] = value;
        }
        foreach (var name in reset)
        {
            if (set.ContainsKey(name))
            {
                throw SfxException.Invalid($"'{name}' can't be both set and reset to its default.");
            }
            parameters.Remove(Known(name));
        }
        return new UpgradeParameters(parameters, dropped);
    }

    /// <summary>Parses "a=1; b=2" (also one per line); a value may contain '='.</summary>
    public static IReadOnlyDictionary<string, string> ParseParameters(string text)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in text.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = entry.IndexOf('=');
            if (equals <= 0)
            {
                throw SfxException.Invalid($"'{entry}' isn't name=value.");
            }
            parameters[entry[..equals].Trim()] = entry[(equals + 1)..].Trim();
        }
        return parameters;
    }

    /// <summary>Switches an application's running upgrade to another plan, e.g. from manual to automatic.</summary>
    public Task ChangeUpgradePlanAsync(string applicationId, UpgradePlan plan, CancellationToken cancellationToken) =>
        _operations.ChangeApplicationUpgradePlanAsync(applicationId, plan, cancellationToken);

    /// <summary>The upgrade domain the application's upgrade waits to start next; null when it isn't waiting for one.</summary>
    public async Task<string?> GetNextUpgradeDomainAsync(string applicationId, CancellationToken cancellationToken) =>
        ClusterUpgrades.NextDomain(UpgradeReport.From(await _inspector.GetApplicationUpgradeAsync(applicationId, cancellationToken)));

    /// <summary>Lets a manual upgrade move on into <paramref name="upgradeDomain"/>.</summary>
    public Task ResumeUpgradeAsync(string applicationId, string upgradeDomain, CancellationToken cancellationToken) =>
        _operations.ResumeApplicationUpgradeAsync(applicationId, upgradeDomain, cancellationToken);

    /// <summary>Lets a manual upgrade move on into the domain it waits for; returns that domain.</summary>
    public async Task<string> ResumeNextUpgradeDomainAsync(string applicationId, CancellationToken cancellationToken)
    {
        var domain = await GetNextUpgradeDomainAsync(applicationId, cancellationToken)
            ?? throw SfxException.Conflict($"The upgrade of {ClusterInspector.NameOf(applicationId)} isn't waiting to start an upgrade domain.");
        await ResumeUpgradeAsync(applicationId, domain, cancellationToken);
        return domain;
    }

    /// <summary>Rolls the running upgrade back: domains already upgraded go back to the previous version.</summary>
    public Task RollbackUpgradeAsync(string applicationId, CancellationToken cancellationToken) =>
        _operations.RollbackApplicationUpgradeAsync(applicationId, cancellationToken);

    /// <summary>
    /// Creates a service in an application. Refuses a type the application's version doesn't provide, or a stateful
    /// service of a stateless type and the other way round, and counts that can't work.
    /// </summary>
    public async Task CreateServiceAsync(string applicationId, NewService service, CancellationToken cancellationToken)
    {
        var applicationName = await CheckServiceAsync(applicationId, service, cancellationToken);
        await client.Services.CreateServiceAsync(applicationId, Description(applicationName, service), cancellationToken: cancellationToken);
    }

    /// <summary>Refuses what <see cref="CreateServiceAsync"/> would, changing nothing; returns the application's name.</summary>
    public async Task<string> CheckServiceAsync(string applicationId, NewService service, CancellationToken cancellationToken)
    {
        Check(service);
        var application = await _inspector.GetApplicationAsync(applicationId, cancellationToken);
        var types = await _queries.GetServiceTypesAsync(application.TypeName, application.TypeVersion, cancellationToken);
        var type = types.FirstOrDefault(t => t.Name == service.TypeName)
            ?? throw SfxException.Invalid($"{application.TypeName} {application.TypeVersion} has no service type {service.TypeName}.");
        CheckKind(type.Stateful, service);
        return application.Name?.ToString() ?? ClusterInspector.NameOf(applicationId);
    }

    /// <summary>The description the cluster gets for a new service; relative names are put under the application.</summary>
    public static ServiceDescription Description(string applicationName, NewService service)
    {
        var name = service.Name.Trim().StartsWith("fabric:/", StringComparison.Ordinal)
            ? service.Name.Trim()
            : $"{applicationName}/{service.Name.Trim().Trim('/')}";
        PartitionSchemeDescription partitions = service.Partitions <= 1
            ? new SingletonPartitionSchemeDescription()
            : new UniformInt64RangePartitionSchemeDescription(
                service.Partitions,
                long.MinValue.ToString(CultureInfo.InvariantCulture),
                long.MaxValue.ToString(CultureInfo.InvariantCulture));
        return service.Stateful
            ? new StatefulServiceDescription(
                new ServiceName(name),
                service.TypeName,
                partitions,
                targetReplicaSetSize: service.Count,
                minReplicaSetSize: service.MinReplicas,
                hasPersistedState: service.Persisted,
                applicationName: new ApplicationName(applicationName))
            : new StatelessServiceDescription(
                new ServiceName(name),
                service.TypeName,
                partitions,
                instanceCount: service.Count,
                applicationName: new ApplicationName(applicationName));
    }

    /// <summary>"fabric:/name" for what was typed, with or without "fabric:/"; refuses no name at all.</summary>
    public static string ApplicationName(string name)
    {
        var trimmed = name.Trim();
        var full = trimmed.StartsWith("fabric:/", StringComparison.Ordinal) ? trimmed.TrimEnd('/') : "fabric:/" + trimmed.Trim('/');
        return full.Length > "fabric:/".Length ? full : throw SfxException.Invalid("Give the application a name.");
    }

    /// <summary>Refuses, before asking the cluster, a new service without a name or type, or with counts that can't work.</summary>
    public static void Check(NewService service)
    {
        if (string.IsNullOrWhiteSpace(service.Name) || service.Name.Trim() == "fabric:/")
        {
            throw SfxException.Invalid("Give the service a name.");
        }
        if (string.IsNullOrWhiteSpace(service.TypeName))
        {
            throw SfxException.Invalid("Choose a service type.");
        }
        CheckCount(service.Stateful, service.Count);
        if (service.Partitions < 1)
        {
            throw SfxException.Invalid("A service needs at least 1 partition.");
        }
    }

    /// <summary>Today's parameters a version doesn't declare, which an upgrade to it drops.</summary>
    public static IReadOnlyList<string> Dropped(IReadOnlyDictionary<string, string> current, IReadOnlyDictionary<string, string> targetDefaults) =>
        current.Keys.Where(k => !targetDefaults.ContainsKey(k)).Order(StringComparer.Ordinal).ToList();

    /// <summary>The parameters of an application an upgrade to <paramref name="version"/> drops.</summary>
    public async Task<IReadOnlyList<string>> DroppedAsync(string applicationId, string version, CancellationToken cancellationToken)
    {
        var application = await _inspector.GetApplicationAsync(applicationId, cancellationToken);
        return Dropped(application.Parameters ?? new Dictionary<string, string>(), await DefaultsAsync(application.TypeName, version, cancellationToken));
    }

    /// <summary>The parameters a provisioned version declares, with their defaults.</summary>
    public async Task<IReadOnlyDictionary<string, string>> DefaultsAsync(string typeName, string typeVersion, CancellationToken cancellationToken)
    {
        var versions = await _inspector.GetApplicationTypeVersionsAsync(typeName, cancellationToken);
        var type = versions.FirstOrDefault(v => v.Version == typeVersion)
            ?? throw SfxException.Invalid($"Version {typeVersion} of {typeName} isn't provisioned.");
        return type.DefaultParameterList ?? new Dictionary<string, string>();
    }

    /// <summary>Refuses a stateful service of a stateless type, and the other way round.</summary>
    public static void CheckKind(bool typeStateful, NewService service)
    {
        if (typeStateful != service.Stateful)
        {
            throw SfxException.Invalid($"{service.TypeName} is a {(typeStateful ? "stateful" : "stateless")} service type.");
        }
    }

    /// <summary>Refuses a replica count below 1, or an instance count below 1 other than -1 (one on every node).</summary>
    public static void CheckCount(bool stateful, int count)
    {
        if (stateful ? count < 1 : count is 0 or < -1)
        {
            throw SfxException.Invalid(stateful
                ? "A stateful service needs at least 1 replica."
                : "A stateless service needs at least 1 instance, or -1 for one on every node.");
        }
    }

    private async Task<bool> DefaultServicesUpgradeEnabledAsync(CancellationToken cancellationToken) =>
        defaultServicesUpgradeEnabled is { } read
            ? await read(cancellationToken)
            : DefaultServices.UpgradeEnabled(await _inspector.GetClusterManifestAsync(cancellationToken));
}
