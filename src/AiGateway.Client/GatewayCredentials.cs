using System.Collections.Concurrent;
using Azure.Core;
using Azure.Identity;

namespace AiGateway.Client;

internal sealed class GatewayCredentials
{
    private readonly Lazy<TokenCredential> local;
    private readonly Func<string, TokenCredential> managedFactory;
    private readonly ConcurrentDictionary<string, Lazy<TokenCredential>> managed = new(StringComparer.OrdinalIgnoreCase);

    internal GatewayCredentials() : this(
        () => new AzureCliCredential(new AzureCliCredentialOptions { ProcessTimeout = TimeSpan.FromSeconds(10) }),
        id => new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(id)))
    {
    }

    internal GatewayCredentials(Func<TokenCredential> localFactory, Func<string, TokenCredential> managedFactory)
    {
        local = new Lazy<TokenCredential>(localFactory);
        this.managedFactory = managedFactory;
    }

    internal TokenCredential Get(string? clientId) => clientId is null
        ? local.Value
        : managed.GetOrAdd(clientId, id => new Lazy<TokenCredential>(() => managedFactory(id))).Value;
}
