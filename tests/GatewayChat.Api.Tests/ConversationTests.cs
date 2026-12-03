using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Service.GatewayChat;
using AiGateway.Client;

namespace GatewayChat.Api.Tests;

[TestClass]
public sealed class ConversationTests
{
    private const string AstraId = "ed743ef9-033d-48b6-87b3-e40181f648d5";
    private const string MiniId = "193d2c86-05a2-41cd-abb2-4fef018ad248";
    private const string AstraModel = "gpt-6-astra-deployment";
    private const string MiniModel = "gpt-54-mini-deployment";

    [TestMethod]
    [DataRow("/conversations")]
    [DataRow("/conversations/stream")]
    public async Task LocalModeCallsPackagedNoIdOverloadWithCliHistoryAndNoManagedTokens(string route)
    {
        using var factory = new TestApi(new GatewayHandler(async (request, turn, token) =>
        {
            Assert.AreEqual("test-cli-token", request.Headers.Authorization?.Parameter);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Assert.AreEqual(1024, body.GetProperty("max_completion_tokens").GetInt32());
            Assert.AreEqual(turn * 2, body.GetProperty("messages").GetArrayLength());
            Assert.AreEqual("system", body.GetProperty("messages")[0].GetProperty("role").GetString());
            if (turn > 1)
            {
                Assert.AreEqual($"Tip {turn - 1}", body.GetProperty("messages")[turn * 2 - 2].GetProperty("content").GetString());
            }
            return Completion(turn);
        }), localEnabled: true);
        using var client = factory.CreateClient();
        using var metadataResponse = await client.GetAsync("/configuration");
        var metadata = await metadataResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(metadata.GetProperty("localExecutionAvailable").GetBoolean());
        using var response = await client.PostAsJsonAsync(route, new { model = MiniModel, runLocally = true });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadAsStringAsync();
        if (route.EndsWith("/stream", StringComparison.Ordinal))
        {
            var events = result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.HasCount(11, events);
            using var first = JsonDocument.Parse(events[0]);
            Assert.AreEqual(JsonValueKind.Null, first.RootElement.GetProperty("clientId").ValueKind);
            using var terminal = JsonDocument.Parse(events[^1]);
            Assert.AreEqual("complete", terminal.RootElement.GetProperty("type").GetString());
        }
        else
        {
            using var transcript = JsonDocument.Parse(result);
            Assert.AreEqual(JsonValueKind.Null, transcript.RootElement.GetProperty("clientId").ValueKind);
            Assert.AreEqual(10, transcript.RootElement.GetProperty("turns").GetInt32());
        }
        Assert.AreEqual(10, factory.Handler.Calls);
        Assert.AreEqual(10, factory.CliCredential.Calls);
        Assert.IsEmpty(factory.Tokens.ClientIds);
    }

    [TestMethod]
    [DataRow(false, true, true, "localhost", false)]
    [DataRow(true, false, true, "localhost", false)]
    [DataRow(true, true, false, "localhost", false)]
    [DataRow(true, true, true, "evil.example", false)]
    [DataRow(true, true, true, "localhost", true)]
    [DataRow(true, true, true, "127.0.0.1", true)]
    [DataRow(true, true, true, "[::1]", true)]
    public void LocalModeRequiresExplicitOptInBothLoopbackAddressesAndLoopbackHost(
        bool enabled, bool localLoopback, bool remoteLoopback, string host, bool allowed)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        context.Connection.LocalIpAddress = IPAddress.Parse(localLoopback ? "127.0.0.1" : "10.0.0.4");
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteLoopback ? "::1" : "203.0.113.1");
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        context.Request.Headers["X-Forwarded-Host"] = "localhost";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LocalExecution:Enabled"] = enabled.ToString()
        }).Build();
        Assert.AreEqual(allowed, LocalExecution.IsAllowed(context, config));
        foreach (var marker in new[] { "WEBSITE_HOSTNAME", "WEBSITE_SITE_NAME", "WEBSITE_INSTANCE_ID" })
        {
            config[marker] = "hosted-instance";
            Assert.IsFalse(LocalExecution.IsAllowed(context, config));
            config[marker] = null;
        }
    }

    [TestMethod]
    [DataRow("""{"model":"gpt-54-mini-deployment","runLocally":true,"clientId":null}""")]
    [DataRow("""{"model":"gpt-54-mini-deployment","runLocally":true,"ClientId":""}""")]
    [DataRow("""{"model":"gpt-54-mini-deployment","runLocally":true,"clientId":"ed743ef9-033d-48b6-87b3-e40181f648d5"}""")]
    [DataRow("""{"model":"gpt-54-mini-deployment"}""")]
    [DataRow("""{"model":"gpt-54-mini-deployment","runLocally":"true"}""")]
    public async Task RejectsContradictoryOrImplicitLocalModeBeforeAnyCredentials(string payload)
    {
        using var factory = new TestApi(new GatewayHandler((_, turn, _) => Task.FromResult(Completion(turn))), localEnabled: true);
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/conversations/stream", new StringContent(payload, Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, factory.CliCredential.Calls);
        Assert.IsEmpty(factory.Tokens.ClientIds);
        Assert.AreEqual(0, factory.Handler.Calls);
    }

    [TestMethod]
    public async Task RejectsLocalModeOnDefaultHostAndRejectsCrossOriginOnLoopbackBeforeCredentials()
    {
        foreach (var localEnabled in new[] { false, true })
        {
            using var factory = new TestApi(new GatewayHandler((_, turn, _) => Task.FromResult(Completion(turn))), localEnabled);
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/conversations/stream")
            {
                Content = JsonContent.Create(new { model = MiniModel, runLocally = true })
            };
            if (localEnabled) request.Headers.Add("Origin", "https://evil.example");
            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains(localEnabled ? "invalid_origin" : "local_execution_forbidden", await response.Content.ReadAsStringAsync());
            Assert.AreEqual(0, factory.CliCredential.Calls);
            Assert.IsEmpty(factory.Tokens.ClientIds);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LocalGatewayDenialAndCliAuthFailureAreDistinctAndNeverFallback(bool authFailure)
    {
        using var factory = new TestApi(new GatewayHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))), localEnabled: true);
        if (authFailure) factory.CliCredential.Failure = new AuthenticationFailedException("sensitive diagnostic");
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/conversations/stream", new { model = MiniModel, runLocally = true });
        Assert.AreEqual(authFailure ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Forbidden, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains(authFailure ? "local_identity_unavailable" : "gateway_forbidden", text);
        Assert.DoesNotContain("sensitive diagnostic", text);
        Assert.IsEmpty(factory.Tokens.ClientIds);
        Assert.AreEqual(authFailure ? 0 : 1, factory.Handler.Calls);
    }

    [TestMethod]
    public async Task StreamDeliversFirstExchangeBeforeRemainingInferenceCompletes()
    {
        var secondTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new TestApi(new GatewayHandler(async (_, turn, token) =>
        {
            if (turn == 2)
            {
                secondTurn.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return Completion(turn);
        }));
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/conversations/stream")
        {
            Content = JsonContent.Create(new { clientId = AstraId, model = AstraModel })
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        try
        {
            Assert.AreEqual("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            using var first = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);
            Assert.AreEqual(1, first.RootElement.GetProperty("turn").GetInt32());
            Assert.AreEqual(AstraId, first.RootElement.GetProperty("clientId").GetString());
            Assert.AreEqual(2, first.RootElement.GetProperty("messages").GetArrayLength());
            await secondTurn.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(2, factory.Handler.Calls);
            release.TrySetResult();
            var remaining = (await reader.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.HasCount(10, remaining);
            using var terminal = JsonDocument.Parse(remaining[^1]);
            Assert.AreEqual("complete", terminal.RootElement.GetProperty("type").GetString());
            Assert.AreEqual(10, factory.Handler.Calls);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public async Task StreamPreservesFirst403AndTerminatesLater403WithoutSuccess(int deniedTurn)
    {
        using var factory = new TestApi(new GatewayHandler((_, turn, _) => Task.FromResult(
            turn == deniedTurn ? new HttpResponseMessage(HttpStatusCode.Forbidden) : Completion(turn))));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/conversations/stream", new { clientId = MiniId, model = AstraModel });
        var body = await response.Content.ReadAsStringAsync();
        if (deniedTurn == 1)
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
            using var error = JsonDocument.Parse(body);
            Assert.AreEqual("gateway_forbidden", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        else
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var events = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.HasCount(deniedTurn, events);
            using var terminal = JsonDocument.Parse(events[^1]);
            Assert.AreEqual("error", terminal.RootElement.GetProperty("type").GetString());
            Assert.AreEqual(403, terminal.RootElement.GetProperty("status").GetInt32());
            Assert.AreEqual(deniedTurn - 1, terminal.RootElement.GetProperty("body").GetProperty("completedTurns").GetInt32());
            Assert.AreEqual("gateway_forbidden", terminal.RootElement.GetProperty("body").GetProperty("error").GetProperty("code").GetString());
            Assert.DoesNotContain("\"complete\"", body);
        }
        Assert.AreEqual(deniedTurn, factory.Handler.Calls);
    }

    [TestMethod]
    public async Task StreamDeliveryFailureStopsInferenceWithoutRetry()
    {
        using var handler = new GatewayHandler((_, turn, _) => Task.FromResult(Completion(turn)));
        using var client = new HttpClient(handler);
        using var packageClient = new AiGatewayClient();
        var service = new ConversationService(client, new FakeTokens(),
            Options.Create(new GatewayOptions { BaseUrl = "https://gateway.example/openai/v1/" }),
            NullLogger<ConversationService>.Instance, packageClient);
        await Assert.ThrowsAsync<IOException>(() => service.RunAsync(AstraId, AstraModel,
            CancellationToken.None, (_, _) => throw new IOException("client disconnected")));
        Assert.AreEqual(1, handler.Calls);
    }

    [TestMethod]
    public async Task FrontendAndMetadataUseExistingAllowlistWithoutCallingGateway()
    {
        using var factory = new TestApi(new GatewayHandler((_, turn, _) => Task.FromResult(Completion(turn))));
        using var client = factory.CreateClient();
        using var page = await client.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Choose your connection", await page.Content.ReadAsStringAsync());
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.AreEqual("same-origin", page.Headers.GetValues("Referrer-Policy").Single());
        Assert.IsTrue(page.Headers.CacheControl?.NoStore);
        using var script = await client.GetAsync("/app.js");
        Assert.AreEqual(HttpStatusCode.OK, script.StatusCode);
        using var response = await client.GetAsync("/configuration");
        var metadata = await response.Content.ReadFromJsonAsync<JsonElement>();
        CollectionAssert.AreEqual(new[] { AstraId, MiniId }, metadata.GetProperty("identities")
            .EnumerateArray().Select(item => item.GetProperty("clientId").GetString()).ToArray());
        CollectionAssert.AreEqual(new[] { AstraModel, MiniModel }, metadata.GetProperty("models")
            .EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.AreEqual(0, factory.Handler.Calls);
        Assert.IsEmpty(factory.Tokens.ClientIds);
    }

    [TestMethod]
    [DataRow("https://other.example", "cross-site", true, false)]
    [DataRow("null", "same-origin", true, false)]
    [DataRow(null, null, true, false)]
    [DataRow(null, "same-origin", true, false)]
    [DataRow("http://localhost", "same-origin", true, true)]
    public async Task BrowserPostsRequireSameOriginEvenWithAnAuthorizationHeader(
        string? origin, string? site, bool cookies, bool accepted)
    {
        using var factory = new TestApi(new GatewayHandler((_, turn, _) => Task.FromResult(Completion(turn))));
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/conversations")
        {
            Content = JsonContent.Create(new { clientId = MiniId, model = MiniModel })
        };
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (site is not null) request.Headers.Add("Sec-Fetch-Site", site);
        if (cookies) request.Headers.Add("Cookie", "AppServiceAuthSession=fixture");
        request.Headers.Add("Authorization", "Bearer not-an-exemption");
        using var response = await client.SendAsync(request);
        Assert.AreEqual(accepted ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        Assert.AreEqual(accepted ? 10 : 0, factory.Handler.Calls);
        if (!accepted) Assert.Contains("invalid_origin", await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    [DataRow(AstraId, AstraModel)]
    [DataRow(MiniId, MiniModel)]
    public async Task TenResponsesPreserveHistoryAndSelectedIdentity(string clientId, string model)
    {
        var observed = new List<JsonElement>();
        var handler = new GatewayHandler(async (request, turn, cancellationToken) =>
        {
            Assert.AreEqual($"test-token-{clientId}", request.Headers.Authorization?.Parameter);
            Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
            Assert.AreEqual("https://sandbox-ai-gateway-mx01.eastus2-01.ai.gateway.azure.com/default/models/openai/v1/chat/completions",
                request.RequestUri?.AbsoluteUri);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Assert.AreEqual(model, body.GetProperty("model").GetString());
            Assert.AreEqual(256, body.GetProperty("max_completion_tokens").GetInt32());
            var messages = body.GetProperty("messages");
            Assert.AreEqual(turn * 2, messages.GetArrayLength());
            Assert.AreEqual("system", messages[0].GetProperty("role").GetString());
            if (turn > 1)
            {
                var previous = observed[^1].GetProperty("messages");
                for (var index = 0; index < previous.GetArrayLength(); index++)
                {
                    Assert.AreEqual(previous[index].GetRawText(), messages[index].GetRawText());
                }
                Assert.AreEqual($"Tip {turn - 1}", messages[messages.GetArrayLength() - 2].GetProperty("content").GetString());
            }
            observed.Add(body.Clone());
            return Completion(turn);
        });
        using var factory = new TestApi(handler);
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/conversations", new { clientId, model });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var transcript = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(clientId, transcript.GetProperty("clientId").GetString());
        Assert.AreEqual(model, transcript.GetProperty("model").GetString());
        Assert.AreEqual(10, transcript.GetProperty("turns").GetInt32());
        Assert.AreEqual(20, transcript.GetProperty("messages").GetArrayLength());
        Assert.AreEqual(10, handler.Calls);
        CollectionAssert.AreEqual(Enumerable.Repeat(clientId, 10).ToArray(), factory.Tokens.ClientIds.ToArray());
    }

    [TestMethod]
    [DataRow(AstraId, MiniModel, 1)]
    [DataRow(MiniId, AstraModel, 1)]
    [DataRow(AstraId, AstraModel, 5)]
    public async Task Gateway403StopsImmediatelyAndSanitizesError(string clientId, string model, int deniedTurn)
    {
        var handler = new GatewayHandler((_, turn, _) => Task.FromResult(turn == deniedTurn
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("{\"message\":\"private-upstream-detail\",\"token\":\"private-token\"}")
            }
            : Completion(turn)));
        using var factory = new TestApi(handler);
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/conversations", new { clientId, model });

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.AreEqual(deniedTurn, handler.Calls);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("gateway_forbidden", error.GetProperty("error").GetProperty("code").GetString());
        Assert.AreEqual(deniedTurn - 1, error.GetProperty("completedTurns").GetInt32());
        Assert.DoesNotContain("private-", error.GetRawText());
        CollectionAssert.AreEqual(Enumerable.Repeat(clientId, deniedTurn).ToArray(), factory.Tokens.ClientIds.ToArray());
    }

    [TestMethod]
    [DataRow("", AstraModel)]
    [DataRow("not-a-guid", AstraModel)]
    [DataRow("00000000-0000-0000-0000-000000000001", AstraModel)]
    [DataRow(AstraId, "unconfigured-model")]
    [DataRow(AstraId, "")]
    public async Task InvalidSelectionDoesNotAcquireTokenOrCallGateway(string clientId, string model)
    {
        using var factory = new TestApi(new GatewayHandler((_, turn, _) => Task.FromResult(Completion(turn))));
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/conversations", new { clientId, model });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, factory.Handler.Calls);
        Assert.IsEmpty(factory.Tokens.ClientIds);
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("{")]
    [DataRow("{\"clientId\":1,\"model\":true}")]
    public async Task MissingOrMalformedJsonIs400(string json)
    {
        using var factory = new TestApi(new GatewayHandler((_, turn, _) => Task.FromResult(Completion(turn))));
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/conversations", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, factory.Handler.Calls);
        Assert.IsEmpty(factory.Tokens.ClientIds);
    }

    [TestMethod]
    public async Task RequestBodySizeIsBounded()
    {
        using var factory = new TestApi(new GatewayHandler((_, turn, _) => Task.FromResult(Completion(turn))));
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/conversations",
            new StringContent("{\"padding\":\"" + new string('x', 4096) + "\"}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.IsEmpty(factory.Tokens.ClientIds);
    }

    [TestMethod]
    [DataRow(401, 401, "gateway_unauthorized")]
    [DataRow(429, 429, "gateway_rate_limited")]
    [DataRow(500, 502, "gateway_failure")]
    [DataRow(302, 502, "gateway_failure")]
    [DataRow(504, 504, "gateway_timeout")]
    public async Task OtherUpstreamFailuresAreExplicit(int upstream, int expected, string code)
    {
        using var factory = new TestApi(new GatewayHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)upstream))));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/conversations", new { clientId = MiniId, model = MiniModel });

        Assert.AreEqual(expected, (int)response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(code, error.GetProperty("error").GetProperty("code").GetString());
        Assert.AreEqual(1, factory.Handler.Calls);
    }

    [TestMethod]
    [DataRow("{\"choices\":[null]}")]
    [DataRow("{\"choices\":null}")]
    [DataRow("not json")]
    [DataRow("{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"role\":\"assistant\",\"content\":\"truncated\"}}]}")]
    [DataRow("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"\"}}]}")]
    [DataRow("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"tip\",\"tool_calls\":[]}}]}")]
    public async Task MalformedOrIncompleteUpstreamStopsConversation(string json)
    {
        using var factory = new TestApi(new GatewayHandler((_, _, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) })));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/conversations", new { clientId = MiniId, model = MiniModel });

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(1, factory.Handler.Calls);
    }

    [TestMethod]
    public async Task ChunkedOversizedUpstreamBodyIsRejected()
    {
        using var factory = new TestApi(new GatewayHandler((_, _, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 32769))))
            })));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/conversations", new { clientId = MiniId, model = MiniModel });

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(1, factory.Handler.Calls);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task IdentityFailuresDoNotFallBackOrLeakDiagnostics(bool unavailable)
    {
        using var factory = new TestApi(new GatewayHandler((_, turn, _) => Task.FromResult(Completion(turn))));
        factory.Tokens.Failure = unavailable
            ? new CredentialUnavailableException("private-identity-detail")
            : new AuthenticationFailedException("private-identity-detail");
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/conversations", new { clientId = MiniId, model = MiniModel });

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, factory.Handler.Calls);
        Assert.HasCount(1, factory.Tokens.ClientIds);
        Assert.DoesNotContain("private-identity-detail", await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task ConcurrentSelectionsKeepTokensIsolatedAndRejectThirdConversation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;
        using var factory = new TestApi(new GatewayHandler(async (request, turn, cancellationToken) =>
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var expectedId = body.GetProperty("model").GetString() == AstraModel ? AstraId : MiniId;
            Assert.AreEqual($"test-token-{expectedId}", request.Headers.Authorization?.Parameter);
            if (Interlocked.Increment(ref waiting) == 2)
            {
                entered.SetResult();
            }
            await release.Task.WaitAsync(cancellationToken);
            return Completion(turn);
        }), localEnabled: true);
        using var client = factory.CreateClient();
        var astra = client.PostAsJsonAsync("/conversations", new { clientId = AstraId, model = AstraModel });
        var mini = client.PostAsJsonAsync("/conversations", new { clientId = MiniId, model = MiniModel });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var rejected = await client.PostAsJsonAsync("/conversations/stream", new { clientId = MiniId, model = MiniModel });
            Assert.AreEqual(HttpStatusCode.TooManyRequests, rejected.StatusCode);
            using var rejectedLocal = await client.PostAsJsonAsync("/conversations/stream", new { runLocally = true, model = MiniModel });
            Assert.AreEqual(HttpStatusCode.TooManyRequests, rejectedLocal.StatusCode);
            Assert.AreEqual(0, factory.CliCredential.Calls);
        }
        finally
        {
            release.TrySetResult();
        }
        using var astraResponse = await astra;
        using var miniResponse = await mini;
        Assert.AreEqual(HttpStatusCode.OK, astraResponse.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, miniResponse.StatusCode);
        Assert.AreEqual(20, factory.Handler.Calls);
    }

    [TestMethod]
    public async Task CallerCancellationStopsInference()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new GatewayHandler(async (_, _, cancellationToken) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Completion(1);
        });
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var packageClient = new AiGatewayClient();
        var service = new ConversationService(client, new FakeTokens(),
            Options.Create(new GatewayOptions { BaseUrl = "https://gateway.example/openai/v1/" }),
            NullLogger<ConversationService>.Instance, packageClient);
        using var cancellation = new CancellationTokenSource();
        var run = service.RunAsync(MiniId, MiniModel, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await run);
        Assert.AreEqual(1, handler.Calls);
    }

    [TestMethod]
    public async Task GatewayTimeoutIs504AndIsNotRetried()
    {
        using var factory = new TestApi(new GatewayHandler((_, _, _) => throw new TaskCanceledException()));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/conversations", new { clientId = MiniId, model = MiniModel });

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.AreEqual(1, factory.Handler.Calls);
    }

    [TestMethod]
    public async Task GatewayTransportFailureIs502AndIsNotRetried()
    {
        using var factory = new TestApi(new GatewayHandler((_, _, _) => throw new HttpRequestException("private-network-detail")));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/conversations", new { clientId = MiniId, model = MiniModel });

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(1, factory.Handler.Calls);
        Assert.DoesNotContain("private-network-detail", await response.Content.ReadAsStringAsync());
    }

    private static HttpResponseMessage Completion(int turn) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new
        {
            choices = new[]
            {
                new { finish_reason = "stop", message = new { role = "assistant", content = $"Tip {turn}" } }
            }
        })
    };

    private sealed class TestApi(GatewayHandler handler, bool localEnabled = false) : WebApplicationFactory<Program>
    {
        public GatewayHandler Handler { get; } = handler;
        public FakeTokens Tokens { get; } = new();
        public FakeCliCredential CliCredential { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["LocalExecution:Enabled"] = localEnabled.ToString() }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGatewayTokens>();
                services.AddSingleton<IGatewayTokens>(Tokens);
                services.AddHttpClient<ConversationService>().ConfigurePrimaryHttpMessageHandler(() => Handler);
                services.RemoveAll<AiGatewayClient>();
                services.AddSingleton(_ => new AiGatewayClient(Handler,
                    new GatewayCredentials(() => CliCredential,
                        _ => throw new AssertFailedException("Local execution must not request a UAMI."))));
                if (localEnabled) services.AddSingleton<IStartupFilter>(new LoopbackConnections());
            });
        }
    }

    private sealed class LoopbackConnections : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, continuation) =>
            {
                context.Connection.LocalIpAddress = IPAddress.Loopback;
                context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
                return continuation(context);
            });
            next(app);
        };
    }

    private sealed class FakeCliCredential : TokenCredential
    {
        public int Calls { get; private set; }
        public Exception? Failure { get; set; }
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            if (Failure is not null) return ValueTask.FromException<AccessToken>(Failure);
            return ValueTask.FromResult(new AccessToken("test-cli-token", DateTimeOffset.UtcNow.AddMinutes(5)));
        }
    }

    private sealed class FakeTokens : IGatewayTokens
    {
        public ConcurrentQueue<string> ClientIds { get; } = new();
        public Exception? Failure { get; set; }

        public ValueTask<AccessToken> GetAsync(string clientId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClientIds.Enqueue(clientId);
            if (Failure is not null)
            {
                throw Failure;
            }
            return ValueTask.FromResult(new AccessToken($"test-token-{clientId}", DateTimeOffset.UtcNow.AddHours(1)));
        }
    }

    private sealed class GatewayHandler(
        Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int calls;
        public int Calls => calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, Interlocked.Increment(ref calls), cancellationToken);
    }
}
