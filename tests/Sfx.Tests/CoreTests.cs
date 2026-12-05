using Microsoft.ServiceFabric.Common;
using Sfx.Core;
using Sfx.Core.Auth;

namespace Sfx.Tests;

public class CoreTests
{
    [Fact]
    public async Task PageAsync_follows_continuation_tokens()
    {
        var pages = new Dictionary<string, PagedData<int>>
        {
            [""] = new(new ContinuationToken("2"), [1, 2]),
            ["2"] = new(new ContinuationToken("3"), [3]),
            ["3"] = new(new ContinuationToken(""), [4]),
        };
        var requested = new List<string>();

        var all = await ClusterQueries.PageAsync(token =>
        {
            var key = token?.ToString() ?? "";
            requested.Add(key);
            return Task.FromResult(pages[key]);
        });

        Assert.Equal([1, 2, 3, 4], all);
        Assert.Equal(["", "2", "3"], requested);
    }

    [Theory]
    [InlineData("ab:cd ef", "ABCDEF")]
    [InlineData("\u200eAB CD", "ABCD")]
    public void NormalizeThumbprint_keeps_only_hex(string input, string expected)
    {
        Assert.Equal(expected, CertificateLoader.NormalizeThumbprint(input));
    }

    [Fact]
    public void ServerIdentity_requires_thumbprint_or_common_name()
    {
        Assert.Throws<AuthConfigurationException>(() => ServerIdentity.FromOptions(new AuthOptions()));

        var options = new AuthOptions();
        options.Add("server-cn", "a.example.com");
        options.Add("server-cn", "b.example.com");
        Assert.Equal(["a.example.com", "b.example.com"], ServerIdentity.FromOptions(options).CommonNames);
    }

    [Fact]
    public void CertificateAuthProvider_needs_exactly_one_certificate_source()
    {
        var options = new AuthOptions();
        options.Add("server-cn", "cluster");
        var context = new AuthContext(options, _ => Task.CompletedTask);

        Assert.Throws<AuthConfigurationException>(() => new CertificateAuthProvider().Create(context));
    }

    [Fact]
    public async Task Aad_off_a_terminal_fails_rather_than_starting_a_device_code()
    {
        var options = new AuthOptions();
        options.Add("server-cn", "cluster");
        var notified = false;
        var auth = (AadAuth)new AadAuthProvider().Create(new AuthContext(
            options,
            _ =>
            {
                notified = true;
                return Task.CompletedTask;
            },
            Interactive: false));
        var metadata = new AadMetadata(
            "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000001",
            "00000000-0000-0000-0000-000000000002",
            "00000000-0000-0000-0000-000000000003",
            "https://login.microsoftonline.com",
            "urn:ietf:wg:oauth:2.0:oob",
            "00000000-0000-0000-0000-000000000001");

        var error = await Assert.ThrowsAsync<SignInNeedsPersonException>(() => auth.GetTokenAsync(metadata, CancellationToken.None));

        Assert.Equal("device code", error.How);
        Assert.False(notified);
    }

    [Fact]
    public void Natural_order_reads_numbers_as_numbers_and_ignores_case()
    {
        string[] names = ["_Node_10", "b", "_Node_2", "1.10.0", "A", "_node_1", "1.9.0", "x02", "x1"];

        Assert.Equal(["1.9.0", "1.10.0", "_node_1", "_Node_2", "_Node_10", "A", "b", "x1", "x02"], names.Order(NaturalComparer.Instance));
    }
}

public class DeployedQueryTests
{
    [Fact]
    public async Task An_application_gone_from_the_node_lists_nothing()
    {
        // The cluster answers 204 with no body; the client fails to read it.
        var unreadable = new Microsoft.ServiceFabric.Common.Exceptions.ServiceFabricException(
            "Failed to deserialize json response from server.",
            new Newtonsoft.Json.JsonReaderException("Unexpected JsonToken None."));
        var cluster = new FakeCluster()
            .Throws("GetDeployedServiceReplicaInfoListAsync", unreadable)
            .Throws("GetDeployedServicePackageInfoListAsync", unreadable)
            .Throws("GetDeployedCodePackageInfoListAsync", unreadable);
        var deployed = new DeployedQueries(cluster.Client);

        Assert.Empty(await deployed.GetReplicasAsync("_Node_0", "orders", null, default));
        Assert.Empty(await deployed.GetServicePackagesAsync("_Node_0", "orders", default));
        Assert.Empty(await deployed.GetCodePackagesAsync("_Node_0", "orders", "OrdersPkg", default));
    }

    [Fact]
    public async Task A_malformed_response_still_fails()
    {
        var malformed = new Microsoft.ServiceFabric.Common.Exceptions.ServiceFabricException(
            "Failed to deserialize json response from server.",
            new Newtonsoft.Json.JsonReaderException("Unexpected end when reading JSON. Path '[0]', line 1, position 12."));
        var cluster = new FakeCluster().Throws("GetDeployedCodePackageInfoListAsync", malformed);

        await Assert.ThrowsAsync<Microsoft.ServiceFabric.Common.Exceptions.ServiceFabricException>(
            () => new DeployedQueries(cluster.Client).GetCodePackagesAsync("_Node_0", "orders", "OrdersPkg", default));
    }

    [Fact]
    public async Task Other_failures_still_fail()
    {
        var cluster = new FakeCluster().Throws(
            "GetDeployedServiceReplicaInfoListAsync",
            new Microsoft.ServiceFabric.Common.Exceptions.ServiceFabricException("The cluster is busy.", FabricErrorCodes.E_FAIL, false));

        await Assert.ThrowsAsync<Microsoft.ServiceFabric.Common.Exceptions.ServiceFabricException>(
            () => new DeployedQueries(cluster.Client).GetReplicasAsync("_Node_0", "orders", null, default));
    }
}

public class HealthReadTests
{
    [Fact]
    public async Task An_entity_not_in_the_health_store_yet_is_unknown()
    {
        var notYet = new Microsoft.ServiceFabric.Common.Exceptions.ServiceFabricException(
            "Entity not found in Health Store.",
            FabricErrorCodes.FABRIC_E_HEALTH_ENTITY_NOT_FOUND,
            false);
        var cluster = new FakeCluster().Throws("GetServiceHealthAsync", notYet);

        var health = await new ClusterInspector(cluster.Client).GetServiceHealthAsync("orders~Smoke", default);

        Assert.Equal(HealthState.Unknown, health.State);
        Assert.Empty(health.Events);
    }
}
