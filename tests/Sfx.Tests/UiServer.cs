using System.Net;
using System.Net.Sockets;
using Sfx.Web;

namespace Sfx.Tests;

/// <summary><c>sfx ui</c> on a free port, serving <paramref name="host"/> until disposed.</summary>
internal sealed class UiServer : IAsyncDisposable
{
    private const string Token = "0123456789abcdef0123456789abcdef";

    private readonly UiHost _host;
    private readonly CancellationTokenSource _stop = new();
    private readonly HttpClient _http;
    private readonly Task<int> _server;

    public UiServer(UiHost host)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        _host = host;
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        _server = WebServer.RunAsync(host, new WebOptions(port, OpenBrowser: false, Token: Token), _ => { }, _stop.Token);
    }

    /// <summary>Asks as a tab showing the current connection; asked again while the server is still starting.</summary>
    public async Task<HttpResponseMessage> GetAsync(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Get, path)
                {
                    Headers = { { WebServer.TokenHeader, Token }, { WebServer.SessionHeader, _host.Current.Id } },
                };
                return await _http.SendAsync(request);
            }
            catch (HttpRequestException) when (attempt < 50)
            {
                await Task.Delay(100);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _server;
        _http.Dispose();
        _stop.Dispose();
    }
}
