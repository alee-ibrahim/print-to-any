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
    private readonly ServerOptions _options = options.Value;
    private readonly byte[] _expected = Encoding.UTF8.GetBytes(options.Value.AgentApiKey);

    /// <summary>
    /// Headers that only appear when a request has been forwarded. Kestrel adds
    /// none of them, so a direct connection from an agent has none.
    ///
    /// X-Original-For is included because UseForwardedHeaders consumes
    /// X-Forwarded-For and moves the original value there - checking only the
    /// latter would miss every proxied request once that middleware is enabled.
    /// </summary>
    private static readonly string[] ProxyHeaders =
    {
        "CF-Ray", "CF-Connecting-IP", "X-Forwarded-For", "X-Original-For", "X-Forwarded-Host"
    };

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;

        if (_options.RejectAgentUploadViaProxy)
        {
            var via = ProxyHeaders.FirstOrDefault(h => http.Request.Headers.ContainsKey(h));
            if (via is not null)
            {
                // 404, not 403: an internet-facing upload endpoint should not
                // confirm it exists.
                log.LogWarning(
                    "Agent upload rejected: arrived through a proxy ({Header} present) from {Ip}. Agents must reach the server directly on the internal address.",
                    via, http.Connection.RemoteIpAddress);
                return Results.NotFound();
            }
        }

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
