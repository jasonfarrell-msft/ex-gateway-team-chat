using System.Net;
using AiGateway.Client;
using Azure.Identity;

if (args.Length == 0 || args is ["--help"])
{
    Console.WriteLine($"Loaded {typeof(AiGatewayClient).Assembly.GetName().Name} from a local NuGet PackageReference.");
    Console.WriteLine("Usage: <trusted-gateway-url> <model> <prompt> [managed-identity-client-id]");
    Console.WriteLine("No client ID: existing Azure CLI context. Explicit ID: Azure-hosted UAMI only, no fallback.");
    Console.WriteLine("Supplying arguments performs one billable inference request. No arguments makes no Azure calls.");
    return 0;
}

if (args.Length is not (3 or 4) || !Uri.TryCreate(args[0], UriKind.Absolute, out var gateway))
{
    Console.Error.WriteLine("Expected: <trusted-gateway-url> <model> <prompt> [managed-identity-client-id].");
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
using var client = new AiGatewayClient();
try
{
    var completion = args.Length == 4
        ? await client.CompleteAsync(gateway, args[1], args[2], args[3], cancellation.Token)
        : await client.CompleteAsync(gateway, args[1], args[2], cancellation.Token);
    Console.WriteLine(completion.Content);
    Console.WriteLine($"Finish reason: {completion.FinishReason}");
    return 0;
}
catch (AiGatewayException error)
{
    Console.Error.WriteLine($"{error.ErrorCode} (HTTP {(int)error.StatusCode}): {error.Message}");
    return error.StatusCode == HttpStatusCode.Forbidden ? 3 : 1;
}
catch (AuthenticationFailedException)
{
    Console.Error.WriteLine("Azure authentication failed. Check the existing CLI context, or use a host with the explicit UAMI attached.");
    return 1;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("The request was canceled or exceeded its two-minute deadline.");
    return 1;
}
catch (ArgumentException error)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}
catch (HttpRequestException)
{
    Console.Error.WriteLine("Could not reach AI Gateway.");
    return 1;
}
catch (IOException)
{
    Console.Error.WriteLine("Could not read the AI Gateway response.");
    return 1;
}
