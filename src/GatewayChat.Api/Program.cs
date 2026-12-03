using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Service.GatewayChat;
using AiGateway.Client;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 4096);
builder.Services.AddProblemDetails();
builder.Services.AddOptions<GatewayOptions>()
    .BindConfiguration("Gateway")
    .ValidateDataAnnotations()
    .Validate(GatewayOptions.IsValid, "Gateway requires a trusted HTTPS base URL, scope, client IDs and models.")
    .ValidateOnStart();
builder.Services.AddSingleton<IGatewayTokens, ManagedIdentityTokens>();
builder.Services.AddSingleton<AiGatewayClient>();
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
app.Use(async (context, next) =>
{
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; base-uri 'none'; object-src 'none'; frame-ancestors 'none'; form-action 'self'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "same-origin";
    context.Response.Headers.CacheControl = "no-store";
    if (HttpMethods.IsPost(context.Request.Method))
    {
        var origin = context.Request.Headers.Origin;
        var site = context.Request.Headers["Sec-Fetch-Site"];
        var hostname = builder.Configuration["WEBSITE_HOSTNAME"];
        var expectedOrigin = string.IsNullOrEmpty(hostname)
            ? $"{context.Request.Scheme}://{context.Request.Host}"
            : $"https://{hostname}";
        // Browsers must prove same-origin intent; non-browser bearer callers need no cookies.
        if ((origin.Count != 0 && (origin.Count != 1 || origin[0] != expectedOrigin)) ||
            (site.Count != 0 && (site.Count != 1 || site[0] != "same-origin")) ||
            (origin.Count == 0 && (context.Request.Headers.ContainsKey("Cookie") || site.Count != 0)))
        {
            await Results.Json(new ApiError("invalid_origin", "Use this application's same-origin interface."),
                statusCode: 403).ExecuteAsync(context);
            return;
        }
    }
    await next(context);
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.MapGet("/configuration", (HttpContext context, Microsoft.Extensions.Options.IOptions<GatewayOptions> options) => Results.Ok(new
{
    identities = options.Value.AllowedClientIds.Select((clientId, index) => new
    {
        clientId,
        label = options.Value.IdentityLabels.ElementAtOrDefault(index) ?? clientId
    }),
    models = options.Value.AllowedModels,
    localExecutionAvailable = LocalExecution.IsAllowed(context, builder.Configuration)
}));
app.MapGet("/health", () => Results.Ok(new { status = "ready" }));
app.MapPost("/conversations", (HttpContext context, ConversationService service,
    Microsoft.Extensions.Options.IOptions<GatewayOptions> options) =>
    HandleConversation(context, service, options, streaming: false)).RequireRateLimiting("conversations");
app.MapPost("/conversations/stream", (HttpContext context, ConversationService service,
    Microsoft.Extensions.Options.IOptions<GatewayOptions> options) =>
    HandleConversation(context, service, options, streaming: true)).RequireRateLimiting("conversations");
app.Run();

async Task<IResult> HandleConversation(HttpContext context, ConversationService service,
    Microsoft.Extensions.Options.IOptions<GatewayOptions> options, bool streaming)
{
    if (!context.Request.HasJsonContentType())
    {
        return Results.Json(new ApiError("unsupported_media_type", "Send application/json."), statusCode: 415);
    }

    ConversationRequest? request;
    var hasClientId = false;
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
        using var document = JsonDocument.Parse(body);
        hasClientId = document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.EnumerateObject().Any(property =>
                property.Name.Equals("clientId", StringComparison.OrdinalIgnoreCase));
    }
    catch (JsonException)
    {
        return Results.Json(new ApiError("invalid_request", "Send a JSON object with clientId and model."), statusCode: 400);
    }
    catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
    {
        return Results.Json(new ApiError("request_too_large", "Request body must not exceed 4096 bytes."), statusCode: 413);
    }

    if (request?.RunLocally == true && !LocalExecution.IsAllowed(context, builder.Configuration))
    {
        return Results.Json(new ApiError("local_execution_forbidden", "Local CLI mode is available only on an explicitly enabled loopback development host."),
            statusCode: 403);
    }

    var clientId = request?.ClientId;
    if (request is null || (request.RunLocally ? hasClientId :
            clientId is not { Length: 36 } ||
            !Guid.TryParseExact(clientId, "D", out _) ||
            !options.Value.AllowedClientIds.Contains(clientId, StringComparer.OrdinalIgnoreCase)) ||
        request.Model is not { Length: > 0 and <= 128 } model ||
        !options.Value.AllowedModels.Contains(model, StringComparer.Ordinal))
    {
        return Results.Json(new ApiError("invalid_selection", "Select a configured clientId and model."), statusCode: 400);
    }

    if (!streaming)
    {
        var jsonOutcome = await service.RunAsync(clientId, model, context.RequestAborted);
        return Results.Json(jsonOutcome.Body, statusCode: jsonOutcome.StatusCode);
    }

    async Task WriteEventAsync(object value, CancellationToken cancellationToken)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.ContentType = "application/x-ndjson";
            context.Response.Headers["X-Accel-Buffering"] = "no";
        }
        await context.Response.WriteAsync(JsonSerializer.Serialize(value, JsonSerializerOptions.Web) + "\n", cancellationToken);
        await context.Response.Body.FlushAsync(cancellationToken);
    }

    var outcome = await service.RunAsync(clientId, model, context.RequestAborted, async (exchange, token) =>
        await WriteEventAsync(new
        {
            type = "exchange", clientId, model, exchange.Turn,
            messages = new[] { exchange.User, exchange.Assistant }
        }, token));
    if (!context.Response.HasStarted)
    {
        return Results.Json(outcome.Body, statusCode: outcome.StatusCode);
    }

    using var terminalDeadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    terminalDeadline.CancelAfter(TimeSpan.FromSeconds(5));
    if (outcome.StatusCode == 200)
    {
        await WriteEventAsync(new { type = "complete", turns = 10 }, terminalDeadline.Token);
    }
    else
    {
        await WriteEventAsync(new { type = "error", status = outcome.StatusCode, body = outcome.Body }, terminalDeadline.Token);
    }
    return Results.Empty;
}

/// <summary>Entry point exposed for in-memory HTTP integration tests.</summary>
public partial class Program;
