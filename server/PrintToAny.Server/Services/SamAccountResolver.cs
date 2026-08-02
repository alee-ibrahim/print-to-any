using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;

namespace PrintToAny.Server.Services;

/// <summary>
/// Works out the caller's on-premises sAMAccountName - the value the print
/// spooler records as the job submitter, and therefore the only thing that can
/// match a person to their documents.
///
/// This is harder than it should be. `onPremisesSamAccountName` is NOT an Entra
/// optional claim: the optional-claims reference lists only `onprem_sid` for
/// on-premises data. Getting the account name itself into a JWT requires a claims
/// mapping policy created through Graph or PowerShell, plus acceptMappedClaims or
/// a custom signing key - too much to ask of an administrator who just wants the
/// thing to work.
///
/// So three routes are tried in order, each configurable from the portal alone:
///
///   1. A claim, if one is present. Covers anyone who HAS set up a mapping policy,
///      and costs nothing to check.
///   2. Microsoft Graph /me?$select=onPremisesSamAccountName. Needs only the
///      User.Read delegated permission, which new app registrations already have.
///      This is the recommended route.
///   3. The `onprem_sid` optional claim, translated to an account name against the
///      domain. Works without Graph, but the server must be domain-joined and able
///      to reach a domain controller.
///
/// Deriving the name from the UPN prefix is deliberately NOT in that list unless
/// switched on explicitly: where the prefix differs from sAMAccountName it would
/// hand one person another person's documents.
/// </summary>
public sealed class SamAccountResolver(
    // Resolved through the provider rather than injected: ITokenAcquisition only
    // exists when Entra is configured, and injecting it directly makes the whole
    // container fail to build in development, where it is not.
    IServiceProvider services,
    IHttpClientFactory httpClientFactory,
    IOptions<ServerOptions> options,
    ILogger<SamAccountResolver> log)
{
    private readonly ServerOptions _options = options.Value;

    /// <summary>Claim this resolver writes, and that the rest of the app reads.</summary>
    public const string ClaimType = "onprem_sam_account_name";

    public async Task<string?> ResolveAsync(ClaimsPrincipal principal, CancellationToken ct = default)
    {
        // 1. Already present?
        foreach (var claimType in new[] { _options.OnPremSamClaim, ClaimType, "samAccountName" })
        {
            var value = principal.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value)) return Normalise(value);
        }

        // 2. Graph.
        var fromGraph = await TryGraphAsync(principal, ct);
        if (!string.IsNullOrWhiteSpace(fromGraph)) return Normalise(fromGraph);

        // 3. onprem_sid, translated against the domain.
        var fromSid = TryTranslateOnPremSid(principal);
        if (!string.IsNullOrWhiteSpace(fromSid)) return Normalise(fromSid);

        // 4. UPN prefix, only if an administrator has accepted the risk.
        if (_options.AllowUpnPrefixFallback)
        {
            var upn = principal.FindFirst("preferred_username")?.Value
                      ?? principal.FindFirst(ClaimTypes.Upn)?.Value
                      ?? principal.FindFirst("upn")?.Value;
            var at = upn?.IndexOf('@') ?? -1;
            if (at > 0)
            {
                var prefix = upn![..at];
                log.LogWarning(
                    "Falling back to the UPN prefix '{Prefix}' for {Upn}. This is a guess: where the prefix differs from sAMAccountName it resolves to the wrong person.",
                    prefix, upn);
                return Normalise(prefix);
            }
        }

        return null;
    }

    private async Task<string?> TryGraphAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var tokenAcquisition = services.GetService<ITokenAcquisition>();
        if (tokenAcquisition is null)
        {
            // Entra is not configured - development only. The remaining routes
            // still apply.
            return null;
        }

        try
        {
            var token = await tokenAcquisition.GetAccessTokenForUserAsync(
                new[] { "User.Read" }, user: principal);

            var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://graph.microsoft.com/v1.0/me?$select=onPremisesSamAccountName,userPrincipalName");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning(
                    "Graph /me returned {Status}. Check the app registration has the User.Read delegated permission.",
                    (int)response.StatusCode);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            if (json.RootElement.TryGetProperty("onPremisesSamAccountName", out var element)
                && element.ValueKind == JsonValueKind.String)
            {
                return element.GetString();
            }

            // Cloud-only accounts have no on-premises name at all - a real answer,
            // not a failure, and one no amount of configuration will change.
            log.LogWarning(
                "Graph returned no onPremisesSamAccountName for this user. Cloud-only accounts have none, so their print jobs cannot be matched to them.");
            return null;
        }
        catch (Exception ex)
        {
            log.LogWarning("Could not read onPremisesSamAccountName from Graph: {Message}", ex.Message);
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private string? TryTranslateOnPremSid(ClaimsPrincipal principal)
    {
        var sid = principal.FindFirst("onprem_sid")?.Value
                  ?? principal.FindFirst(ClaimTypes.PrimarySid)?.Value;
        if (string.IsNullOrWhiteSpace(sid)) return null;

        try
        {
            // Returns DOMAIN\account; Normalise strips the domain, which is what the
            // spooler records.
            var account = (NTAccount)new SecurityIdentifier(sid).Translate(typeof(NTAccount));
            return account.Value;
        }
        catch (Exception ex)
        {
            log.LogWarning(
                "Could not translate onprem_sid '{Sid}' to an account name: {Message}. The server must be domain-joined and able to reach a domain controller for this route.",
                sid, ex.Message);
            return null;
        }
    }

    /// <summary>The spooler records a bare name, so drop any DOMAIN\ prefix.</summary>
    private static string Normalise(string value)
    {
        var slash = value.LastIndexOf('\\');
        return slash >= 0 ? value[(slash + 1)..] : value;
    }
}
