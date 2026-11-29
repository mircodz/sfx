using Sfx.Core;
using Sfx.Web;

namespace Sfx.Tests;

public class CodePackageActionTests
{
    private static Dictionary<string, string> CodePackage(string instanceId) => new()
    {
        ["node"] = "_Node_1",
        ["applicationId"] = "orders",
        ["application"] = "fabric:/orders",
        ["servicePackage"] = "CounterPkg",
        ["codePackage"] = "Code",
        ["instanceId"] = instanceId,
        ["activationId"] = "",
    };

    [Fact]
    public void Offers_restart_for_a_running_code_package()
    {
        var action = Assert.Single(WebActions.For(new FakeCluster().Session(), "codepackage", CodePackage("133000000000000000")));

        Assert.Equal("codepackage.restart", action.Id);
        Assert.Equal("confirm", action.Risk);
        Assert.Equal("Its process is killed and started again; replicas in it fail over.", action.Warning);
    }

    [Fact]
    public void Offers_nothing_without_an_instance_id()
    {
        Assert.Empty(WebActions.For(new FakeCluster().Session(), "codepackage", CodePackage("")));
    }

    [Fact]
    public void Read_only_sessions_get_no_restart()
    {
        Assert.Empty(WebActions.For(new FakeCluster().Session(readOnly: true), "codepackage", CodePackage("133000000000000000")));
    }

    [Fact]
    public async Task Refuses_to_run_without_an_instance_id()
    {
        var session = new FakeCluster().Session();
        var target = CodePackage("");

        var ex = await Assert.ThrowsAsync<SfxException>(() =>
            WebActions.RunAsync(session, "codepackage.restart", new ActionRequest(target, null, null, session.Sign("codepackage.restart", target)), default));
        Assert.Equal(409, WebServer.StatusOf(ex.Kind));
    }
}
