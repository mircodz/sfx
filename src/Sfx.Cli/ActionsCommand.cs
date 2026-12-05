using System.Text.Json.Nodes;
using Sfx.Core;
using Sfx.Core.Actions;
using Sfx.Web;

namespace Sfx.Cli;

/// <summary><c>sfx actions &lt;entity&gt;</c>: the actions this context may run on it, as the browser offers them. Runs nothing.</summary>
internal static class ActionsCommand
{
    public const string Help = """
        usage: sfx actions <entity> [-o table|wide|json]

        The actions available on the entity in this context, and the arguments each takes (key=value). Runs nothing.
        A read-only context offers none. In JSON, "power" marks the riskiest, which the UIs keep behind power mode.
        <entity>: cluster, node/<name>, an application or service, partition/<id>, replica/<partition id>/<id>,
        type/<name>@<version> or store:/<path>.

          -o table|wide|json    how to print them (default: table); wide adds each action's warning
          --no-headers          leave out the header line
        """;

    public static Func<UiSession, CancellationToken, Task> Prepare(IReadOnlyList<string> args, CliOptions options, CliConsole console)
    {
        var name = HealthCommand.Single(args, "actions");
        var output = Scripting.OutputOf(options, ["table", "wide", "json"], "table");
        Scripting.Only(options, "actions", "--no-headers");
        var reference = EntityRef.Parse(name);
        return async (s, ct) =>
        {
            var entity = await new Resolver(s).ResolveAsync(reference, ct);
            var actions = await ActionsAsync(s, entity, ct);
            if (output == "json")
            {
                var list = new JsonArray();
                foreach (var action in actions)
                {
                    var node = Output.ToNode(action).AsObject();
                    node["power"] = Catalogue.Find(action.Id)!.Power;
                    list.Add(node);
                }
                Output.WriteJson(console.Out, list);
                return;
            }
            Output.Table(console, actions, Columns.Where(c => output == "wide" || !c.Wide).ToList(), !options.NoHeaders);
            if (s.ReadOnly)
            {
                console.Error.WriteLine("This context is read-only; it offers no actions.");
            }
        };
    }

    internal static async Task<IReadOnlyList<ActionDto>> ActionsAsync(UiSession s, Entity entity, CancellationToken ct)
    {
        // The UIs offer what needs a system service until they know; a command that runs once asks first.
        await s.GetSystemServicesAsync(ct);
        switch (entity)
        {
            case Entity.Cluster:
                var cluster = ApiReads.ClusterAsync(s, ct);
                var upgrade = await UpgradeAsync(s, entity, ct);
                return [.. (await cluster).Actions, .. upgrade?.Actions ?? []];
            case Entity.Node n:
                var node = (await ApiReads.NodesAsync(s, ct)).FirstOrDefault(x => x.Name == n.NodeName)
                    ?? throw CliFailure.NotFound($"There's no node {n.NodeName} on this cluster.");
                return node.Actions;
            case Entity.Application a:
                var app = await ApiReads.ApplicationAsync(s, a.Id, ct);
                return [.. app.Actions, .. app.Upgrade?.Actions ?? []];
            case Entity.Service v:
                return (await ApiReads.ServiceAsync(s, v.ApplicationId, v.Id, ct)).Actions;
            case Entity.Partition p:
                return (await ApiReads.PartitionAsync(s, p.ApplicationId, p.ServiceId, p.Id.ToString(), ct)).Actions;
            case Entity.Replica r:
                var partition = await ApiReads.PartitionAsync(s, r.Owner.ApplicationId, r.Owner.ServiceId, r.Owner.Id.ToString(), ct);
                var replica = partition.Replicas.FirstOrDefault(x => x.Id == r.Id)
                    ?? throw CliFailure.NotFound($"There's no replica {r.Id} in partition {r.Owner.Id}.");
                return replica.Actions;
            case Entity.AppType t:
                var versions = (await ApiReads.TypesAsync(s, ct)).Where(x => x.Name == t.TypeName && (t.Version is null || x.Version == t.Version)).ToList();
                return versions switch
                {
                    [var one] => one.Actions,
                    _ => throw CliFailure.Usage(
                        $"Actions are per version; give one of {string.Join(", ", versions.Select(x => $"type/{x.Name}@{x.Version}"))}."),
                };
            case Entity.StorePath { Path: var path }:
                return await StoreActionsAsync(s, path, ct);
            case Entity.CodePackage c:
                return (await CodePackageAsync(s, c, ct)).Actions;
            case Entity.Upgrade { Of: var of }:
                return (await UpgradeAsync(s, of, ct))?.Actions ?? [];
            default:
                return [];
        }
    }

    /// <summary>
    /// The upgrade of the cluster or of an application, if there's one on record. The cluster's is read alone, as some
    /// versions can't report one before its first upgrade.
    /// </summary>
    internal static async Task<UpgradeDto?> UpgradeAsync(UiSession s, Entity of, CancellationToken ct)
    {
        if (of is Entity.Application app)
        {
            return (await ApiReads.ApplicationAsync(s, app.Id, ct)).Upgrade;
        }
        return await s.Inspector.FindClusterUpgradeAsync(ct) is { } progress
            && new UpgradeRow("cluster", "cluster", null, "", UpgradeReport.From(progress)) is { StartedUtc: not null } row
                ? Dto.Upgrade(row, Api.UpgradeActions(s, row))
                : null;
    }

    internal static async Task<CodePackageDto> CodePackageAsync(UiSession s, Entity.CodePackage c, CancellationToken ct)
    {
        var found = (await ApiPackages.PackagesAsync(s, c.NodeName, ct))
            .Where(p => p.ApplicationId == c.App.Id && p.ServicePackage == c.ServicePackage)
            .SelectMany(p => p.CodePackages.Where(x => x.Name == c.CodePackageName))
            .ToList();
        return found switch
        {
            [var one] => one,
            [] => throw CliFailure.NotFound($"{c.NodeName} runs no code package {c.CodePackageName} of {c.App.AppName}'s {c.ServicePackage}."),
            _ => throw CliFailure.Usage($"{c.Name} runs {found.Count} times (one per activation); restart it from the browser or terminal UI."),
        };
    }

    private static async Task<IReadOnlyList<ActionDto>> StoreActionsAsync(UiSession s, string path, CancellationToken ct)
    {
        var normal = StoreCommand.Slashed(path);
        if (normal.Length == 0)
        {
            throw CliFailure.Usage("The store's root has no actions; give a folder or file in it.");
        }
        var parent = normal.LastIndexOf('/') is var slash and > 0 ? normal[..slash] : "";
        var listing = await ApiReads.StoreAsync(s, parent, ct);
        return listing.Folders.FirstOrDefault(f => StoreCommand.Slashed(f.Path) == normal)?.Actions
            ?? listing.Files.FirstOrDefault(f => StoreCommand.Slashed(f.Path) == normal)?.Actions
            ?? throw CliFailure.NotFound($"There's no {normal} in the image store.");
    }

    /// <summary>What <c>--arg</c> takes: <c>key=&lt;kind&gt;</c> or the choices, in brackets when it may be left out.</summary>
    internal static string Arguments(ActionDto action) => string.Join(' ', action.Inputs.Select(Argument));

    private static string Argument(ActionInputDto input)
    {
        var values = input switch
        {
            { Kind: "parameters" } => "param.<name>=<value>",
            { Choices: { Count: > 0 } choices } => $"{RunInputs.Key(input.Name)}={string.Join('|', choices.Select(c => c.Value))}",
            { Kind: "flag" } => $"{input.Name}=true|false",
            _ => $"{RunInputs.Key(input.Name)}=<{input.Kind}>",
        };
        return input.Required ? values : $"[{values}]";
    }

    private static readonly Column<ActionDto>[] Columns =
    [
        new("ID", a => a.Id),
        new("TITLE", a => a.Title),
        new("RISK", a => a.Risk),
        new("ARGS", Arguments),
        new("WARNING", a => a.Warning, Wide: true),
    ];
}
