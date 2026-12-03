using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Core;

namespace AiGateway.Client;

/// <summary>
/// Reusable client for one text-only Azure AI Gateway chat completion per call.
/// The caller must trust the gateway URL and be authorized for the requested model.
/// </summary>
public sealed class AiGatewayClient : IDisposable
{
    private const string Scope = "https://ai.gateway.azure.com/.default";
    private const int ResponseLimit = 1024 * 1024;
    private readonly HttpClient http;
    private readonly GatewayCredentials credentials;

    /// <summary>Creates a client with redirects and cookies disabled. Reuse and dispose the client.</summary>
    public AiGatewayClient() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }, new GatewayCredentials())
    {
    }

    internal AiGatewayClient(HttpMessageHandler handler, GatewayCredentials credentials)
    {
        http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        this.credentials = credentials;
    }

    /// <summary>Completes one prompt using the currently signed-in Azure CLI account.</summary>
    /// <param name="gatewayUrl">Trusted public Azure AI Gateway models/openai/v1 base URL or full chat/completions URL.</param>
    /// <param name="model">Gateway model alias.</param>
    /// <param name="prompt">User text, up to 65,536 UTF-8 bytes.</param>
    /// <param name="cancellationToken">Cancels token acquisition, HTTP transfer and response reading.</param>
    /// <returns>Assistant text and its stop or length finish reason.</returns>
    public Task<AiGatewayCompletion> CompleteAsync(Uri gatewayUrl, string model, string prompt,
        CancellationToken cancellationToken = default) =>
        CompleteCoreAsync(gatewayUrl, model, [new AiGatewayMessage("user", prompt)], null, cancellationToken);

    /// <summary>Completes one prompt using only the specified user-assigned managed identity, without fallback.</summary>
    /// <param name="gatewayUrl">Trusted public Azure AI Gateway models/openai/v1 base URL or full chat/completions URL.</param>
    /// <param name="model">Gateway model alias.</param>
    /// <param name="prompt">User text, up to 65,536 UTF-8 bytes.</param>
    /// <param name="clientId">Client ID GUID of an identity attached to the Azure execution host, not a secret or user ID.</param>
    /// <param name="cancellationToken">Cancels token acquisition, HTTP transfer and response reading.</param>
    /// <returns>Assistant text and its stop or length finish reason.</returns>
    public Task<AiGatewayCompletion> CompleteAsync(Uri gatewayUrl, string model, string prompt, string clientId,
        CancellationToken cancellationToken = default)
    {
        return CompleteCoreAsync(gatewayUrl, model, [new AiGatewayMessage("user", prompt)],
            ValidateClientId(clientId), cancellationToken);
    }

    /// <summary>Completes caller-managed text history using only the signed-in Azure CLI account.</summary>
    /// <param name="gatewayUrl">Trusted public Azure AI Gateway base or chat/completions URL.</param>
    /// <param name="model">Gateway model alias.</param>
    /// <param name="messages">One to 64 messages, ending in user, with at most 65,536 total UTF-8 content bytes.</param>
    /// <param name="cancellationToken">Cancels authentication, HTTP transfer and reading.</param>
    /// <returns>Assistant text and its stop or length finish reason.</returns>
    public Task<AiGatewayCompletion> CompleteAsync(Uri gatewayUrl, string model,
        IReadOnlyList<AiGatewayMessage> messages, CancellationToken cancellationToken = default) =>
        CompleteCoreAsync(gatewayUrl, model, messages, null, cancellationToken);

    /// <summary>Completes caller-managed text history using only the specified UAMI, without fallback.</summary>
    /// <param name="gatewayUrl">Trusted public Azure AI Gateway base or chat/completions URL.</param>
    /// <param name="model">Gateway model alias.</param>
    /// <param name="messages">One to 64 messages, ending in user, with at most 65,536 total UTF-8 content bytes.</param>
    /// <param name="clientId">Nonempty client ID GUID of a UAMI attached to the execution host.</param>
    /// <param name="cancellationToken">Cancels authentication, HTTP transfer and reading.</param>
    /// <returns>Assistant text and its stop or length finish reason.</returns>
    public Task<AiGatewayCompletion> CompleteAsync(Uri gatewayUrl, string model,
        IReadOnlyList<AiGatewayMessage> messages, string clientId, CancellationToken cancellationToken = default) =>
        CompleteCoreAsync(gatewayUrl, model, messages, ValidateClientId(clientId), cancellationToken);

    private static string ValidateClientId(string clientId)
    {
        if (clientId is null || !Guid.TryParseExact(clientId, "D", out var id) || id == Guid.Empty)
        {
            throw new ArgumentException("Supply a nonempty managed identity client ID GUID.", nameof(clientId));
        }

        return id.ToString("D");
    }

    private async Task<AiGatewayCompletion> CompleteCoreAsync(Uri gatewayUrl, string model, IReadOnlyList<AiGatewayMessage> messages,
        string? clientId, CancellationToken cancellationToken)
    {
        var endpoint = GetEndpoint(gatewayUrl);
        if (string.IsNullOrWhiteSpace(model) || model.Length > 128 || model.Any(char.IsControl))
        {
            throw new ArgumentException("Supply a model alias of at most 128 characters without control characters.", nameof(model));
        }

        ArgumentNullException.ThrowIfNull(messages);
        var history = messages.ToArray();
        if (history.Length is < 1 or > 64 || history.Any(message =>
                message is null || message.Role is not ("system" or "user" or "assistant") ||
                string.IsNullOrWhiteSpace(message.Content)) ||
            history[^1].Role != "user" ||
            history.Sum(message => (long)Encoding.UTF8.GetByteCount(message.Content)) > 65536)
        {
            throw new ArgumentException("Supply 1-64 nonblank text messages with system/user/assistant roles, ending in user, and at most 65,536 UTF-8 content bytes.", nameof(messages));
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        var accessToken = await credentials.Get(clientId)
            .GetTokenAsync(new TokenRequestContext([Scope]), token).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Token);
        request.Content = JsonContent.Create(new
        {
            model,
            messages = history,
            max_completion_tokens = 1024
        });
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw response.StatusCode == HttpStatusCode.Forbidden
                ? new AiGatewayException("gateway_forbidden", "AI Gateway denied access to the requested model.", response.StatusCode)
                : new AiGatewayException("gateway_http_error", $"AI Gateway returned HTTP {(int)response.StatusCode}.", response.StatusCode);
        }

        var body = await ReadResponseAsync(response.Content, token).ConfigureAwait(false);
        Completion? completion;
        try
        {
            completion = JsonSerializer.Deserialize<Completion>(body, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            throw InvalidResponse(response.StatusCode);
        }

        if (completion?.Choices is not { Length: 1 } ||
            completion.Choices[0] is not { FinishReason: "stop" or "length", Message: { Role: "assistant", Content: { } content } message } choice ||
            string.IsNullOrWhiteSpace(content) || message.ToolCalls is not null || message.Refusal is not null)
        {
            throw InvalidResponse(response.StatusCode);
        }

        return new AiGatewayCompletion(content, choice.FinishReason);

        AiGatewayException InvalidResponse(HttpStatusCode status) =>
            new("invalid_gateway_response", "AI Gateway did not return a supported text response.", status);

        async Task<byte[]> ReadResponseAsync(HttpContent responseContent, CancellationToken readToken)
        {
            if (responseContent.Headers.ContentLength > ResponseLimit)
            {
                throw InvalidResponse(response.StatusCode);
            }

            await using var stream = await responseContent.ReadAsStreamAsync(readToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(
                    chunk.AsMemory(0, Math.Min(chunk.Length, ResponseLimit + 1 - (int)buffer.Length)), readToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return buffer.ToArray();
                }

                buffer.Write(chunk, 0, read);
                if (buffer.Length > ResponseLimit)
                {
                    throw InvalidResponse(response.StatusCode);
                }
            }
        }
    }

    private static Uri GetEndpoint(Uri gatewayUrl)
    {
        ArgumentNullException.ThrowIfNull(gatewayUrl);
        if (!gatewayUrl.IsAbsoluteUri || gatewayUrl.Scheme != Uri.UriSchemeHttps || gatewayUrl.Port != 443 ||
            gatewayUrl.HostNameType != UriHostNameType.Dns ||
            !gatewayUrl.IdnHost.EndsWith(".ai.gateway.azure.com", StringComparison.OrdinalIgnoreCase) ||
            gatewayUrl.UserInfo.Length != 0 || gatewayUrl.Query.Length != 0 || gatewayUrl.Fragment.Length != 0)
        {
            throw new ArgumentException("Use a trusted HTTPS public Azure AI Gateway URL without credentials, query, fragment or custom port.", nameof(gatewayUrl));
        }

        var path = gatewayUrl.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/models/openai/v1", StringComparison.Ordinal))
        {
            path += "/chat/completions";
        }
        else if (!path.EndsWith("/models/openai/v1/chat/completions", StringComparison.Ordinal))
        {
            throw new ArgumentException("Use the models/openai/v1 base endpoint or its chat/completions route.", nameof(gatewayUrl));
        }

        return new UriBuilder(gatewayUrl) { Path = path }.Uri;
    }

    /// <summary>Disposes the client's HTTP connection pool. Do not dispose while requests are in progress.</summary>
    public void Dispose() => http.Dispose();

    private sealed record Completion(Choice?[]? Choices);
    private sealed record Choice(
        [property: JsonPropertyName("finish_reason")] string? FinishReason,
        Message? Message);
    private sealed record Message(string? Role, string? Content, JsonElement? Refusal,
        [property: JsonPropertyName("tool_calls")] JsonElement? ToolCalls);
}
