namespace PrintToAny.Server;

public sealed class ServerOptions
{
    public const string SectionName = "PrintToAny";

    /// <summary>
    /// Shared key the agents present. Upload is the only thing it grants - there
    /// is no read endpoint behind it - so a leaked key permits submitting junk
    /// jobs, not reading anyone's documents.
    /// </summary>
    public string AgentApiKey { get; set; } = "";

    /// <summary>Where held job bytes live. ACL this to the service account only.</summary>
    public string JobStorePath { get; set; } = @"C:\ProgramData\PrintToAny\jobs";

    /// <summary>
    /// Unreleased jobs are deleted after this long. This is the privacy control
    /// that matters most: documents must not accumulate indefinitely.
    /// </summary>
    public int JobTtlHours { get; set; } = 8;

    public int PurgeIntervalMinutes { get; set; } = 15;

    /// <summary>Largest upload accepted, in bytes.</summary>
    public long MaxUploadBytes { get; set; } = 200L * 1024 * 1024;

    /// <summary>
    /// Queues excluded from the release list: the capture queue itself, and the
    /// virtual devices that would silently swallow a job.
    /// </summary>
    public string[] ExcludedPrinters { get; set; } =
    {
        "Print Anywhere",
        "Microsoft Print to PDF",
        "Microsoft XPS Document Writer",
        "Fax",
        "OneNote (Desktop)"
    };

    /// <summary>
    /// Public base URL, e.g. https://print.example.org - the address baked into
    /// every QR sticker.
    ///
    /// This MUST be set before printing stickers. Without it the URL is taken from
    /// the incoming request, so an administrator printing from the server console
    /// would produce stickers encoding http://localhost:5199 - useless on a phone,
    /// and only discovered after they are stuck to fifty printers.
    /// </summary>
    public string PublicBaseUrl { get; set; } = "";

    /// <summary>
    /// How often the printer list is re-read from WMI. Enumeration is slow (~6s
    /// with an unreachable printer), so it runs on a background timer and requests
    /// read a cached snapshot.
    /// </summary>
    public int PrinterRefreshSeconds { get; set; } = 20;

    /// <summary>
    /// True when reached through a reverse proxy or tunnel (Cloudflare Tunnel,
    /// nginx, IIS ARR). Makes the app trust X-Forwarded-Proto/For so it knows the
    /// original request was HTTPS.
    ///
    /// Without this behind a tunnel: Secure cookies are never sent, the HTTPS
    /// redirect loops, and generated URLs claim http.
    /// </summary>
    public bool BehindReverseProxy { get; set; }

    /// <summary>
    /// Refuse agent uploads that arrived through a reverse proxy or tunnel.
    ///
    /// The agent API key is present on every client machine, so an internet-
    /// reachable upload endpoint means one leaked key lets anyone submit print
    /// jobs. Documents would also be decrypted at the tunnel provider's edge.
    ///
    /// Agents talk to the server directly on the internal address, so they never
    /// carry proxy headers and are unaffected. Blocking the path at the edge as
    /// well is sensible, but this check is the one that does not depend on
    /// somebody configuring a dashboard correctly.
    ///
    /// Turn off only if your agents genuinely reach the server through a proxy.
    /// </summary>
    public bool RejectAgentUploadViaProxy { get; set; } = true;

    /// <summary>
    /// sAMAccountNames allowed to view the QR sticker sheet. Empty means nobody -
    /// deliberately, so an unconfigured install does not expose printer
    /// administration.
    /// </summary>
    public string[] AdminSamAccounts { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Release every waiting job the instant a sticker is scanned, with no tap.
    ///
    /// Off by default on purpose. A QR scan is easy to do accidentally, or at the
    /// wrong device, and the failure mode is a confidential document left in
    /// someone else's output tray - which is the thing pull printing exists to
    /// prevent. Turn it on only if that trade is understood.
    /// </summary>
    public bool AutoReleaseOnScan { get; set; }

    /// <summary>
    /// Claim to check first for the on-premises account name.
    ///
    /// Only useful if a claims mapping policy has been configured - Entra has no
    /// portal optional claim for onPremisesSamAccountName. When the claim is
    /// absent the server falls back to Graph and then to onprem_sid; see
    /// SamAccountResolver.
    /// </summary>
    public string OnPremSamClaim { get; set; } = "onprem_sam_account_name";

    /// <summary>
    /// Last-resort identity mapping: treat the part of the UPN before the @ as the
    /// sAMAccountName.
    ///
    /// Off by default, and it should stay off unless you have verified the two
    /// always match in your directory. Where they differ this resolves to the
    /// wrong person, and the failure is silent - someone sees, and can print,
    /// another person's documents.
    /// </summary>
    public bool AllowUpnPrefixFallback { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(AgentApiKey))
            throw new InvalidOperationException(
                "PrintToAny:AgentApiKey is required. Generate one and give the same value to the agents.");
        if (AgentApiKey.Length < 32)
            throw new InvalidOperationException(
                "PrintToAny:AgentApiKey must be at least 32 characters. Use a random value, not a passphrase.");
        if (string.IsNullOrWhiteSpace(JobStorePath))
            throw new InvalidOperationException("PrintToAny:JobStorePath is required.");
        if (JobTtlHours < 1)
            throw new InvalidOperationException("PrintToAny:JobTtlHours must be at least 1.");
    }
}
