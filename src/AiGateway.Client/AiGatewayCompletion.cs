using System.Net;

namespace AiGateway.Client;

/// <summary>A text message in caller-managed chat history.</summary>
/// <param name="Role">system, user, or assistant.</param>
/// <param name="Content">Nonblank text. Total request history is limited to 65,536 UTF-8 bytes.</param>
public sealed record AiGatewayMessage(string Role, string Content);

/// <summary>A text response from one inference request.</summary>
/// <param name="Content">Assistant text. Treat this as untrusted content when displaying it.</param>
/// <param name="FinishReason">Either stop, or length when the output token limit truncated the response.</param>
public sealed record AiGatewayCompletion(string Content, string FinishReason);

/// <summary>A sanitized gateway HTTP failure or unsupported response. The upstream body is never included.</summary>
public sealed class AiGatewayException : Exception
{
    internal AiGatewayException(string errorCode, string message, HttpStatusCode statusCode)
        : base(message)
    {
        ErrorCode = errorCode;
        StatusCode = statusCode;
    }

    /// <summary>A stable classification: gateway_forbidden, gateway_http_error, or invalid_gateway_response.</summary>
    public string ErrorCode { get; }

    /// <summary>The actual upstream HTTP status, including 200 for an invalid successful response.</summary>
    public HttpStatusCode StatusCode { get; }
}
