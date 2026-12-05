using Cellar.Widgets;
using Microsoft.ServiceFabric.Common;
using Sfx.Core;
using Sfx.Core.Actions;
using Sfx.Tui;

namespace Sfx.Tests;

/// <summary>A form is the action's inputs as fields; the review lists what changed.</summary>
public class ActionFormTests
{
    private static Args Service(ServiceDescription description) =>
        new(Targets.Service("App~Svc", "App", "fabric:/App/Svc", description is StatefulServiceDescription ? "Stateful" : "Stateless", description));

    private static readonly StatefulServiceDescription StatefulDescription =
        new(new ServiceName("fabric:/App/Svc"), "SvcType", new SingletonPartitionSchemeDescription(), 3, 2, true);

    private static readonly Args Stateful = Service(StatefulDescription);

    private static readonly Args Stateless =
        Service(new StatelessServiceDescription(new ServiceName("fabric:/App/Svc"), "SvcType", new SingletonPartitionSchemeDescription(), 2));

    private static readonly ActionDef Scale = Catalogue.Find("service.scale")!;

    private static ActionForm Form(ActionDef action, Args target) => ActionForms.Generic(action.Inputs!(target));

    private static FormField Field(ActionForm form, string key) => form.Fields.Single(f => f.Key == key);

    [Fact]
    public void Stateful_services_scale_their_replica_set_and_the_review_lists_each_change()
    {
        var form = Form(Scale, Stateful);
        Assert.Equal(["count", "min"], form.Fields.Select(f => f.Key));
        Assert.True(Field(form, "count").Integer);

        Field(form, "count").Value = "5";

        Assert.Equal(["Target replica set size  3 → 5"], ActionForms.Changes(form.Fields).Select(c => c.PlainText));
        Assert.Equal(new Dictionary<string, string> { ["count"] = "5", ["min"] = "2" }, form.Inputs());
        Assert.Equal("Scale fabric:/App/Svc to 5 replicas (min 2)", Scale.Describe(Stateful, new Args(form.Inputs())));
    }

    [Fact]
    public void Stateless_services_scale_their_instances_and_minus_one_means_every_node()
    {
        var form = Form(Scale, Stateless);
        Assert.Equal("2", Assert.Single(form.Fields).Value);

        Field(form, "count").Value = "-1";
        Assert.Equal("Scale fabric:/App/Svc to every node", Scale.Describe(Stateless, new Args(form.Inputs())));
        Field(form, "count").Value = "1";
        Assert.Equal("Scale fabric:/App/Svc to 1 instance", Scale.Describe(Stateless, new Args(form.Inputs())));
    }

    [Theory]
    [InlineData("Stateful", "4", "3", "Min replicas (4) can't be more than target replicas (3).")]
    [InlineData("Stateful", "0", "3", "Min replicas must be at least 1.")]
    [InlineData("Stateful", "1", "0", "A stateful service needs at least 1 replica.")]
    [InlineData("Stateless", null, "0", "A stateless service needs at least 1 instance, or -1 for one on every node.")]
    [InlineData("Stateless", null, "-2", "A stateless service needs at least 1 instance, or -1 for one on every node.")]
    public void Sizes_that_cannot_work_are_refused_before_asking_the_cluster(string kind, string? min, string count, string message)
    {
        var inputs = new Dictionary<string, string> { ["count"] = count };
        if (min is not null)
        {
            inputs["min"] = min;
        }

        var refused = Assert.Throws<SfxException>(() => Scale.Describe(kind == "Stateful" ? Stateful : Stateless, new Args(inputs)));

        Assert.Equal(message, refused.Message);
    }

    [Fact]
    public void Choices_show_their_labels_and_send_their_values()
    {
        var restart = Catalogue.Find("partition.restart")!;
        var form = Form(restart, new Args(Targets.Partition(Guid.NewGuid().ToString(), "App~Svc")));
        var mode = Field(form, "mode");

        Assert.Equal(["All replicas or instances", "Only active secondaries"], mode.Choices);
        Assert.Equal("All replicas or instances", mode.Value);
        mode.Value = "Only active secondaries";
        Assert.Equal("OnlyActiveSecondaries", form.Inputs()["mode"]);
    }

    [Fact]
    public void Parameters_get_their_own_section_and_flags_say_true_or_false()
    {
        var form = ActionForms.Generic([new("param:Port", "Port", "text", Default: "8080"), new("force", "Force", "flag")]);

        Assert.Equal("Parameters", Field(form, "param:Port").Section);
        Assert.Equal(FormFieldKind.Flag, Field(form, "force").Kind);
        Assert.Equal(new Dictionary<string, string> { ["param:Port"] = "8080", ["force"] = "false" }, form.Inputs());
    }

    [Fact]
    public async Task Only_user_services_with_known_counts_scale()
    {
        var cluster = new FakeCluster()
            .On("GetServiceDescriptionAsync", StatefulDescription);
        var host = new FakeHost(cluster.Session());
        var views = new Views(host.Session, host);
        var app = new ApplicationRow("App", "fabric:/App", "AppType", "1.0", "Ready", HealthState.Ok);
        var system = app with { Id = ClusterQueries.SystemApplicationId, Name = "fabric:/System" };
        var service = new ServiceRow("App~Svc", "fabric:/App/Svc", "SvcType", "Stateful", "Active", HealthState.Ok);
        bool Scales(ApplicationRow parent) => views.ServiceActions(parent).Single(a => a.Id == "service.scale").Applies(service);

        // Offered once the description, read when first asked, says how many replicas it has.
        for (var i = 0; i < 100 && !Scales(app); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(Scales(app));
        Assert.False(Scales(system));
    }

    [Fact]
    public async Task A_service_whose_description_could_not_be_read_scales_once_it_can()
    {
        var cluster = new FakeCluster().Throws("GetServiceDescriptionAsync", new HttpRequestException("busy"));
        var host = new FakeHost(cluster.Session());
        var views = new Views(host.Session, host);
        var app = new ApplicationRow("App", "fabric:/App", "AppType", "1.0", "Ready", HealthState.Ok);
        var service = new ServiceRow("App~Svc", "fabric:/App/Svc", "SvcType", "Stateful", "Active", HealthState.Ok);
        bool Scales() => views.ServiceActions(app).Single(a => a.Id == "service.scale").Applies(service);

        Assert.False(Scales());
        cluster.On("GetServiceDescriptionAsync", StatefulDescription);

        for (var i = 0; i < 100 && !Scales(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(Scales());
    }
}

/// <summary>What the browser reads about its targets in the background.</summary>
public class LookupsTests
{
    [Fact]
    public void A_failed_read_is_tried_again_when_next_asked_for()
    {
        var reads = 0;
        var lookups = new Lookups<string, string>(key => ++reads == 1 ? Task.FromException<string>(new IOException("busy")) : Task.FromResult(key));

        Assert.Null(lookups.Get("a"));
        Assert.Equal("a", lookups.Get("a"));
    }

    [Fact]
    public void A_refresh_answers_with_the_last_value_and_leaves_reads_under_way_alone()
    {
        var reads = new List<TaskCompletionSource<string>>();
        var lookups = new Lookups<string, string>(_ =>
        {
            reads.Add(new TaskCompletionSource<string>());
            return reads[^1].Task;
        });
        Assert.Null(lookups.Get("a"));
        reads[^1].SetResult("old");
        Assert.Equal("old", lookups.Get("a"));

        lookups.Refresh();
        Assert.Equal("old", lookups.Get("a"));
        lookups.Refresh();
        Assert.Equal("old", lookups.Get("a"));
        Assert.Equal(2, reads.Count);

        reads[^1].SetResult("new");
        Assert.Equal("new", lookups.Get("a"));
    }

    [Fact]
    public void Forgetting_drops_what_was_read()
    {
        var value = "old";
        var lookups = new Lookups<string, string>(_ => Task.FromResult(value));
        Assert.Equal("old", lookups.Get("a"));

        value = "new";
        lookups.Forget();

        Assert.Equal("new", lookups.Get("a"));
    }
}

public sealed class CommandHistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfx-history-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string File => Path.Combine(_dir, "history");

    [Fact]
    public void Each_prompt_keeps_its_own_history_across_runs()
    {
        var first = new CommandHistory(File);
        first.For(':').Add("ctx prod");
        first.For('/').Add("payments");
        first.For(':').Add("events 6h");

        var again = new CommandHistory(File);

        Assert.Equal(["ctx prod", "events 6h"], again.For(':').Entries);
        Assert.Equal(["payments"], again.For('/').Entries);
    }

    [Fact]
    public void Trims_the_file_to_the_newest_entries()
    {
        System.IO.File.WriteAllLines(File, Enumerable.Range(0, 1000).Select(i => $":cmd {i}"));

        var history = new CommandHistory(File).For(':');

        Assert.Equal(200, history.Count);
        Assert.Equal("cmd 999", history.Entries[^1]);
        Assert.Equal(400, System.IO.File.ReadAllLines(File).Length);
    }

    [Fact]
    public void A_history_it_cannot_write_is_only_lost()
    {
        var history = new CommandHistory(Path.Combine(_dir, "missing", "history")).For(':');

        history.Add("nodes");

        Assert.Equal(["nodes"], history.Entries);
    }
}

public sealed class ContextsPageTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfx-contexts-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Contexts_are_grouped_by_folder_and_a_read_only_folder_says_so()
    {
        var path = Path.Combine(_dir, "config.toml");
        System.IO.File.WriteAllText(path, """
            [contexts.weu]
            endpoint = "weu"
            folder = "prod/europe"

            [contexts.dev]
            endpoint = "dev"

            [contexts.local]
            endpoint = "localhost"

            [folders.prod]
            label = "PROD"
            readonly = true
            """);
        var store = ContextStore.Load(path);
        ClusterContext? used = null;
        var page = Views.Contexts(store, () => "dev", context => used = context);

        (await page.LoadAsync(CancellationToken.None))();

        var groups = page.Table.Groups;
        Assert.Equal(2, groups.Count);
        Assert.Equal(["dev", "local"], groups.Single(g => g.Value.Length == 0).Rows.Select(c => c.Context.Name).Order());
        var prod = groups.Single(g => g.Value.Length > 0);
        Assert.Equal("prod/europe PROD", prod.Value);
        Assert.True(Assert.Single(prod.Rows).Context.ReadOnly);
        Assert.Contains("by folder", ((Panel)page.Widget).Title);

        page.OnOpen!(prod.Rows[0]);
        Assert.Equal("weu", used?.Name);
    }
}
