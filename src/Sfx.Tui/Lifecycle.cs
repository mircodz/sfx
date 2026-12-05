using System.Globalization;
using Cellar.Layout;
using Cellar.Terminal;
using Cellar.Text;
using Cellar.Theming;
using Cellar.Widgets;
using Microsoft.ServiceFabric.Common;
using Sfx.Core;
using Sfx.Core.Actions;
using static Sfx.Tui.Styles;

namespace Sfx.Tui;

public sealed record ApplicationTypeUse(ApplicationTypeRow Type, int Applications);

/// <summary>Application types, and the pages' own keys for creating applications and services and provisioning types.</summary>
public sealed partial class Views
{
    private static readonly KeySequence Create = "ctrl+n";

    public IResourceView ApplicationTypes() =>
        new ResourceView<ApplicationTypeUse>("application types", "types", ApplicationTypeUsesAsync, t => t.Type.Name + ":" + t.Type.Version)
            {
                Empty = "no application types; :provision <path> uploads one",
            }
            .HighlightingChanges()
            .Describing(DescribeApplicationType)
            .Acting(TypeActions())
            .Offering(
                [
                    new AppAction("page.provision", "Provision a package from this machine", () => host.Command("provision "))
                    {
                        Group = "Application types",
                        Keys = ["p"],
                        When = () => !session.ReadOnly,
                    },
                ])
            .Column("NAME", Constraint.Fill(2), t => Plain(t.Type.Name), t => t.Type.Name)
            .Column("VERSION", Constraint.Length(14), t => Plain(t.Type.Version), t => t.Type.Version)
            .Column("STATUS", Constraint.Length(14), t => TypeStatus(t.Type.Status), t => t.Type.Status)
            .Column(
                "APPS",
                Constraint.Length(5),
                t => t.Applications == 0 ? Muted("0") : Plain(t.Applications.ToString(CultureInfo.InvariantCulture)),
                t => t.Applications,
                Justify.Right)
            .Column(
                "PARAMS",
                Constraint.Length(7),
                t => Plain(t.Type.DefaultParameters.Count.ToString(CultureInfo.InvariantCulture)),
                t => t.Type.DefaultParameters.Count,
                Justify.Right)
            .Column("DETAILS", Constraint.Fill(2), t => Muted(t.Type.StatusDetails), t => t.Type.StatusDetails);

    private static StyledText TypeStatus(string status) => status switch
    {
        nameof(ApplicationTypeStatus.Available) => Colored(status, Theme.Current.Success),
        "Failed" => Colored(status, Theme.Current.Error),
        _ => Colored(status, Theme.Current.Warning),
    };

    private async Task<IReadOnlyList<ApplicationTypeUse>> ApplicationTypeUsesAsync(CancellationToken cancellationToken)
    {
        var apps = session.Queries.GetApplicationsAsync(cancellationToken);
        var types = await session.Queries.GetApplicationTypesAsync(cancellationToken);
        var used = (await apps).GroupBy(a => (a.TypeName, a.TypeVersion)).ToDictionary(g => g.Key, g => g.Count());
        return types.Select(t => new ApplicationTypeUse(t, used.GetValueOrDefault((t.Name, t.Version)))).ToList();
    }

    public IResourceView DescribeApplicationType(ApplicationTypeUse use)
    {
        var type = use.Type;
        return new DescribeView(
            "application type",
            $"{type.Name} {type.Version}",
            [
                Tab("Service types", async ct => Lines.Table(
                    ["NAME", "KIND", "MANIFEST", "VERSION"],
                    (await session.Queries.GetServiceTypesAsync(type.Name, type.Version, ct))
                        .Select(s => (IReadOnlyList<string>)[s.Name, s.Stateful ? "Stateful" : "Stateless", s.Manifest, s.ManifestVersion])
                        .ToList())),
                Tab("Parameters", _ => Task.FromResult(Lines.Fields(
                    type.DefaultParameters.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => new Field(p.Key, p.Value))))),
                Tab("Applications", async ct => Lines.Table(
                    ["NAME", "VERSION", "STATUS"],
                    (await session.Queries.GetApplicationsAsync(ct))
                        .Where(a => a.TypeName == type.Name)
                        .Select(a => (IReadOnlyList<string>)[a.Name, a.TypeVersion, a.Status])
                        .ToList())),
                Tab("Manifest", async ct => Lines.Text(await session.Inspector.GetApplicationManifestAsync(type.Name, type.Version, ct))),
            ],
            actions: Bind(TypeActions(), use, "Application type"));
    }

    private IEnumerable<AppAction> ApplicationPageActions() =>
    [
        new AppAction("page.create-application", "Create an application", CreateApplication)
        {
            Group = "Applications",
            Keys = [Create],
            Commands = ["create", "new"],
            When = () => !session.ReadOnly,
        },
    ];

    /// <summary>The services page's own actions: creating one, in an application that isn't the system's.</summary>
    private IEnumerable<AppAction> ServicePageActions(ApplicationRow app) =>
    [
        new AppAction("page.create-service", "Create a service", () => Act("application.create-service", ApplicationTarget(app)))
        {
            Group = "Services",
            Keys = [Create],
            Commands = ["create", "new"],
            When = () => host.Offers(Catalogue.Find("application.create-service")!, new Args(ApplicationTarget(app))),
        },
    ];

    /// <summary><c>ctrl+n</c> on the applications: picks an available type version, then its create form.</summary>
    private void CreateApplication() =>
        host.Load("reading the application types", ApplicationTypeUsesAsync, types =>
        {
            var available = types.Where(t => t.Type.Status == nameof(ApplicationTypeStatus.Available)).ToList();
            if (available.Count == 0)
            {
                host.Warn("no application type is provisioned; :provision <path> uploads one");
                return;
            }
            host.Pick("Create an application of", _ => Task.FromResult<IReadOnlyList<Choice>>(available.Select(CreateChoice).ToList()));
        });

    private Choice CreateChoice(ApplicationTypeUse use) =>
        new(
            $"{use.Type.Name} {use.Type.Version}",
            $"{use.Type.DefaultParameters.Count} parameters",
            () => Act("type.create-application", Targets.Type(use.Type, use.Applications > 0)));
}
