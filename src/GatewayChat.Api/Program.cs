using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Service.GatewayChat;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 4096);
builder.Services.AddProblemDetails();
builder.Services.AddOptions<GatewayOptions>()
    .BindConfiguration("Gateway")
    .ValidateDataAnnotations()
    .Validate(GatewayOptions.IsValid, "Gateway requires a trusted HTTPS base URL, scope, client IDs and models.")
    .ValidateOnStart();
builder.Services.AddSingleton<IGatewayTokens, ManagedIdentityTokens>();
builder.Services.AddHttpClient<ConversationService>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    .RemoveAllLoggers();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddConcurrencyLimiter("conversations", limiter =>
    {
        limiter.PermitLimit = 2;
        limiter.QueueLimit = 0;
        limiter.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
    });
});

var app = builder.Build();
app.UseExceptionHandler();
app.UseRateLimiter();
app.MapGet("/health", () => Results.Ok(new { status = "ready" }));
app.MapPost("/conversations", async (HttpContext context, ConversationService service,
    Microsoft.Extensions.Options.IOptions<GatewayOptions> options) =>
{
    if (!context.Request.HasJsonContentType())
    {
        return Results.Json(new ApiError("unsupported_media_type", "Send application/json."), statusCode: 415);
    }

    ConversationRequest? request;
    try
    {
        if (context.Request.ContentLength > 4096)
        {
            return Results.Json(new ApiError("request_too_large", "Request body must not exceed 4096 bytes."), statusCode: 413);
        }

        var body = await BoundedBody.ReadAsync(context.Request.Body, 4096, context.RequestAborted);
        if (body is null)
        {
            return Results.Json(new ApiError("request_too_large", "Request body must not exceed 4096 bytes."), statusCode: 413);
        }

        request = JsonSerializer.Deserialize<ConversationRequest>(body, JsonSerializerOptions.Web);
    }
    catch (JsonException)
    {
        return Results.Json(new ApiError("invalid_request", "Send a JSON object with clientId and model."), statusCode: 400);
    }
    catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
    {
        return Results.Json(new ApiError("request_too_large", "Request body must not exceed 4096 bytes."), statusCode: 413);
    }

    if (request?.ClientId is not { Length: 36 } clientId ||
        !Guid.TryParseExact(clientId, "D", out _) ||
        !options.Value.AllowedClientIds.Contains(clientId, StringComparer.OrdinalIgnoreCase) ||
        request.Model is not { Length: > 0 and <= 128 } model ||
        !options.Value.AllowedModels.Contains(model, StringComparer.Ordinal))
    {
        return Results.Json(new ApiError("invalid_selection", "Select a configured clientId and model."), statusCode: 400);
    }

    var outcome = await service.RunAsync(clientId, model, context.RequestAborted);
    return Results.Json(outcome.Body, statusCode: outcome.StatusCode);
}).RequireRateLimiting("conversations");
app.Run();

/// <summary>Entry point exposed for in-memory HTTP integration tests.</summary>
public partial class Program;
