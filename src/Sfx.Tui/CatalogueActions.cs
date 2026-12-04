using System.Collections.Concurrent;
using Cellar.Terminal;
using Cellar.Widgets;
using Microsoft.ServiceFabric.Common;
using Sfx.Core;
using Sfx.Core.Actions;

namespace Sfx.Tui;

/// <summary>
/// The catalogue's actions on each kind of entity, on the targets the browser builds. The same key means the same thing
/// everywhere: ctrl+r restart, ctrl+k remove, ctrl+d delete, m move, x deactivate, a activate, s scale, e edit,
/// u upgrade, ctrl+n create, p provision, o go to the node. The rest have a <c>:</c> command, by default the action's verb.
/// </summary>
public sealed partial class Views
{
    private static readonly Dictionary<string, KeySequence[]> Keys = new()
    {
        ["replica.restart"] = ["ctrl+r"],
        ["replica.move"] = ["m"],
        ["replica.remove"] = ["ctrl+k"],
        ["node.activate"] = ["a"],
        ["node.deactivate"] = ["x"],
        ["node.restart"] = ["ctrl+r"],
        ["codepackage.restart"] = ["ctrl+r"],
        ["partition.restart"] = ["ctrl+r"],
        ["service.scale"] = ["s"],
        ["service.edit"] = ["e"],
        ["service.delete"] = ["ctrl+d"],
        ["application.upgrade"] = ["e"],
        ["application.delete"] = ["ctrl+d"],
        ["type.create-application"] = ["ctrl+n"],
        ["type.unprovision"] = ["ctrl+d"],
        ["cluster.upgrade"] = ["u"],
        ["store.provision"] = ["p"],
        ["store.delete"] = ["ctrl+d"],
    };

    private static readonly Dictionary<string, string[]> Commands = new()
    {
        ["replica.force-remove"] = ["remove-force"],
        ["node.remove-state"] = ["remove-node-state"],
        ["service.edit"] = ["edit", "settings"],
        ["application.upgrade"] = ["edit", "params"],
        ["type.create-application"] = ["create", "new"],
        ["upgrade.change-plan"] = ["upgrade-mode"],
        ["cluster.recover-all"] = ["recover"],
        ["store.provision"] = ["provision-folder"],
    };

    private readonly ConcurrentDictionary<string, Task<ServiceDescription>> _descriptions = new();
    private readonly ConcurrentDictionary<(string, string), Task<IReadOnlyList<ServiceTypeRow>>> _serviceTypes = new();

    public IReadOnlyList<EntityAction<NodeRow>> NodeActions() => Actions<NodeRow>("node", Targets.Node);

    public IReadOnlyList<EntityAction<ReplicaRow>> ReplicaActions(ServiceRow service, PartitionRow partition) =>
    [
        .. Actions<ReplicaRow>("replica", r => Targets.Replica(partition.Id.ToString(), r, service.Id, service.Kind)),
        new("row.goto-node", "Go to its node", r => r.NodeName.Length > 0, r => OpenNode(r.NodeName)) { Keys = ["o"], Commands = ["goto-node"] },
    ];

    public IReadOnlyList<EntityAction<PartitionRow>> PartitionActions(ServiceRow service) =>
        Actions<PartitionRow>("partition", p => Targets.Partition(p.Id.ToString(), service.Id));

    public IReadOnlyList<EntityAction<ServiceRow>> ServiceActions(ApplicationRow app) => Actions<ServiceRow>("service", s => ServiceTarget(app, s));

    public IReadOnlyList<EntityAction<ApplicationRow>> ApplicationActions() =>
        [.. Actions<ApplicationRow>("application", ApplicationTarget), UpgradeToNewest()];

    public IReadOnlyList<EntityAction<string>> ClusterActions() => Actions<string>("cluster", ClusterTarget);

    public IReadOnlyList<EntityAction<DeployedCodePackageRow>> CodePackageActions(string node, DeployedApplicationRow app, string servicePackage) =>
        Actions<DeployedCodePackageRow>("codepackage", c => Targets.CodePackage(node, app.Id, app.Name, servicePackage, c));

    public IReadOnlyList<EntityAction<ApplicationTypeUse>> TypeActions() => Actions<ApplicationTypeUse>("type", t => Targets.Type(t.Type, t.Applications > 0));

    public IReadOnlyList<EntityAction<UpgradeRow>> UpgradeActions() => Actions<UpgradeRow>("upgrade", u => Targets.Upgrade(u, session.Context.Name));

    public IReadOnlyList<EntityAction<StoreEntry>> StoreActions() =>
        Actions<StoreEntry>("store", e => e.Folder ? Targets.StoreFolder(e.Path, e.Name, e.Package, e.LookedIn) : Targets.StoreFile(e.Path, e.Name));

    /// <summary><c>u</c>: application.upgrade starting at the newest other version, where <c>e</c> starts at today's.</summary>
    private EntityAction<ApplicationRow> UpgradeToNewest()
    {
        var upgrade = Catalogue.Find("application.upgrade")!;
        return new(
            "application.upgrade-to-newest",
            "Upgrade",
            app => host.Offers(upgrade, new Args(ApplicationTarget(app))),
            app => host.UpgradeToNewest(upgrade, new Args(ApplicationTarget(app))))
        {
            Keys = ["u"],
            Commands = ["upgrade"],
        };
    }

    /// <summary>Runs an action of the catalogue on a target, e.g. from a page's own key.</summary>
    private void Act(string id, IReadOnlyDictionary<string, string> target)
    {
        var action = Catalogue.Find(id)!;
        var args = new Args(target);
        if (host.Offers(action, args))
        {
            host.Act(action, args);
        }
    }

    private static IEnumerable<AppAction> Bind<T>(IEnumerable<EntityAction<T>> actions, T subject, string group) =>
        actions.Select(a => a.Bind(subject, group));

    private List<EntityAction<T>> Actions<T>(string kind, Func<T, IReadOnlyDictionary<string, string>> target) =>
        Catalogue.All.Where(a => a.Kind == kind).Select(a => Bind(a, target)).ToList();

    private EntityAction<T> Bind<T>(ActionDef action, Func<T, IReadOnlyDictionary<string, string>> target) =>
        new(action.Id, action.Title, row => host.Offers(action, new Args(target(row))), row => host.Act(action, new Args(target(row))))
        {
            Keys = Keys.GetValueOrDefault(action.Id) ?? [],
            Commands = Commands.GetValueOrDefault(action.Id) ?? [action.Id[(action.Id.IndexOf('.') + 1)..]],
            RunAll = (rows, note, started) => host.ActOnAll(action, rows.Select(row => new Args(target(row))).ToList(), note, started),
        };

    private Dictionary<string, string> ClusterTarget(string name)
    {
        var managed = session.ClusterUpgrades.IsAzureManagedAsync(CancellationToken.None);
        return Targets.Cluster(name, managed.IsCompletedSuccessfully ? managed.Result : null);
    }

    /// <summary>With its version's service types, read when first needed after the applications were last listed.</summary>
    private Dictionary<string, string> ApplicationTarget(ApplicationRow app)
    {
        Task<IReadOnlyList<ServiceTypeRow>> Load((string Name, string Version) type) =>
            session.Queries.GetServiceTypesAsync(type.Name, type.Version, CancellationToken.None);
        return Targets.Application(app, IsSystem(app.Id) ? null : Known(_serviceTypes, (app.TypeName, app.TypeVersion), Load));
    }

    /// <summary>With counts from its description, read when first needed after the services were last listed.</summary>
    private Dictionary<string, string> ServiceTarget(ApplicationRow app, ServiceRow service)
    {
        Task<ServiceDescription> Load(string id) => session.Inspector.GetServiceDescriptionAsync(id, CancellationToken.None);
        return Targets.Service(service.Id, app.Id, service.Name, service.Kind, IsSystem(app.Id) ? null : Known(_descriptions, service.Id, Load));
    }

    private static bool IsSystem(string applicationId) => applicationId == ClusterQueries.SystemApplicationId;

    /// <summary>Null until loaded, or when loading failed.</summary>
    private static TValue? Known<TKey, TValue>(ConcurrentDictionary<TKey, Task<TValue>> cache, TKey key, Func<TKey, Task<TValue>> load)
        where TKey : notnull
        where TValue : class =>
        cache.GetOrAdd(key, load) is { IsCompletedSuccessfully: true } loaded ? loaded.Result : null;
}
