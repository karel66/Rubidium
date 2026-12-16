using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Rubidium.Tests.Support;

/// <summary>
/// Minimal loopback HTTP/1.1 server for end-to-end tests, using TcpListener directly (no http.sys kernel handle or
/// port-probing race). Records each request; the path picks the response: <c>/status/NNN</c> answers with that status
/// code, <c>/redirect/target</c> answers with 302 to <c>/target</c>, and anything else answers with 200.
/// </summary>
internal sealed class TestWebServer : IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _loops = [];

    public Uri BaseUrl { get; }

    public BlockingCollection<(string Method, string Path, string? UserAgent, string? Authorization)> Requests { get; } = [];

    public TestWebServer()
    {
        var v4 = new TcpListener(IPAddress.Loopback, 0);
        v4.Start();
        _listeners.Add(v4);
        var port = ((IPEndPoint)v4.LocalEndpoint).Port;

        if (Socket.OSSupportsIPv6)
        {
            try
            {
                var v6 = new TcpListener(IPAddress.IPv6Loopback, port);
                v6.Start();
                _listeners.Add(v6);
            }
            catch (SocketException)
            {
                // IPv4 loopback is already bound; Happy Eyeballs falls back to 127.0.0.1.
            }
        }

        BaseUrl = new Uri($"http://localhost:{port}/");
        foreach (var listener in _listeners)
            _loops.Add(Task.Run(() => AcceptLoopAsync(listener, _stopping.Token)));
    }

    public Uri Url(string path) => new(BaseUrl, path);

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (var stream = client.GetStream())
        using (var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true))
        {
            var requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(requestLine))
                return;

            var parts = requestLine.Split(' ');
            var method = parts[0];
            var path = parts.Length > 1 ? new Uri(BaseUrl, parts[1]).AbsolutePath : "/";

            string? userAgent = null;
            string? authorization = null;
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { Length: > 0 } headerLine)
            {
                var colon = headerLine.IndexOf(':');
                if (colon <= 0)
                    continue;
                var name = headerLine[..colon].Trim();
                var value = headerLine[(colon + 1)..].Trim();
                if (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    userAgent = value;
                else if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                    authorization = value;
            }

            Requests.Add((method, path, userAgent, authorization));

            int statusCode;
            var extraHeaders = "";
            if (path.StartsWith("/status/", StringComparison.Ordinal))
            {
                statusCode = int.Parse(path["/status/".Length..], CultureInfo.InvariantCulture);
            }
            else if (path.StartsWith("/redirect/", StringComparison.Ordinal))
            {
                statusCode = 302;
                extraHeaders = $"Location: /{path["/redirect/".Length..]}\r\n";
            }
            else
            {
                statusCode = 200;
            }

            using var template = new HttpResponseMessage((HttpStatusCode)statusCode);
            var responseText = $"HTTP/1.1 {statusCode} {template.ReasonPhrase}\r\n{extraHeaders}Content-Length: 0\r\nConnection: close\r\n\r\n";
            var responseBytes = Encoding.ASCII.GetBytes(responseText);
            await stream.WriteAsync(responseBytes).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        foreach (var listener in _listeners)
            listener.Stop();
        Task.WaitAll([.. _loops], TimeSpan.FromSeconds(5));
        _stopping.Dispose();
    }
}
