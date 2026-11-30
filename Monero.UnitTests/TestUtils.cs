using System.Net;
using System.Net.Http.Headers;
using System.Text;

using Monero.Common;

namespace Monero.UnitTests;

internal static class TestUtils
{
    // Snapshot of an outgoing request taken inside the handler before MoneroRpcConnection disposes it
    internal sealed record CapturedRequest(
        HttpMethod Method,
        Uri? RequestUri,
        AuthenticationHeaderValue? Authorization,
        IReadOnlyList<MediaTypeWithQualityHeaderValue> Accept,
        MediaTypeHeaderValue? ContentType,
        string Body);

    // Minimal fake transport that lets each test decide how the server responds without a real network call
    internal sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        // HttpClient supplies a non-null request to the handler.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send(request, cancellationToken); // nosemgrep: codacy.csharp.security.null-dereference
    }

    internal static MoneroRpcConnection CreateRpc(List<HttpClient> clients, HttpStatusCode status, string json,
        Action<CapturedRequest>? capture = null)
    {
        if (clients == null)
        {
            throw new ArgumentNullException(nameof(clients));
        }

        return CreateRpc(clients, _ => new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }, capture);
    }

    internal static MoneroRpcConnection CreateRpc(List<HttpClient> clients, Func<CancellationToken, HttpResponseMessage> respond,
        Action<CapturedRequest>? capture = null)
    {
        if (clients == null)
        {
            throw new ArgumentNullException(nameof(clients));
        }

        StubHandler handler = new(async (request, token) =>
        {
            if (capture != null)
            {
                string body = request.Content == null
                    ? ""
                    : await request.Content.ReadAsStringAsync(CancellationToken.None);
                capture(new CapturedRequest(
                    request.Method,
                    request.RequestUri,
                    request.Headers.Authorization,
                    request.Headers.Accept.ToList(),
                    request.Content?.Headers.ContentType,
                    body));
            }

            return respond(token);
        });

        HttpClient client = new(handler);
        clients.Add(client);
        return new MoneroRpcConnection(new Uri("http://127.0.0.1:18082/"), "user", "pass", client);
    }

    internal static MoneroRpcConnection CreateRpcAsync(List<HttpClient> clients, Func<CancellationToken, Task<HttpResponseMessage>> respond,
        TimeSpan? timeout = null)
    {
        if (clients == null)
        {
            throw new ArgumentNullException(nameof(clients));
        }

        StubHandler handler = new((_, token) => respond(token));
        HttpClient client = new(handler);
        if (timeout is TimeSpan clientTimeout)
        {
            client.Timeout = clientTimeout;
        }

        clients.Add(client);
        return new MoneroRpcConnection(new Uri("http://127.0.0.1:18082/"), "user", "pass", client);
    }

    internal static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
    {
        if (json == null)
        {
            throw new ArgumentNullException(nameof(json));
        }

        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}