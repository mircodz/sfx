using System.Net;
using System.Text;
using Microsoft.ServiceFabric.Client;
using Microsoft.ServiceFabric.Client.Http;
using Sfx.Core.Auth;

namespace Sfx.Tests;

/// <summary>
/// An auth method whose clients talk to a stub gateway instead of the network; named "none" by default, so it stands in for
/// the built-in one. Every <see cref="Create"/> is a sign-in, recorded as a <see cref="Connection"/>.
/// </summary>
internal sealed class StubGateway(string name = "none") : IClusterAuthProvider
{
    private readonly List<Connection> _connections = [];

    public string Name => name;

    public string Description => "stub gateway";

    public bool RequiresTls => false;

    public IReadOnlyList<AuthOptionInfo> Options => [];

    /// <summary>The status a request to a path is answered with, e.g. Forbidden once the credentials are turned down.</summary>
    public Func<string, HttpStatusCode> Status { get; set; } = _ => HttpStatusCode.OK;

    /// <summary>Answers wait for it.</summary>
    public Task Open { get; set; } = Task.CompletedTask;

    public IReadOnlyList<Connection> Connections
    {
        get
        {
            lock (_connections)
            {
                return [.. _connections];
            }
        }
    }

    public IClusterAuth Create(AuthContext context)
    {
        var connection = new Connection(this);
        lock (_connections)
        {
            _connections.Add(connection);
        }
        return connection;
    }

    /// <summary>One sign-in: its auth, and the handler of the client it configures.</summary>
    public sealed class Connection(StubGateway gateway) : IClusterAuth, IDisposable
    {
        private readonly TaskCompletionSource _auth = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _client = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _requests = [];

        /// <summary>Completes once both the auth and the client are disposed.</summary>
        public Task Disposed => Task.WhenAll(_auth.Task, _client.Task);

        public bool IsDisposed => Disposed.IsCompleted;

        /// <summary>Each request's method and path, e.g. "GET /Nodes".</summary>
        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        public ServiceFabricClientBuilder Configure(ServiceFabricClientBuilder builder) =>
            builder.ConfigureHttpClientSettings(new HttpClientHandler(), new Handler(this));

        public void Dispose() => _auth.TrySetResult();

        private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await gateway.Open.WaitAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            lock (_requests)
            {
                _requests.Add($"{request.Method} {path}");
            }
            var body = path switch
            {
                "/Nodes" => """{"ContinuationToken":"","Items":[]}""",
                "/$/GetClusterVersion" => """{"Version":"10.1"}""",
                _ => "{}",
            };
            var status = gateway.Status(path);
            return new HttpResponseMessage(status) { Content = new StringContent(status == HttpStatusCode.OK ? body : "", Encoding.UTF8, "application/json") };
        }

        private sealed class Handler(Connection connection) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                connection.AnswerAsync(request, cancellationToken);

            protected override void Dispose(bool disposing)
            {
                connection._client.TrySetResult();
                base.Dispose(disposing);
            }
        }
    }
}
