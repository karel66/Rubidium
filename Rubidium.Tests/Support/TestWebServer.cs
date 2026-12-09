using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Rubidium.Tests.Support;

/// <summary>
/// Minimal local HTTP server for end-to-end tests. Records each request; the path picks the response:
/// <c>/status/NNN</c> answers with that status code, anything else with 200.
/// </summary>
internal sealed class TestWebServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;

    public Uri BaseUrl { get; }

    public BlockingCollection<(string Method, string Path, string? UserAgent, string? Authorization)> Requests { get; } = [];

    public TestWebServer()
    {
        BaseUrl = new Uri($"http://localhost:{FreePort()}/");
        _listener.Prefixes.Add(BaseUrl.ToString());
        _listener.Start();
        _loop = Task.Run(ServeAsync);
    }

    public Uri Url(string path) => new(BaseUrl, path);

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (!_listener.IsListening)
            {
                return;
            }
            catch (HttpListenerException)
            {
                return;
            }

            var path = context.Request.Url!.AbsolutePath;
            Requests.Add((context.Request.HttpMethod, path, context.Request.UserAgent, context.Request.Headers["Authorization"]));
            context.Response.StatusCode = path.StartsWith("/status/") ? int.Parse(path["/status/".Length..]) : 200;
            context.Response.Close();
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
        _loop.Wait(TimeSpan.FromSeconds(5));
    }
}
