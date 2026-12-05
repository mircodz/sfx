using System.Text;
using Cellar.Layout;
using Cellar.Primitives;
using Cellar.Terminal;
using Cellar.Widgets;
using Microsoft.ServiceFabric.Common;
using Sfx.Core;
using Sfx.Core.Actions;
using Sfx.Core.Auth;
using Sfx.Tui;
using static Sfx.Tui.Styles;

namespace Sfx.Tests;

/// <summary><c>:provision</c> and <c>:upload</c> complete paths on this machine: folders and packages.</summary>
public sealed class PathCompletionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfx-paths-").FullName;

    public PathCompletionTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "pkgs", "VotingPkg"));
        Directory.CreateDirectory(Path.Combine(_dir, ".hidden"));
        File.WriteAllText(Path.Combine(_dir, "app.sfpkg"), "");
        File.WriteAllText(Path.Combine(_dir, "Build.ZIP"), "");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Folders_end_in_a_slash_and_only_packages_are_offered_among_files()
    {
        Assert.Equal(["app.sfpkg", "Build.ZIP", "pkgs/"], PathCompletion.Complete("", _dir));
        Assert.Equal(["pkgs/"], PathCompletion.Complete("P", _dir));
        Assert.Equal(["pkgs/VotingPkg/"], PathCompletion.Complete("pkgs/", _dir));
        Assert.Empty(PathCompletion.Complete("nope/", _dir));
    }

    [Fact]
    public void Hidden_entries_show_once_a_dot_is_typed()
    {
        Assert.DoesNotContain(".hidden/", PathCompletion.Complete("", _dir));
        Assert.Equal([".hidden/"], PathCompletion.Complete(".", _dir));
    }

    [Fact]
    public void Absolute_paths_keep_the_form_typed_and_the_home_folder_is_tilde()
    {
        var typed = _dir + "/pk";
        Assert.Equal([_dir + "/pkgs/"], PathCompletion.Complete(typed));
        Assert.Equal(["~/"], PathCompletion.Complete("~"));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, "pkgs"), PathCompletion.Expand("~/pkgs"));
        Assert.Equal(home, PathCompletion.Expand("~"));
        Assert.Equal(Path.Combine(_dir, "app.sfpkg"), PathCompletion.Expand("app.sfpkg", _dir));
    }

    [Theory]
    [InlineData("app.sfpkg", true)]
    [InlineData("app.SFPKG", true)]
    [InlineData("app.zip", true)]
    [InlineData("app.tar", false)]
    public void Packages_are_sfpkg_or_zip(string name, bool package) => Assert.Equal(package, PathCompletion.IsPackage(name));
}

/// <summary>The shell's new keys and commands, and what they complete.</summary>
public sealed class ShellFeatureKeymapTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfx-shell-").FullName;
    private readonly App _app = new(new FakeTerminal());

    public void Dispose()
    {
        _app.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private Shell Shell(bool readOnly = false)
    {
        var store = ContextStore.Load(Path.Combine(_dir, "config.toml"));
        var context = new ClusterContext("dev", "http://127.0.0.1:1", [], new AuthOptions(), ReadOnly: readOnly);
        var session = new ClusterSession(context, new Uri("http://127.0.0.1:1"), new ClusterQueries(null!));
        return new Shell(_app, session, new SessionPool(new ClusterConnector(BuiltInAuth.Providers)), store, TimeSpan.Zero);
    }

    private static KeyEvent Char(char c, KeyModifiers modifiers = KeyModifiers.None) => new(Key.Char, new Rune(c), modifiers);

    [Fact]
    public void The_contexts_page_gets_the_keys_and_gives_them_back()
    {
        var shell = Shell();
        Assert.False(shell.ContextsTable.HasFocus);

        Assert.True(shell.Keymap.RunCommand("ctx"));
        // A table ignores keys without focus, so arrows did nothing on the contexts page.
        Assert.True(shell.ContextsTable.HasFocus);

        Assert.True(shell.Keymap.RunCommand("back"));
        Assert.False(shell.ContextsTable.HasFocus);
    }

    [Fact]
    public void Find_and_the_last_error_have_keys()
    {
        var keymap = Shell().Keymap;

        Assert.Equal("find", keymap.Find(Char('f', KeyModifiers.Control))?.Id);
        Assert.Equal("last-error", keymap.Find(Char('!'))?.Id);
    }

    [Theory]
    [InlineData("find voting", "find", "voting")]
    [InlineData("f _Node_1", "find", "_Node_1")]
    [InlineData("error", "last-error", null)]
    [InlineData("health", "go.health", null)]
    [InlineData("unhealthy", "go.health", null)]
    [InlineData("cluster-health", "go.cluster-health", null)]
    [InlineData("types", "go.types", null)]
    [InlineData("apptypes", "go.types", null)]
    [InlineData("store", "go.store", null)]
    [InlineData("imagestore", "go.store", null)]
    [InlineData("provision ~/pkgs/Voting.sfpkg", "provision", "~/pkgs/Voting.sfpkg")]
    public void New_commands_match_with_their_argument(string text, string id, string? argument)
    {
        var match = Shell().Keymap.FindCommand(text);

        Assert.NotNull(match);
        Assert.Equal(id, match.Value.Action.Id);
        Assert.Equal(argument, match.Value.Argument);
    }

    [Fact]
    public void Provisioning_is_not_offered_on_a_read_only_context()
    {
        Assert.Null(Shell(readOnly: true).Keymap.FindCommand("provision x"));
        Assert.NotNull(Shell(readOnly: true).Keymap.FindCommand("types"));
    }

    [Fact]
    public void Provision_completes_folders_and_packages_on_this_machine()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "VotingPkg"));
        File.WriteAllText(Path.Combine(_dir, "Voting.sfpkg"), "");
        File.WriteAllText(Path.Combine(_dir, "readme.md"), "");
        var shell = Shell();
        var source = new KeymapCompletionSource(shell.Keymap) { Arguments = shell.Arguments };

        var items = source.Complete($"provision {_dir}/Vot").Select(i => i.Text).ToList();

        Assert.Equal([$"provision {_dir}/Voting.sfpkg", $"provision {_dir}/VotingPkg/"], items);
    }
}

/// <summary>The summary line, what's unhealthy, and find: each opens where the entity is.</summary>
public class OverviewPageTests
{
    private readonly FakeHost _host = new();
    private readonly Views _views;

    public OverviewPageTests() => _views = new Views(_host.Session, _host);

    private static readonly NodeRow Node1 = new("_Node_1", "10.0.0.4", "FrontEnd", "Up", HealthState.Ok, "0", "fd:/0", true, "10.0", null, "id1");
    private static readonly ApplicationRow Voting = new("Voting", "fabric:/Voting", "VotingType", "1.0.0", "Ready", HealthState.Ok);
    private static readonly ServiceRow Web = new("Voting~Web", "fabric:/Voting/Web", "WebType", "Stateless", "Active", HealthState.Ok);
    private static readonly PartitionRow Partition = new(
        PartitionId.Parse("2d5a8f0e-0000-4000-8000-000000000001"),
        "Stateless",
        "Singleton",
        "Ready",
        HealthState.Ok,
        "1");

    private static readonly IReadOnlyList<SearchHit> Index =
    [
        new("node", Node1.Name, Node: Node1),
        new("application", Voting.Name, Application: Voting),
        new("service", Web.Name, Application: Voting, Service: Web),
    ];

    [Fact]
    public void The_summary_line_counts_each_kind_with_its_warnings_and_errors()
    {
        var summary = new ClusterSummary(
            "10.1.2",
            new HealthReport(HealthState.Warning, [], []),
            [
                new HealthCount("Node", 4, 1, 0),
                new HealthCount("Application", 2, 0, 1),
                new HealthCount("Service", 7, 0, 0),
            ]);

        Assert.Equal(" Warning  ·  5 nodes W1  ·  3 apps E1  ·  7 services  ·  v10.1.2", Views.SummaryLine(summary).PlainText);
    }

    [Fact]
    public void Find_lists_matches_and_opens_the_hit_under_its_parents_with_rows_selected()
    {
        var choices = _views.SearchChoices(Index, "web");

        var choice = Assert.Single(choices);
        Assert.Equal("fabric:/Voting/Web", choice.Title);
        Assert.Equal("service · WebType", choice.Subtitle);

        choice.Pick();
        var (_, pages, replace) = Assert.Single(_host.Opens);
        Assert.True(replace);
        Assert.Equal(3, pages.Count);
        Assert.IsType<ResourceView<ApplicationRow>>(pages[0]);
        Assert.IsType<ResourceView<ServiceRow>>(pages[1]);
        Assert.IsType<ResourceView<PartitionRow>>(pages[2]);
    }

    [Fact]
    public void Nodes_are_found_by_address_and_open_on_their_page()
    {
        var choice = Assert.Single(_views.SearchChoices(Index, "10.0.0.4"));
        Assert.Equal("_Node_1  10.0.0.4", choice.Title);
        Assert.Equal("node · FrontEnd", choice.Subtitle);

        var pages = _views.PathTo(Index[0]);
        Assert.Equal(2, pages.Count);
        Assert.IsType<ResourceView<NodeRow>>(pages[0]);
    }

    [Fact]
    public void A_partition_goes_all_the_way_down_to_its_replicas()
    {
        var pages = _views.PathTo(new SearchHit("partition", "p", Application: Voting, Service: Web, Partition: Partition));

        Assert.Equal(4, pages.Count);
        Assert.IsType<ResourceView<ReplicaRow>>(pages[3]);
    }

    [Fact]
    public void A_guid_is_looked_up_as_a_partition_and_nothing_is_listed_while_the_index_loads()
    {
        var choice = Assert.Single(_views.SearchChoices(null, " 2d5a8f0e-0000-4000-8000-000000000001 "));
        Assert.Equal("partition 2d5a8f0e-0000-4000-8000-000000000001", choice.Title);
        Assert.Empty(_views.SearchChoices(null, "web"));
        Assert.Empty(_views.SearchChoices(Index, "   "));
    }

    [Fact]
    public void The_search_box_follows_what_is_typed_and_enter_opens_the_selected_result()
    {
        var opened = new List<string>();
        var closed = 0;
        var picker = new SearchPicker(query => query.Length == 0 ? [] :
            [new Choice("a " + query, null, () => opened.Add("a")), new Choice("b " + query, null, () => opened.Add("b"))])
        {
            OnClose = () => closed++,
        };
        Assert.Empty(picker.Results);

        foreach (var c in "web")
        {
            picker.OnEvent(new KeyEvent(Key.Char, new Rune(c), KeyModifiers.None));
        }
        Assert.Equal("web", picker.Query);
        Assert.Equal(["a web", "b web"], picker.Results.Select(r => r.Title));

        picker.OnEvent(new KeyEvent(Key.Down, default, KeyModifiers.None));
        picker.OnEvent(new KeyEvent(Key.Enter, default, KeyModifiers.None));
        Assert.Equal(["b"], opened);
        Assert.Equal(1, closed);
    }

    [Fact]
    public void A_replica_goes_to_its_node_with_o()
    {
        var service = Web with { Kind = "Stateful" };
        var replica = new ReplicaRow("131", "_Node_2", "Primary", "Ready", HealthState.Ok, "addr");
        var action = _views.ReplicaActions(service, Partition).Single(a => a.Title == "Go to its node");

        // Not a change to the cluster: nothing to confirm.
        Assert.Null(Catalogue.Find(action.Id));
        Assert.Equal("o", Assert.Single(action.Keys).ToString());
        Assert.True(action.Applies(replica));
    }
}

/// <summary>Application types: creating an application of one, unprovisioning, and provisioning a package from this machine.</summary>
public sealed class ApplicationTypeFlowTests : IDisposable
{
    private readonly FakeHost _host = new();
    private readonly Views _views;
    private readonly string _package = LocalPackageTests.PackageFolder("VotingType", "2.0.0");

    public ApplicationTypeFlowTests() => _views = new Views(_host.Session, _host);

    public void Dispose() => Directory.Delete(_package, recursive: true);

    private static readonly ApplicationTypeRow VotingType = new(
        "VotingType",
        "1.0.0",
        "Available",
        new Dictionary<string, string> { ["Web_InstanceCount"] = "-1", ["Port"] = "8080" });

    private static readonly ActionDef Create = Catalogue.Find("type.create-application")!;

    private static Args Type(ApplicationTypeRow type, bool inUse = false) => new(Targets.Type(type, inUse));

    [Fact]
    public async Task The_create_form_lists_the_type_s_parameters_with_their_defaults_and_can_be_submitted_as_it_is()
    {
        var form = await ActionForms.LoadAsync(_host.Session, Create, Type(VotingType), newest: false, CancellationToken.None);

        Assert.Equal(["name", "param:Port", "param:Web_InstanceCount"], form.Fields.Select(f => f.Key));
        Assert.Equal("fabric:/", form.Fields[0].Value);
        Assert.Equal("8080", form.Fields.Single(f => f.Key == "param:Port").Value);
        Assert.True(form.AllowUnchanged);
    }

    [Fact]
    public void Creating_says_which_parameters_were_changed()
    {
        var form = ActionForms.Generic(Create.Inputs!(Type(VotingType)));
        form.Fields.Single(f => f.Key == "name").Value = "sfx-test-voting";
        form.Fields.Single(f => f.Key == "param:Port").Value = "9090";

        Assert.Equal("Create fabric:/sfx-test-voting (VotingType 1.0.0), setting Port", Create.Describe(Type(VotingType), new Args(form.Inputs())));
        Assert.Equal(["Name  fabric:/ → sfx-test-voting", "Port  8080 → 9090"], ActionForms.Changes(form.Fields).Select(c => c.PlainText));
    }

    [Fact]
    public void Creating_without_a_name_is_refused_before_asking_the_cluster()
    {
        var refused = Assert.Throws<SfxException>(() => Create.Describe(Type(VotingType), new Args(new Dictionary<string, string> { ["name"] = "fabric:/" })));

        Assert.Equal("Give the application a name.", refused.Message);
    }

    [Fact]
    public void Types_offer_create_while_available_and_unprovision_when_unused_with_the_version_to_type()
    {
        _host.Power = true;
        var actions = _views.TypeActions();
        bool Offers(string id, ApplicationTypeUse use) => actions.Single(a => a.Id == id).Applies(use);

        Assert.True(Offers("type.create-application", new(VotingType, 0)));
        Assert.False(Offers("type.create-application", new(VotingType with { Status = "Provisioning" }, 0)));
        Assert.False(Offers("type.unprovision", new(VotingType, 2)));

        actions.Single(a => a.Id == "type.unprovision").Run(new(VotingType, 0));
        var (action, target) = Assert.Single(_host.Acts);
        Assert.Equal("Unprovision VotingType 1.0.0", action.Describe(target, target));
        Assert.Equal(Risk.Destructive, action.Risk);
        Assert.Equal("1.0.0", action.ConfirmText!(target));
    }

    [Fact]
    public async Task Provisioning_a_local_package_says_where_it_goes_uploads_and_provisions_it()
    {
        var provisioned = false;
        var cluster = new FakeCluster()
            .Paged<ApplicationTypeInfo>("GetApplicationTypeInfoListByNameAsync")
            .On("GetImageStoreConnectionStringAsync", "fabric:ImageStore")
            .OnCall("UploadFileAsync")
            .OnCall("ProvisionApplicationTypeAsync", _ => provisioned = true)
            .On("GetApplicationTypeInfoListAsync", _ => new PagedData<ApplicationTypeInfo>(
                new ContinuationToken(""),
                provisioned ? [new ApplicationTypeInfo("VotingType", "2.0.0", status: ApplicationTypeStatus.Available)] : []));
        using var tui = new TuiHarness(cluster);

        await tui.Ui(() => tui.Shell.Keymap.RunCommand("provision " + _package));
        var dialog = await tui.Dialog<ConfirmDialog>();
        Assert.Equal("test: Upload VotingType 2.0.0 to VotingType_2.0.0 and provision it", dialog.Headline);
        Assert.Equal([$"From  {_package}", "To    image store › VotingType_2.0.0"], dialog.Details.Select(d => d.PlainText));
        tui.Type("y");

        await tui.Until(() => tui.Log.Length == 2, "the upload to finish");
        Assert.Equal(4, cluster.CallsTo("UploadFileAsync").Count);
        Assert.EndsWith("\tdone", tui.Log[1]);
    }

    /// <summary>Answers what the shell loads on start, so no other error can replace the one a test checks.</summary>
    private static FakeCluster Started() => new FakeCluster()
        .Paged<NodeInfo>("GetNodeInfoListAsync")
        .Paged<ServiceInfo>("GetServiceInfoListAsync")
        .On("GetClusterVersionAsync", new ClusterVersion("10.1.2"))
        .On("GetClusterHealthAsync", new ClusterHealth(HealthState.Ok))
        .On("GetClusterManifestAsync", new ClusterManifest("<ClusterManifest xmlns=\"http://schemas.microsoft.com/2011/01/fabric\" />"));

    [Fact]
    public async Task A_folder_upload_to_a_reserved_store_path_is_refused_before_it_is_confirmed()
    {
        var store = Directory.CreateDirectory(Path.Combine(_package, "Store")).FullName;
        using var tui = new TuiHarness(Started());
        var upload = await tui.Ui(() => tui.Shell.Views.ImageStoreRoot().Actions.Single(a => a.Id == ImageStore.UploadActionId));

        await tui.Ui(() => upload.Run(store));

        await tui.Message("Store is reserved for the cluster's own copies");
        Assert.Null(await tui.Ui(() => tui.App.TopOverlay));
        Assert.Empty(tui.Log);
    }

    [Fact]
    public async Task A_package_that_cannot_be_read_is_reported()
    {
        using var tui = new TuiHarness(Started());

        await tui.Ui(() => tui.Shell.Keymap.RunCommand("provision /nowhere/at/all/Voting.sfpkg"));

        await tui.Message("reading /nowhere/at/all/Voting.sfpkg:");
        Assert.Empty(tui.Log);
    }
}

/// <summary>One form edits an application's parameters or upgrades it; the review says what changes.</summary>
public class ApplicationUpgradeFormTests
{
    private readonly FakeHost _host = new();
    private readonly Views _views;

    public ApplicationUpgradeFormTests() => _views = new Views(_host.Session, _host);

    private static readonly ApplicationRow App = new("Voting", "fabric:/Voting", "VotingType", "1.0.0", "Ready", HealthState.Ok);

    private static readonly Args Target = new(Targets.Application(App, null));

    private static readonly ActionDef Upgrade = Catalogue.Find("application.upgrade")!;

    private static readonly ApplicationTypeRow V1 = new("VotingType", "1.0.0", "Available", new Dictionary<string, string> { ["A"] = "1", ["B"] = "2" });
    private static readonly ApplicationTypeRow V2 = new("VotingType", "2.0.0", "Available", new Dictionary<string, string> { ["B"] = "2", ["C"] = "3" });
    private static readonly ApplicationTypeRow V10 = new("VotingType", "10.0.0", "Available", new Dictionary<string, string> { ["B"] = "2" });

    private static ActionForm Form(params ApplicationTypeRow[] versions) => Form(newest: false, versions);

    private static ActionForm Form(bool newest, params ApplicationTypeRow[] versions) =>
        ActionForms.ApplicationUpgrade(Target, versions, new Dictionary<string, string> { ["A"] = "x" }, newest);

    private static FormField Field(ActionForm form, string key) => form.Fields.Single(f => f.Key == key);

    private static string Describe(ActionForm form) => Upgrade.Describe(Target, new Args(form.Inputs()));

    [Fact]
    public void The_form_starts_at_today_s_version_and_lists_every_parameter_of_any_version()
    {
        var form = Form(V1, V2, V10);

        Assert.Equal("1.0.0", Field(form, "version").Value);
        Assert.Equal(["1.0.0", "2.0.0", "10.0.0"], Field(form, "version").Choices);
        Assert.Equal(UpgradePlan.MonitoredRollback.Title, Field(form, "mode").Value);
        Assert.Equal(["param:A", "param:B", "param:C"], form.Fields.Where(f => f.Key.StartsWith("param:", StringComparison.Ordinal)).Select(f => f.Key));
        Assert.Equal("x", Field(form, "param:A").Value);
        Assert.Equal("default 1", Field(form, "param:A").Note);
        Assert.Equal("in 2.0.0", Field(form, "param:C").Note);
        Assert.Contains(form.Fields, f => f.Key == "policy.healthCheckWait");
        Assert.False(form.AllowUnchanged);
    }

    [Fact]
    public void Upgrading_starts_at_the_newest_other_version_or_is_refused_without_one()
    {
        var form = Form(newest: true, V1, V2, V10);

        Assert.Equal("10.0.0", Field(form, "version").Value);
        Assert.Equal(["Version  1.0.0 → 10.0.0"], ActionForms.Changes(form.Fields).Select(c => c.PlainText));
        Assert.Equal("Upgrade fabric:/Voting to 10.0.0 (monitored, roll back on failure)", Describe(form));
        Assert.Contains(":provision", Assert.Throws<SfxException>(() => Form(newest: true, V1)).Message);
    }

    [Fact]
    public void A_parameter_change_is_an_upgrade_to_the_same_version_that_sets_and_resets()
    {
        var form = Form(V1, V2);
        Field(form, "param:A").Value = "";
        Field(form, "param:B").Value = "5";

        Assert.Equal("Upgrade fabric:/Voting to 1.0.0 (monitored, roll back on failure), setting B, resetting A", Describe(form));
    }

    [Fact]
    public void Another_version_and_plan_are_sent_by_their_ids()
    {
        var form = Form(V1, V2);
        Field(form, "version").Value = "2.0.0";
        Field(form, "mode").Value = UpgradePlan.UnmonitoredManual.Title;

        Assert.Equal(UpgradePlan.UnmonitoredManual.Id, form.Inputs()["mode"]);
        Assert.Equal("Upgrade fabric:/Voting to 2.0.0 (unmonitored, manual)", Describe(form));
    }

    [Fact]
    public void Policies_take_durations_in_seconds_and_a_bad_one_is_refused()
    {
        var form = Form(V1, V2);
        Field(form, "policy.healthCheckWait").Value = "5m";
        Field(form, "policy.forceRestart").Value = "true";
        Field(form, "policy.maxPercentUnhealthyServices").Value = "20";

        var inputs = form.Inputs();
        Assert.Equal("300", inputs["policy.healthCheckWait"]);
        Assert.Equal("true", inputs["policy.forceRestart"]);
        Assert.Equal("20", inputs["policy.maxPercentUnhealthyServices"]);
        Assert.DoesNotContain("policy.considerWarningAsError", inputs.Keys);
        Assert.EndsWith(", custom policy", Describe(form));

        Field(form, "policy.upgradeTimeout").Value = "soon";
        Assert.Contains("duration", Assert.Throws<SfxException>(form.Inputs).Message);
        Assert.DoesNotContain(ActionForms.ClusterUpgrade(Options).Fields, f => f.Key == "policy.maxPercentUnhealthyServices");
    }

    private static readonly ClusterUpgradeOptions Options = new("10.0", "1", ["10.1", "10.0"], ["2", "1"], false, null);

    [Fact]
    public void A_cluster_upgrade_offers_the_other_provisioned_versions_or_keeping_today_s()
    {
        var form = ActionForms.ClusterUpgrade(Options);

        Assert.Equal(["keep", "10.1"], Field(form, "codeVersion").Choices);
        Assert.Equal(["keep", "2"], Field(form, "configVersion").Choices);
        Assert.Equal("now 10.0", Field(form, "codeVersion").Note);
        Assert.Contains(form.Fields, f => f.Key == "policy.maxPercentUnhealthyNodes");

        Field(form, "codeVersion").Value = "10.1";
        Assert.Equal(new Dictionary<string, string> { ["codeVersion"] = "10.1", ["mode"] = UpgradePlan.MonitoredRollback.Id }, form.Inputs());
        Assert.Throws<SfxException>(() => ActionForms.ClusterUpgrade(Options with { CodeVersions = ["10.0"], ConfigVersions = ["1"] }));
    }

    [Theory]
    [InlineData('e')]
    [InlineData('u')]
    public async Task E_edits_an_application_at_its_version_and_u_upgrades_it_to_the_newest(char key)
    {
        var page = new ResourceView<ApplicationRow>("applications", "apps", _ => Task.FromResult<IReadOnlyList<ApplicationRow>>([App]), a => a.Id)
            .Acting(_views.ApplicationActions())
            .Column("NAME", Constraint.Fill(1), a => Plain(a.Name), a => a.Name);
        (await page.LoadAsync(CancellationToken.None))();
        page.Widget.Render(new Cellar.Rendering.Surface(60, 10), new Rect(0, 0, 60, 10));
        var keymap = new Keymap();
        keymap.AddScope("page", () => page.Actions);

        var press = new KeyEvent(Key.Char, new Rune(key), KeyModifiers.None);

        Assert.Equal(key == 'u' ? "application.upgrade-to-newest" : "application.upgrade", keymap.Find(press)?.Id);
        Assert.True(keymap.Handle(press));
        Assert.Equal(key == 'u' ? (0, 1) : (1, 0), (_host.Acts.Count, _host.Upgrades.Count));
    }

    [Fact]
    public async Task Ctrl_n_creates_an_application_or_a_service_unless_read_only()
    {
        var cluster = new FakeCluster()
            .On("GetServiceTypeInfoListAsync", new[] { new ServiceTypeInfo(new StatelessServiceTypeDescription(false, "WebType"), "WebPkg", "1.0.0") });
        var host = new FakeHost(cluster.Session());
        var views = new Views(host.Session, host);
        var ctrlN = new KeyEvent(Key.Char, new Rune('n'), KeyModifiers.Control);
        static Keymap Of(IResourceView page)
        {
            var keymap = new Keymap();
            keymap.AddScope("page", () => page.Actions);
            return keymap;
        }

        Assert.Equal("page.create-application", Of(views.Applications()).Find(ctrlN)?.Id);
        // Offered once the version's service types, read when first asked, are known.
        for (var i = 0; i < 100 && Of(views.Services(App)).Find(ctrlN) is null; i++)
        {
            await Task.Delay(10);
        }
        Assert.Equal("page.create-service", Of(views.Services(App)).Find(ctrlN)?.Id);
        Assert.Null(Of(views.Services(App with { Id = ClusterQueries.SystemApplicationId })).Find(ctrlN));

        var readOnly = new FakeHost(readOnly: true);
        var readOnlyViews = new Views(readOnly.Session, readOnly);
        Assert.Null(Of(readOnlyViews.Applications()).Find(ctrlN));
        Assert.Null(Of(readOnlyViews.Services(App)).Find(ctrlN));
    }

    private static UpgradeRow Upgrading(string state) =>
        new("fabric:/Voting", "application", "Voting", "1.0.0", new(state, "Monitored", "2.0.0", "UD1", "t1", null, "None", "", "", [], "", [], []));

    [Fact]
    public void A_running_upgrade_is_resumed_steered_or_rolled_back_from_the_upgrades_page()
    {
        var actions = _views.UpgradeActions();
        List<string> Offered(UpgradeRow row) => actions.Where(a => a.Applies(row)).Select(a => a.Id).ToList();

        Assert.Equal(["upgrade.resume", "upgrade.rollback", "upgrade.change-plan"], Offered(Upgrading("RollingForwardPending")));
        Assert.Equal(["upgrade.rollback", "upgrade.change-plan"], Offered(Upgrading("RollingForwardInProgress")));
        Assert.Empty(Offered(Upgrading("RollingForwardCompleted")));

        actions.Single(a => a.Id == "upgrade.rollback").Run(Upgrading("RollingForwardInProgress"));
        var (action, target) = Assert.Single(_host.Acts);
        Assert.Equal("Roll back the upgrade of fabric:/Voting", action.Describe(target, target));
        Assert.NotNull(action.Follow);
    }
}

/// <summary>Creating a service, and editing its settings in one update.</summary>
public class ServiceFormTests
{
    private readonly FakeHost _host = new();
    private readonly Views _views;

    public ServiceFormTests() => _views = new Views(_host.Session, _host);

    private static readonly ApplicationRow App = new("Voting", "fabric:/Voting", "VotingType", "1.0.0", "Ready", HealthState.Ok);

    private static readonly Args Target = new(Targets.Application(
        App,
        [new("VotingDataType", true, "VotingData", "1.0.0"), new("VotingWebType", false, "VotingWeb", "1.0.0")]));

    private static readonly ActionDef CreateService = Catalogue.Find("application.create-service")!;

    private static FormField Field(IReadOnlyList<FormField> fields, string key) => fields.Single(f => f.Key == key);

    [Fact]
    public void The_create_form_starts_from_the_first_type_and_names_it_under_the_application()
    {
        var form = ActionForms.Generic(CreateService.Inputs!(Target));

        Assert.Equal("fabric:/Voting/", Field(form.Fields, "name").Value);
        Assert.Equal(["VotingDataType", "VotingWebType"], Field(form.Fields, "type").Choices);
        Assert.Equal("Stateful", Field(form.Fields, "kind").Value);
        Assert.Equal("3", Field(form.Fields, "count").Value);

        Field(form.Fields, "name").Value = "fabric:/Voting/sfx-test-data";
        Assert.Equal("fabric:/Voting/sfx-test-data", CreateService.Describe(Target, new Args(form.Inputs())).Split(' ')[1]);
    }

    [Theory]
    [InlineData("VotingWebType", "Stateful", "3", "1", "VotingWebType is a stateless service type.")]
    [InlineData("VotingDataType", "Stateless", "1", "1", "VotingDataType is a stateful service type.")]
    [InlineData("VotingDataType", "Stateful", "0", "1", "A stateful service needs at least 1 replica.")]
    [InlineData("VotingWebType", "Stateless", "0", "1", "A stateless service needs at least 1 instance, or -1 for one on every node.")]
    [InlineData("VotingDataType", "Stateful", "3", "0", "A service needs at least 1 partition.")]
    public void A_service_that_cannot_work_is_refused_before_asking_the_cluster(string type, string kind, string count, string partitions, string message)
    {
        var form = ActionForms.Generic(CreateService.Inputs!(Target));
        Field(form.Fields, "name").Value = "fabric:/Voting/sfx-test";
        Field(form.Fields, "type").Value = type;
        Field(form.Fields, "kind").Value = kind;
        Field(form.Fields, "count").Value = count;
        Field(form.Fields, "partitions").Value = partitions;

        var refused = Assert.Throws<SfxException>(() => CreateService.Describe(Target, new Args(form.Inputs())));

        Assert.Equal(message, refused.Message);
    }

    private static readonly ServiceSettingSet Stateful = new(
        true,
        [
            new("count", "Target replicas", SettingKind.Count, "3", Min: 1),
            new("min-replicas", "Min replicas", SettingKind.Count, "2", Min: 1),
            new("quorum-loss-wait", "Quorum loss wait", SettingKind.Seconds, ""),
            new("move-cost", "Default move cost", SettingKind.Choice, "Low", ["Zero", "Low", "Medium", "High"]),
        ]);

    private static readonly ServiceRow Data = new("Voting~Data", "fabric:/Voting/Data", "VotingDataType", "Stateful", "Active", HealthState.Ok);

    [Fact]
    public void Every_setting_is_a_field_checked_as_the_cluster_would()
    {
        var fields = ActionForms.SettingFields(Stateful);

        Assert.Equal(["count", "min-replicas", "quorum-loss-wait", "move-cost"], fields.Select(f => f.Key));
        Assert.Equal(FormFieldKind.Choice, Field(fields, "move-cost").Kind);
        Assert.Equal("cluster default", Field(fields, "quorum-loss-wait").Note);
        Assert.NotNull(Field(fields, "quorum-loss-wait").Check("soon"));
        Assert.Null(Field(fields, "quorum-loss-wait").Check("5m"));
        Assert.NotNull(Field(fields, "count").Check("0"));
    }

    [Fact]
    public void Settings_send_only_what_changed_and_unchanged_is_refused()
    {
        var form = ActionForms.Settings(Stateful);
        Assert.False(form.AllowUnchanged);

        Field(form.Fields, "count").Value = "5";
        Field(form.Fields, "quorum-loss-wait").Value = "5m";

        Assert.Equal(new Dictionary<string, string> { ["count"] = "5", ["quorum-loss-wait"] = "5m" }, form.Inputs());
    }

    [Fact]
    public void Services_are_created_and_edited_only_in_user_applications()
    {
        var system = App with { Id = ClusterQueries.SystemApplicationId, Name = "fabric:/System" };

        Assert.Contains(_views.ServiceActions(App), a => a.Id == "service.edit" && a.Applies(Data));
        Assert.DoesNotContain(_views.ServiceActions(system), a => a.Id == "service.edit" && a.Applies(Data));
        Assert.True(_host.Offers(CreateService, Target));
        Assert.False(_host.Offers(CreateService, new Args(Targets.Application(system, null))));
    }
}

public class ImageStorePageTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData(512L, "512 B")]
    [InlineData(3_500L, "3.4 KB")]
    public void Sizes_read_as_bytes(long? bytes, string text) => Assert.Equal(text, Bytes(bytes));

    [Fact]
    public void Store_usage_sums_what_its_parts_use_and_says_what_is_free()
    {
        var usage = new ImageStoreUsage(10_000_000, 4_000_000, new ImageStoreUse(1024, 1), new ImageStoreUse(1024, 2), null, null);

        Assert.Equal("2.0 KB used · 3.8 MB free", Views.UsageText(usage));
        Assert.Null(Views.UsageText(null));
        Assert.Null(Views.UsageText(new ImageStoreUsage(null, null, null, null, null, null)));
    }
}

/// <summary>The startup picker: the contexts page on its own.</summary>
public sealed class ContextPickerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfx-picker-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ContextStore Store(string text)
    {
        var path = Path.Combine(_dir, "config.toml");
        File.WriteAllText(path, text);
        return ContextStore.Load(path);
    }

    [Fact]
    public void It_asks_only_with_saved_contexts_none_active_and_nothing_given()
    {
        var saved = Store("""
            [contexts.dev]
            endpoint = "http://localhost:19080"
            """);
        Assert.True(SfxHost.NeedsPick(Sfx.Tui.CommandLine.Parse([], new HashSet<string>()), saved));
        Assert.False(SfxHost.NeedsPick(Sfx.Tui.CommandLine.Parse(["-c", "dev"], new HashSet<string>()), saved));
        Assert.False(SfxHost.NeedsPick(Sfx.Tui.CommandLine.Parse(["http://localhost:19080"], new HashSet<string>()), saved));

        saved.Active = "dev";
        Assert.False(SfxHost.NeedsPick(Sfx.Tui.CommandLine.Parse([], new HashSet<string>()), saved));
        Assert.False(SfxHost.NeedsPick(Sfx.Tui.CommandLine.Parse([], new HashSet<string>()), Store("")));
    }

    [Fact]
    public async Task Enter_picks_the_selected_context_and_q_quits()
    {
        var store = Store("""
            [contexts.alpha]
            endpoint = "a"

            [contexts.beta]
            endpoint = "b"
            """);
        using var app = new App(new FakeTerminal());
        ClusterContext? picked = null;
        var view = Views.Contexts(store, () => "", context => picked = context);
        (await view.LoadAsync(CancellationToken.None))();
        view.Widget.HasFocus = true;
        ContextPicker.SelectFirst(view, new Size(60, 10));
        Assert.Equal("alpha", view.Selected?.Context.Name);

        Assert.True(ContextPicker.Handle(app, view, new KeyEvent(Key.Char, new Rune('j'), KeyModifiers.None)));
        ContextPicker.Handle(app, view, new KeyEvent(Key.Enter, default, KeyModifiers.None));
        Assert.Equal("beta", picked?.Name);

        Assert.True(ContextPicker.Handle(app, view, new KeyEvent(Key.Char, new Rune('q'), KeyModifiers.None)));
        Assert.False(ContextPicker.Handle(app, view, new KeyEvent(Key.Char, new Rune('x'), KeyModifiers.None)));
    }
}
