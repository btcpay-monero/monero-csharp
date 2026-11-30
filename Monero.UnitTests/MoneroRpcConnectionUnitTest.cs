using System.Net;
using System.Text;
using System.Text.Json;

using Monero.Common;
using Monero.Daemon.Rpc;
using Monero.Wallet.Rpc;

using NUnit.Framework;

using static Monero.UnitTests.TestUtils;

namespace Monero.UnitTests;

public class MoneroRpcConnectionUnitTest
{
    // MoneroRpcConnection doesn't dispose its HttpClient and CreateRpc doesn't expose it,
    // so track created clients here to dispose them after each test
    private readonly List<HttpClient> _clients = [];

    [TearDown]
    public void TearDown()
    {
        foreach (HttpClient client in _clients)
        {
            client.Dispose();
        }

        _clients.Clear();
    }

    private MoneroRpcConnection CreateRpc(HttpStatusCode status, string json,
        Action<CapturedRequest>? capture = null) =>
        TestUtils.CreateRpc(_clients, status, json, capture);

    private MoneroRpcConnection CreateRpc(Func<CancellationToken, HttpResponseMessage> respond,
        Action<CapturedRequest>? capture = null) =>
        TestUtils.CreateRpc(_clients, respond, capture);

    private MoneroRpcConnection CreateRpcAsync(Func<CancellationToken, Task<HttpResponseMessage>> respond,
        TimeSpan? timeout = null) =>
        TestUtils.CreateRpcAsync(_clients, respond, timeout);

    // The request must be a JSON-RPC 2.0 POST to /json_rpc with basic auth and the method/params in the body
    [Test]
    public async Task TestSendCommandAsyncRequest()
    {
        CapturedRequest? captured = null;
        MoneroRpcConnection rpc = CreateRpc(HttpStatusCode.OK, """{"jsonrpc":"2.0","id":"1","result":0}""",
            request => captured = request);
        Dictionary<string, object?> parameters = new() { ["address"] = "addr", ["account_index"] = 1 };

        await rpc.SendCommandAsync<Dictionary<string, object?>, int>("get_address_index", parameters);

        Assert.That(captured, Is.Not.Null);
        CapturedRequest request = captured
            ?? throw new AssertionException("Expected the HTTP request to be captured.");
        Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
        Assert.That(request.RequestUri, Is.EqualTo(new Uri("http://127.0.0.1:18082/json_rpc")));

        Assert.That(request.Authorization?.Scheme, Is.EqualTo("Basic"));
        Assert.That(request.Authorization?.Parameter,
            Is.EqualTo(Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass"))));

        Assert.That(request.Accept.Select(a => a.MediaType), Is.EqualTo(new[] { "application/json" }));
        Assert.That(request.ContentType?.MediaType, Is.EqualTo("application/json"));

        using JsonDocument body = JsonDocument.Parse(request.Body);
        JsonElement root = body.RootElement;
        Assert.That(root.GetProperty("jsonrpc").GetString(), Is.EqualTo("2.0"));
        Assert.That(root.GetProperty("id").GetString(), Is.Not.Empty);
        Assert.That(root.GetProperty("method").GetString(), Is.EqualTo("get_address_index"));
        JsonElement @params = root.GetProperty("params");
        Assert.That(@params.GetProperty("address").GetString(), Is.EqualTo("addr"));
        Assert.That(@params.GetProperty("account_index").GetInt32(), Is.EqualTo(1));
    }

    // Ensures normal JSON-RPC responses still deserialize and return the result payload
    [Test]
    public async Task TestSendCommandAsyncSuccess()
    {
        MoneroRpcConnection rpc = CreateRpc(HttpStatusCode.OK, """{"jsonrpc":"2.0","id":"1","result":"abc"}""");

        string result = await rpc.SendCommandAsync<NoRequestModel, string>("get_info", NoRequestModel.Instance);

        Assert.That(result, Is.EqualTo("abc"));
    }

    // Callers filter on MoneroRpcError and its RPC code, so JSON-RPC errors must preserve code, method, and params
    [Test]
    public async Task TestSendCommandAsyncRpcError()
    {
        MoneroRpcConnection rpc = CreateRpc(HttpStatusCode.OK,
            """{"jsonrpc":"2.0","id":"1","error":{"code":-2,"message":"Address not in wallet"}}""");
        Dictionary<string, object?> parameters = new() { ["address"] = "bad" };

        MoneroRpcError ex = await Assert.CatchAsync<MoneroRpcError>(async () =>
            await rpc.SendCommandAsync<Dictionary<string, object?>, string>("get_address_index", parameters))
            ?? throw new AssertionException("Expected an exception to be returned by NUnit.");

#pragma warning disable CS0618
        Assert.That(ex, Is.InstanceOf<JsonRpcApiException>());
        JsonRpcApiException jsonEx = (JsonRpcApiException)ex;
        Assert.That(jsonEx.Error, Is.Not.Null);
        Assert.That(jsonEx.Error.Code, Is.EqualTo(MoneroWalletRpcErrorCode.WrongAddress.ToCode()));
        Assert.That(jsonEx.Error.Message, Is.EqualTo("Address not in wallet"));
#pragma warning restore CS0618
        Assert.That(ex.GetCode(), Is.EqualTo(MoneroWalletRpcErrorCode.WrongAddress.ToCode()));
        Assert.That(ex.GetWalletRpcErrorCode(), Is.EqualTo(MoneroWalletRpcErrorCode.WrongAddress));
        Assert.That(ex.HasCode(MoneroWalletRpcErrorCode.WrongAddress), Is.True);
        Assert.That(ex.Message, Is.EqualTo("Address not in wallet"));
        Assert.That(ex.GetRpcMethod(), Is.EqualTo("get_address_index"));
        Assert.That(ex.GetRpcParams(), Is.SameAs(parameters));
    }

    [Test]
    public void TestJsonRpcApiExceptionMessageTracksError()
    {
#pragma warning disable CS0618
        JsonRpcResponseError original = new(-2, "Original message", null!);
        JsonRpcApiException ex = new(original);
        Assert.That(ex.Message, Is.EqualTo("Original message"));

        original.Message = "Updated message";
        Assert.That(ex.Message, Is.EqualTo("Updated message"));

        ex.Error = new JsonRpcResponseError(-3, "Replacement message", null!);
        Assert.That(ex.Message, Is.EqualTo("Replacement message"));
#pragma warning restore CS0618
    }

    [Test]
    public void TestJsonRpcApiExceptionMessageTracksEmptyError()
    {
#pragma warning disable CS0618
        JsonRpcApiException ex = new(new JsonRpcResponseError(-2, "", null!),
            "Fallback message", "get_info", null);
        Assert.That(ex.Message, Is.Empty);

        ex.Error = new JsonRpcResponseError(-3, "Replacement message", null!);
        Assert.That(ex.Message, Is.EqualTo("Replacement message"));

        ex.Error = new JsonRpcResponseError(-4, "", null!);
        Assert.That(ex.Message, Is.Empty);
#pragma warning restore CS0618
    }

    // A null JSON body must throw MoneroRpcInvalidResponseError rather than a NullReferenceException or fake 500
    [Test]
    public async Task TestSendCommandAsyncNullResponse()
    {
        MoneroRpcConnection rpc = CreateRpc(HttpStatusCode.OK, "null");

        MoneroRpcInvalidResponseError ex = await Assert.ThrowsAsync<MoneroRpcInvalidResponseError>(async () =>
            await rpc.SendCommandAsync<NoRequestModel, string>("get_version", NoRequestModel.Instance))
            ?? throw new AssertionException("Expected an exception to be returned by NUnit.");

        Assert.That(ex.GetCode(), Is.EqualTo(-1));
        Assert.That(ex.GetRpcMethod(), Is.EqualTo("get_version"));
    }

    // Malformed JSON must be wrapped in MoneroRpcError so callers don't have to catch raw JsonException
    [Test]
    public async Task TestSendCommandAsyncInvalidJson()
    {
        MoneroRpcConnection rpc = CreateRpc(HttpStatusCode.OK, "{invalid");

        MoneroRpcError ex = await Assert.ThrowsAsync<MoneroRpcError>(async () =>
            await rpc.SendCommandAsync<NoRequestModel, string>("get_balance", NoRequestModel.Instance))
            ?? throw new AssertionException("Expected an exception to be returned by NUnit.");

        Assert.That(ex.GetCode(), Is.Null);
        Assert.That(ex.GetRpcMethod(), Is.EqualTo("get_balance"));
        Assert.That(ex.InnerException, Is.InstanceOf<JsonException>());
        Assert.That(ex.InnerException!.StackTrace, Is.Not.Empty);
    }

    // Non-2xx HTTP responses must throw MoneroRpcError with the HTTP status code and body instead of HttpRequestException
    [Test]
    public async Task TestSendCommandAsyncHttpError()
    {
        MoneroRpcConnection rpc = CreateRpc(HttpStatusCode.BadGateway, "upstream down");

        MoneroRpcError ex = await Assert.ThrowsAsync<MoneroRpcError>(async () =>
            await rpc.SendCommandAsync<NoRequestModel, string>("refresh", NoRequestModel.Instance))
            ?? throw new AssertionException("Expected an exception to be returned by NUnit.");

        Assert.That(ex.GetCode(), Is.EqualTo(502));
        Assert.That(ex.Message, Does.Contain("upstream down"));
        Assert.That(ex.GetRpcMethod(), Is.EqualTo("refresh"));
    }

    // Transport failures must wrap into MoneroRpcError so all RPC failures share one exception hierarchy
    [Test]
    public async Task TestSendCommandAsyncTransportError()
    {
        HttpRequestException original = new("Connection refused", new IOException("Socket failure"));
        MoneroRpcConnection rpc = CreateRpc(_ => throw original);

        MoneroRpcError ex = await Assert.ThrowsAsync<MoneroRpcError>(async () =>
            await rpc.SendCommandAsync<NoRequestModel, string>("get_version", NoRequestModel.Instance))
            ?? throw new AssertionException("Expected an exception to be returned by NUnit.");

        Assert.That(ex.GetCode(), Is.Null);
        Assert.That(ex.Message, Is.EqualTo("Connection refused"));
        Assert.That(ex.InnerException, Is.SameAs(original));
        Assert.That(ex.InnerException!.InnerException, Is.SameAs(original.InnerException));
        Assert.That(ex.InnerException.StackTrace, Is.Not.Empty);
        Assert.That(ex.GetRpcParams(), Is.SameAs(NoRequestModel.Instance));
        Assert.That(ex.GetRpcMethod(), Is.EqualTo("get_version"));
    }

    // Caller cancellation must still propagate OperationCanceledException rather than being masked as MoneroRpc error
    [Test]
    public async Task TestSendCommandAsyncCallerCancellation()
    {
        using CancellationTokenSource cts = new();
        MoneroRpcConnection rpc = CreateRpc(token =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await rpc.SendCommandAsync<NoRequestModel, string>("get_version", NoRequestModel.Instance, cts.Token));
    }

    // HttpClient.Timeout throws TaskCanceledException without cancelling the caller's token, so it must wrap as MoneroRpcError
    [Test]
    public async Task TestSendCommandAsyncTimeoutThrowsMoneroRpcError()
    {
        MoneroRpcConnection rpc = CreateRpcAsync(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }, timeout: TimeSpan.FromMilliseconds(50));

        MoneroRpcError ex = await Assert.ThrowsAsync<MoneroRpcError>(async () =>
            await rpc.SendCommandAsync<NoRequestModel, string>("get_version", NoRequestModel.Instance))
            ?? throw new AssertionException("Expected an exception to be returned by NUnit.");

        Assert.That(ex.GetCode(), Is.Null);
        Assert.That(ex.GetRpcMethod(), Is.EqualTo("get_version"));
        Assert.That(ex.Message, Is.Not.Empty);
        Assert.That(ex.InnerException, Is.InstanceOf<OperationCanceledException>());
    }

    // Wallet and daemon RPC error code enums and extension helpers map known RPC codes and return null otherwise
    [Test]
    public void TestRpcErrorCodeExtensions()
    {
        Assert.That(MoneroWalletRpcErrorCode.WalletAlreadyExists.ToCode(), Is.EqualTo(-21));
        Assert.That(MoneroDaemonRpcErrorCode.BlockNotAccepted.ToCode(), Is.EqualTo(-7));

        MoneroRpcError walletError = new("exists", -21, "create_wallet");
        Assert.That(walletError.HasCode(MoneroWalletRpcErrorCode.WalletAlreadyExists), Is.True);
        Assert.That(walletError.HasCode(MoneroWalletRpcErrorCode.WrongAddress), Is.False);
        Assert.That(walletError.GetWalletRpcErrorCode(), Is.EqualTo(MoneroWalletRpcErrorCode.WalletAlreadyExists));

        MoneroRpcError daemonError = new("rejected", -7, "submit_block");
        Assert.That(daemonError.HasCode(MoneroDaemonRpcErrorCode.BlockNotAccepted), Is.True);
        Assert.That(daemonError.HasCode(MoneroDaemonRpcErrorCode.CoreBusy), Is.False);
        Assert.That(daemonError.GetDaemonRpcErrorCode(), Is.EqualTo(MoneroDaemonRpcErrorCode.BlockNotAccepted));

        MoneroRpcError httpError = new("502 Bad Gateway", 502, "get_info");
        Assert.That(httpError.GetWalletRpcErrorCode(), Is.Null);
        Assert.That(httpError.GetDaemonRpcErrorCode(), Is.Null);

        MoneroRpcError noCodeError = new("transport", null, "get_info");
        Assert.That(noCodeError.GetWalletRpcErrorCode(), Is.Null);
        Assert.That(noCodeError.GetDaemonRpcErrorCode(), Is.Null);
        Assert.That(noCodeError.HasCode(MoneroWalletRpcErrorCode.UnknownError), Is.False);
        Assert.That(noCodeError.HasCode(MoneroDaemonRpcErrorCode.WrongParam), Is.False);
    }

    [Test]
    public void TestRpcErrorCodeExtensionsRejectNullError()
    {
        Assert.Throws<ArgumentNullException>(() =>
            MoneroWalletRpcErrorCodeExtensions.HasCode(null!, MoneroWalletRpcErrorCode.UnknownError));
        Assert.Throws<ArgumentNullException>(() =>
            MoneroWalletRpcErrorCodeExtensions.GetWalletRpcErrorCode(null!));
        Assert.Throws<ArgumentNullException>(() =>
            MoneroDaemonRpcErrorCodeExtensions.HasCode(null!, MoneroDaemonRpcErrorCode.WrongParam));
        Assert.Throws<ArgumentNullException>(() =>
            MoneroDaemonRpcErrorCodeExtensions.GetDaemonRpcErrorCode(null!));
    }
}