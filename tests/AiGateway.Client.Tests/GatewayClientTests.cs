using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AiGateway.Client;
using Azure.Core;
using Azure.Identity;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace AiGateway.Client.Tests;

[TestClass]
public sealed class GatewayClientTests
{
    private static readonly Uri Endpoint = new("https://example.eastus2-01.ai.gateway.azure.com/default/models/openai/v1/");
    private const string ClientId = "ed743ef9-033d-48b6-87b3-e40181f648d5";

    [TestMethod]
    [DataRow("")]
    [DataRow("/")]
    [DataRow("/chat/completions")]
    [DataRow("/chat/completions/")]
    public async Task SendsOneBoundedInferenceWithSelectedModelPromptAndFixedScope(string suffix)
    {
        var tokens = new FakeCredential();
        var calls = 0;
        using var client = Create(async (request, token) =>
        {
            calls++;
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual(new Uri(Endpoint, "chat/completions"), request.RequestUri);
            Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
            Assert.AreEqual("fake-test-access-token", request.Headers.Authorization?.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.AreEqual("selected-model", body.RootElement.GetProperty("model").GetString());
            Assert.AreEqual(1024, body.RootElement.GetProperty("max_completion_tokens").GetInt32());
            var messages = body.RootElement.GetProperty("messages");
            Assert.AreEqual(1, messages.GetArrayLength());
            Assert.AreEqual("user", messages[0].GetProperty("role").GetString());
            Assert.AreEqual("A caller-defined topic: snow.", messages[0].GetProperty("content").GetString());
            return Success();
        }, tokens);

        var result = await client.CompleteAsync(new Uri(Endpoint.AbsoluteUri.TrimEnd('/') + suffix),
            "selected-model", "A caller-defined topic: snow.");

        Assert.AreEqual("A useful answer.", result.Content);
        Assert.AreEqual("stop", result.FinishReason);
        CollectionAssert.AreEqual(new[] { "https://ai.gateway.azure.com/.default" }, tokens.Scopes);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void ProductionCredentialsUseCliOnlyOrManagedIdentityAndAreReused()
    {
        var credentials = new GatewayCredentials();
        Assert.IsInstanceOfType<AzureCliCredential>(credentials.Get(null));
        Assert.IsInstanceOfType<ManagedIdentityCredential>(credentials.Get(ClientId));
        Assert.AreSame(credentials.Get(null), credentials.Get(null));
        Assert.AreSame(credentials.Get(ClientId), credentials.Get(ClientId.ToUpperInvariant()));
    }

    [TestMethod]
    public async Task ExplicitIdentityIsPassedExactlyAndDoesNotFallbackOnAuthenticationFailure()
    {
        var localCalls = 0;
        var managedCalls = 0;
        var credentials = new GatewayCredentials(() =>
        {
            localCalls++;
            return new FakeCredential();
        }, id =>
        {
            managedCalls++;
            Assert.AreEqual(ClientId, id);
            return new FakeCredential(new AuthenticationFailedException("Managed identity unavailable."));
        });
        using var client = new AiGatewayClient(new Handler((_, _) => throw new AssertFailedException("No HTTP expected.")), credentials);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsExactlyAsync<AuthenticationFailedException>(() =>
                client.CompleteAsync(Endpoint, "model", "prompt", ClientId.ToUpperInvariant()));
        }

        Assert.AreEqual(0, localCalls);
        Assert.AreEqual(1, managedCalls);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("not-a-client-id")]
    [DataRow("00000000-0000-0000-0000-000000000000")]
    public async Task ExplicitInvalidIdentityNeverSelectsLocalCredentials(string? id)
    {
        using var client = NoAuthenticationExpected();
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            client.CompleteAsync(Endpoint, "model", "prompt", id!));
    }

    [TestMethod]
    [DataRow("http://example.ai.gateway.azure.com/default/models/openai/v1/")]
    [DataRow("https://example.ai.gateway.azure.com:8443/default/models/openai/v1/")]
    [DataRow("https://example.ai.gateway.azure.com.evil.example/default/models/openai/v1/")]
    [DataRow("https://evil.example/default/models/openai/v1/")]
    [DataRow("https://localhost/default/models/openai/v1/")]
    [DataRow("https://user:password@example.ai.gateway.azure.com/default/models/openai/v1/")]
    [DataRow("https://example.ai.gateway.azure.com/default/models/openai/v1/?scope=other")]
    [DataRow("https://example.ai.gateway.azure.com/default/models/openai/v1/#fragment")]
    [DataRow("https://example.ai.gateway.azure.com/default/models/openai/v1/responses")]
    [DataRow("relative/path")]
    public async Task RejectsUnsafeOrUnsupportedEndpointBeforeTokenAcquisition(string url)
    {
        using var client = NoAuthenticationExpected();
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            client.CompleteAsync(new Uri(url, UriKind.RelativeOrAbsolute), "model", "prompt"));
    }

    [TestMethod]
    public async Task RejectsOversizedUtf8PromptAndInvalidModelBeforeTokenAcquisition()
    {
        using var client = NoAuthenticationExpected();
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.CompleteAsync(Endpoint, "model", new string('\u2603', 21846)));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.CompleteAsync(Endpoint, "model", "  "));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.CompleteAsync(Endpoint, "bad\nmodel", "prompt"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.CompleteAsync(Endpoint, new string('a', 129), "prompt"));
    }

    [TestMethod]
    [DataRow(403, "gateway_forbidden")]
    [DataRow(401, "gateway_http_error")]
    [DataRow(429, "gateway_http_error")]
    [DataRow(500, "gateway_http_error")]
    [DataRow(307, "gateway_http_error")]
    public async Task PreservesActualHttpStatusWithoutErrorBodyOrRetry(int status, string code)
    {
        var calls = 0;
        using var client = Create((_, _) =>
        {
            calls++;
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent("sensitive upstream diagnostic")
            };
            response.Headers.Location = new Uri("https://evil.example/");
            return Task.FromResult(response);
        });
        var error = await Assert.ThrowsExactlyAsync<AiGatewayException>(() =>
            client.CompleteAsync(Endpoint, "model", "prompt"));
        Assert.AreEqual((HttpStatusCode)status, error.StatusCode);
        Assert.AreEqual(code, error.ErrorCode);
        Assert.IsFalse(error.ToString().Contains("sensitive upstream diagnostic", StringComparison.Ordinal));
        Assert.IsFalse(error.ToString().Contains("fake-test-access-token", StringComparison.Ordinal));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task ReturnsTruncationExplicitlyInsteadOfClaimingCompleteOutput()
    {
        using var client = Create((_, _) => Task.FromResult(Success("length")));
        var result = await client.CompleteAsync(Endpoint, "model", "prompt");
        Assert.AreEqual("length", result.FinishReason);
    }

    [TestMethod]
    [DataRow("{")]
    [DataRow("{}")]
    [DataRow("""{"choices":[null]}""")]
    [DataRow("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":" "}}]}""")]
    [DataRow("""{"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":"answer"}}]}""")]
    [DataRow("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"answer","refusal":"No"}}]}""")]
    [DataRow("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"answer","tool_calls":[]}}]}""")]
    public async Task RejectsMalformedOrUnsupportedCompletionWithSanitizedError(string body)
    {
        using var client = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body)
        }));
        var error = await Assert.ThrowsExactlyAsync<AiGatewayException>(() => client.CompleteAsync(Endpoint, "model", "prompt"));
        Assert.AreEqual("invalid_gateway_response", error.ErrorCode);
        Assert.AreEqual(HttpStatusCode.OK, error.StatusCode);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BoundsResponseEvenWithoutContentLength(bool knownLength)
    {
        using var client = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = knownLength
                ? new StringContent(new string('x', 1024 * 1024 + 1))
                : new StreamContent(new NonSeekableStream(new byte[1024 * 1024 + 1]))
        }));
        var error = await Assert.ThrowsExactlyAsync<AiGatewayException>(() => client.CompleteAsync(Endpoint, "model", "prompt"));
        Assert.AreEqual("invalid_gateway_response", error.ErrorCode);
    }

    [TestMethod]
    public async Task PreCanceledRequestNeverAcquiresCredentialsOrSendsHttp()
    {
        using var client = NoAuthenticationExpected();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            client.CompleteAsync(Endpoint, "model", "prompt", cancellation.Token));
    }

    [TestMethod]
    public async Task PropagatesCallerCancellationDuringResponseRead()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new WaitingStream();
        using var client = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
        }));
        var task = client.CompleteAsync(Endpoint, "model", "prompt", cancellation.Token);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => task);
    }

    [TestMethod]
    public async Task NetworkFailurePropagatesWithoutRetry()
    {
        var calls = 0;
        using var client = Create((_, _) =>
        {
            calls++;
            throw new HttpRequestException("Network unavailable.");
        });
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.CompleteAsync(Endpoint, "model", "prompt"));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task HistoryOverloadPreservesTextRolesAndUsesSelectedAuthenticationMode()
    {
        var localCalls = 0;
        var managedCalls = 0;
        var history = new[]
        {
            new AiGatewayMessage("system", "Be brief."),
            new AiGatewayMessage("user", "First question."),
            new AiGatewayMessage("assistant", "First answer."),
            new AiGatewayMessage("user", "Next question.")
        };
        using var client = new AiGatewayClient(new Handler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var messages = body.RootElement.GetProperty("messages");
            Assert.AreEqual(4, messages.GetArrayLength());
            for (var index = 0; index < history.Length; index++)
            {
                Assert.AreEqual(history[index].Role, messages[index].GetProperty("role").GetString());
                Assert.AreEqual(history[index].Content, messages[index].GetProperty("content").GetString());
            }
            Assert.AreEqual(1024, body.RootElement.GetProperty("max_completion_tokens").GetInt32());
            return Success();
        }), new GatewayCredentials(() => { localCalls++; return new FakeCredential(); },
            id => { managedCalls++; Assert.AreEqual(ClientId, id); return new FakeCredential(); }));
        await client.CompleteAsync(Endpoint, "model", history);
        Assert.AreEqual(1, localCalls);
        Assert.AreEqual(0, managedCalls);
        await client.CompleteAsync(Endpoint, "model", history, ClientId);
        Assert.AreEqual(1, localCalls);
        Assert.AreEqual(1, managedCalls);
    }

    [TestMethod]
    public async Task RejectsInvalidOrOversizedHistoryBeforeCredentials()
    {
        using var client = NoAuthenticationExpected();
        foreach (var history in new AiGatewayMessage[][]
        {
            [],
            [null!],
            [new("tool", "unsupported"), new("user", "next")],
            [new("user", " ")],
            [new("assistant", "not a user prompt")],
            [new("system", new string('a', 40000)), new("user", new string('b', 30000))],
            Enumerable.Repeat(new AiGatewayMessage("user", "text"), 65).ToArray()
        })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.CompleteAsync(Endpoint, "model", history));
        }
    }

    private static AiGatewayClient Create(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        FakeCredential? credential = null) =>
        new(new Handler(send), new GatewayCredentials(() => credential ?? new FakeCredential(),
            _ => credential ?? new FakeCredential()));

    private static AiGatewayClient NoAuthenticationExpected() => new(
        new Handler((_, _) => throw new AssertFailedException("No HTTP expected.")),
        new GatewayCredentials(() => throw new AssertFailedException("No local credential expected."),
            _ => throw new AssertFailedException("No managed credential expected.")));

    private static HttpResponseMessage Success(string reason = "stop") => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new
        {
            choices = new[] { new { finish_reason = reason, message = new { role = "assistant", content = "A useful answer." } } }
        })
    };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class FakeCredential(Exception? failure = null) : TokenCredential
    {
        internal string[] Scopes { get; private set; } = [];

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Scopes = requestContext.Scopes;
            cancellationToken.ThrowIfCancellationRequested();
            return failure is null
                ? ValueTask.FromResult(new AccessToken("fake-test-access-token", DateTimeOffset.UtcNow.AddMinutes(5)))
                : ValueTask.FromException<AccessToken>(failure);
        }
    }

    private sealed class NonSeekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }

    private sealed class WaitingStream : Stream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
