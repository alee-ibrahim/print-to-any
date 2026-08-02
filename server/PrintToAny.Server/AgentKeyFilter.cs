using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace PrintToAny.Server;

/// <summary>
/// Authenticates capture agents on the upload endpoint with a shared bearer key.
///
/// A shared key is adequate here only because of how narrowly it is scoped: the
/// single endpoint it guards accepts uploads and nothing else. There is no read
/// or release path behind it, so a leaked key lets someone submit junk print
/// jobs - a nuisance, not a disclosure.
/// </summary>
public sealed class AgentKeyFilter(IOptions<ServerOptions> options, ILogger<AgentKeyFilter> log)
    : IEndpointFilter
{
    private readonly byte[] _expected = Encoding.UTF8.GetBytes(options.Value.AgentApiKey);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var header = http.Request.Headers.Authorization.ToString();

        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            log.LogWarning("Upload rejected from {Ip}: missing bearer token.",
                http.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }

        var presented = Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim());

        // Fixed-time comparison so a wrong key cannot be recovered by timing.
        // FixedTimeEquals requires equal lengths, so compare those separately -
        // key length is not a useful secret.
        if (presented.Length != _expected.Length ||
            !CryptographicOperations.FixedTimeEquals(presented, _expected))
        {
            log.LogWarning("Upload rejected from {Ip}: invalid agent key.",
                http.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }

        return await next(context);
    }
}
