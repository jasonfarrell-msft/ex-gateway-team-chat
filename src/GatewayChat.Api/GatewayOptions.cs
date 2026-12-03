using System.ComponentModel.DataAnnotations;

namespace Service.GatewayChat;

internal sealed class GatewayOptions
{
    [Required]
    public string BaseUrl { get; set; } = "";

    [Required]
    public string TokenScope { get; set; } = "";

    [Required, MinLength(1), MaxLength(16)]
    public string[] AllowedClientIds { get; set; } = [];

    [Required, MinLength(1), MaxLength(16)]
    public string[] AllowedModels { get; set; } = [];

    public string[] IdentityLabels { get; set; } = [];

    public static bool IsValid(GatewayOptions options) =>
        Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        options.BaseUrl.EndsWith("/", StringComparison.Ordinal) &&
        Uri.TryCreate(options.TokenScope, UriKind.Absolute, out var scope) &&
        scope.Scheme == Uri.UriSchemeHttps && scope.UserInfo.Length == 0 &&
        scope.Query.Length == 0 && scope.Fragment.Length == 0 &&
        options.TokenScope.EndsWith("/.default", StringComparison.Ordinal) &&
        options.AllowedClientIds is { Length: > 0 and <= 16 } &&
        options.AllowedClientIds.All(id => Guid.TryParseExact(id, "D", out _)) &&
        options.AllowedModels is { Length: > 0 and <= 16 } &&
        options.AllowedModels.All(model => !string.IsNullOrWhiteSpace(model) && model.Length <= 128);
}
