using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Options;

namespace Service.GatewayChat;

internal interface IGatewayTokens
{
    ValueTask<AccessToken> GetAsync(string clientId, CancellationToken cancellationToken);
}

internal sealed class ManagedIdentityTokens : IGatewayTokens
{
    private readonly Dictionary<string, ManagedIdentityCredential> credentials;
    private readonly TokenRequestContext tokenContext;

    public ManagedIdentityTokens(IOptions<GatewayOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        credentials = options.Value.AllowedClientIds.Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(id => id,
                id => new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(id)),
                StringComparer.OrdinalIgnoreCase);
        tokenContext = new TokenRequestContext([options.Value.TokenScope]);
    }

    public ValueTask<AccessToken> GetAsync(string clientId, CancellationToken cancellationToken) =>
        credentials[clientId].GetTokenAsync(tokenContext, cancellationToken);
}
