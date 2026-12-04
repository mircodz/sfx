using System.Net;
using Sfx.Core;
using Sfx.Core.Auth;

namespace Sfx.Tests;

public class ClusterSessionTests
{
    private static readonly ClusterContext Dev = new("dev", "http://dev:19080", [], new AuthOptions());

    [Fact]
    public async Task Disposing_a_session_disposes_its_client_and_its_auth()
    {
        var gateway = new StubGateway();
        var session = await new ClusterConnector([gateway]).ConnectAsync(Dev, _ => Task.CompletedTask, CancellationToken.None);
        var connection = Assert.Single(gateway.Connections);
        Assert.Equal(["GET /Nodes"], connection.Requests);
        Assert.False(connection.IsDisposed);

        await session.DisposeAsync();

        Assert.True(connection.IsDisposed);
    }

    [Fact]
    public async Task A_failed_connect_disposes_what_it_made()
    {
        var gateway = new StubGateway { Status = _ => HttpStatusCode.Forbidden };

        await Assert.ThrowsAnyAsync<Exception>(() => new ClusterConnector([gateway]).ConnectAsync(Dev, _ => Task.CompletedTask, CancellationToken.None));

        Assert.True(Assert.Single(gateway.Connections).IsDisposed);
    }
}
