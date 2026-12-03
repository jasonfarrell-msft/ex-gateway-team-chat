using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;
using Microsoft.Extensions.Options;
using AiGateway.Client;

namespace Service.GatewayChat;

internal sealed record ConversationRequest(string? ClientId, string? Model, bool RunLocally = false);
internal sealed record ChatMessage(string Role, string Content);
internal sealed record ApiError(string Code, string Message);
internal sealed record ConversationError(ApiError Error, int CompletedTurns);
internal sealed record ConversationResponse(string? ClientId, string Model, int Turns, IReadOnlyList<ChatMessage> Messages);
internal sealed record ConversationOutcome(int StatusCode, object Body);
internal sealed record ConversationExchange(int Turn, ChatMessage User, ChatMessage Assistant);

internal sealed class ConversationService(
    HttpClient httpClient,
    IGatewayTokens tokens,
    IOptions<GatewayOptions> options,
    ILogger<ConversationService> logger,
    AiGatewayClient localClient)
{
    private readonly HttpClient httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly IGatewayTokens tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
    private readonly GatewayOptions options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    private readonly ILogger<ConversationService> logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly AiGatewayClient localClient = localClient ?? throw new ArgumentNullException(nameof(localClient));

    public async Task<ConversationOutcome> RunAsync(string? clientId, string model, CancellationToken cancellationToken,
        Func<ConversationExchange, CancellationToken, Task>? onExchange = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var completedTurns = 0;
        var deliveringExchange = false;
        var history = new List<ChatMessage>
        {
            new("system", "You are helping plan a small community vegetable garden. Give one short practical tip per reply, at most 60 words. Do not call tools.")
        };

        try
        {
            for (var turn = 1; turn <= 10; turn++)
            {
                history.Add(new ChatMessage("user", turn == 1
                    ? "How should we start planning a small community vegetable garden?"
                    : $"Garden planning step {turn} of 10: give the next useful tip without repeating earlier advice."));
                string assistantText;
                if (clientId is null)
                {
                    var local = await localClient.CompleteAsync(new Uri(options.BaseUrl), model,
                        history.Select(message => new AiGatewayMessage(message.Role, message.Content)).ToArray(), deadline.Token);
                    if (local.FinishReason != "stop" || local.Content.Length > 4096)
                    {
                        logger.LogWarning("Gateway returned an incomplete or unsupported local completion at turn {Turn}.", turn);
                        return Failure(502, "invalid_gateway_response", "AI Gateway did not return a complete text response.");
                    }
                    assistantText = local.Content;
                }
                else
                {
                    var token = await tokens.GetAsync(clientId, deadline.Token);
                    using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(options.BaseUrl), "chat/completions"));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
                    request.Content = JsonContent.Create(new { model, messages = history, max_completion_tokens = 256 });
                    using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    if (!response.IsSuccessStatusCode)
                    {
                        logger.LogWarning("Gateway rejected conversation at turn {Turn} with HTTP {StatusCode}.", turn, (int)response.StatusCode);
                        return GatewayFailure(response.StatusCode);
                    }

                    await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                    var body = await BoundedBody.ReadAsync(stream, 32768, deadline.Token);
                    if (body is null)
                    {
                        logger.LogWarning("Gateway response exceeded the size limit at turn {Turn}.", turn);
                        return Failure(502, "invalid_gateway_response", "AI Gateway returned an oversized response.");
                    }

                    var completion = JsonSerializer.Deserialize<GatewayCompletion>(body, JsonSerializerOptions.Web);
                    if (completion?.Choices is not { Length: 1 } ||
                        completion.Choices[0] is not { FinishReason: "stop", Message: { Role: "assistant", Content: { Length: > 0 and <= 4096 } } message } ||
                        string.IsNullOrWhiteSpace(message.Content) || message.ToolCalls is not null || message.Refusal is not null)
                    {
                        logger.LogWarning("Gateway returned an incomplete or unsupported completion at turn {Turn}.", turn);
                        return Failure(502, "invalid_gateway_response", "AI Gateway did not return a complete text response.");
                    }
                    assistantText = message.Content;
                }

                history.Add(new ChatMessage("assistant", assistantText));
                completedTurns++;
                if (onExchange is not null)
                {
                    deliveringExchange = true;
                    await onExchange(new ConversationExchange(completedTurns, history[^2], history[^1]), deadline.Token);
                    deliveringExchange = false;
                }
            }

            return new ConversationOutcome(200, new ConversationResponse(clientId, model, completedTurns, history.Skip(1).ToArray()));
        }
        catch (AiGatewayException exception)
        {
            logger.LogWarning("Local gateway request failed after {CompletedTurns} turns with HTTP {StatusCode}.",
                completedTurns, (int)exception.StatusCode);
            return exception.ErrorCode == "invalid_gateway_response"
                ? Failure(502, "invalid_gateway_response", "AI Gateway did not return a complete text response.")
                : GatewayFailure(exception.StatusCode);
        }
        catch (AuthenticationFailedException)
        {
            if (clientId is null)
            {
                logger.LogWarning("Local Azure CLI token acquisition failed.");
                return Failure(503, "local_identity_unavailable", "The local Azure CLI identity is unavailable. Sign in with az login in the server's environment.");
            }
            logger.LogWarning("Selected managed identity token acquisition failed.");
            return Failure(503, "identity_unavailable", "The selected managed identity is unavailable. Use an Azure host with that identity attached.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Conversation deadline exceeded after {CompletedTurns} turns.", completedTurns);
            return Failure(504, "conversation_timeout", "The conversation exceeded its time limit.");
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Gateway connection failed after {CompletedTurns} turns.", completedTurns);
            return Failure(502, "gateway_unavailable", "Could not reach AI Gateway.");
        }
        catch (IOException) when (!deliveringExchange)
        {
            logger.LogWarning("Gateway response stream failed after {CompletedTurns} turns.", completedTurns);
            return Failure(502, "gateway_unavailable", "Could not read the AI Gateway response.");
        }
        catch (JsonException)
        {
            logger.LogWarning("Gateway returned invalid JSON after {CompletedTurns} turns.", completedTurns);
            return Failure(502, "invalid_gateway_response", "AI Gateway returned an invalid response.");
        }

        ConversationOutcome Failure(int status, string code, string message) =>
            new(status, new ConversationError(new ApiError(code, message), completedTurns));

        ConversationOutcome GatewayFailure(HttpStatusCode status) => status switch
        {
            HttpStatusCode.Forbidden => Failure(403, "gateway_forbidden", "AI Gateway denied access to the selected model."),
            HttpStatusCode.Unauthorized => Failure(401, "gateway_unauthorized",
                clientId is null ? "AI Gateway rejected the local Azure CLI credential." : "AI Gateway rejected the managed identity credential."),
            HttpStatusCode.TooManyRequests => Failure(429, "gateway_rate_limited", "AI Gateway rate or quota limit reached."),
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => Failure(504, "gateway_timeout", "AI Gateway timed out."),
            _ => Failure(502, "gateway_failure", "AI Gateway could not complete the request.")
        };
    }

    private sealed record GatewayCompletion(GatewayChoice?[]? Choices);
    private sealed record GatewayChoice(
        [property: JsonPropertyName("finish_reason")] string? FinishReason,
        GatewayMessage? Message);
    private sealed record GatewayMessage(
        string? Role, string? Content, JsonElement? Refusal,
        [property: JsonPropertyName("tool_calls")] JsonElement? ToolCalls);
}

internal static class BoundedBody
{
    public static async Task<byte[]?> ReadAsync(Stream stream, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, limit + 1 - (int)buffer.Length)), cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            buffer.Write(chunk, 0, read);
            if (buffer.Length > limit)
            {
                return null;
            }
        }
    }
}
