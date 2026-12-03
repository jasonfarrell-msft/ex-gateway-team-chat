using System.Net;

namespace Service.GatewayChat;

internal static class LocalExecution
{
    internal static bool IsAllowed(HttpContext context, IConfiguration configuration)
    {
        var host = context.Request.Host.Host;
        var loopbackHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(host.Trim('[', ']'), out var hostAddress) && IPAddress.IsLoopback(hostAddress));
        return configuration.GetValue<bool>("LocalExecution:Enabled") &&
            string.IsNullOrEmpty(configuration["WEBSITE_INSTANCE_ID"]) &&
            string.IsNullOrEmpty(configuration["WEBSITE_SITE_NAME"]) &&
            string.IsNullOrEmpty(configuration["WEBSITE_HOSTNAME"]) &&
            context.Connection.LocalIpAddress is { } local && IPAddress.IsLoopback(local) &&
            context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote) &&
            loopbackHost;
    }
}
