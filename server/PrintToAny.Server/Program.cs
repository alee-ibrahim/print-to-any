using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;
using Microsoft.Identity.Web.UI;
using PrintToAny.Server;
using PrintToAny.Server.Data;
using PrintToAny.Server.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddWindowsService(o => o.ServiceName = "PrintToAnyServer");

// ------------------------------------------------------------------ options

// Secrets live OUTSIDE the application directory.
//
// appsettings.json ships with the app and is readable by anyone who can read the
// publish folder, so it must stay blank in production. This file sits in
// ProgramData, ACLed to SYSTEM + Administrators by Install-Server.ps1, and holds
// the agent key and the Entra client secret. Environment variables still win over
// it, so a container or a service definition can override without touching disk.
var secretsPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
    "PrintToAny", "server.json");
builder.Configuration.AddJsonFile(secretsPath, optional: true, reloadOnChange: true);
builder.Configuration.AddEnvironmentVariables();

builder.Services.Configure<ServerOptions>(builder.Configuration.GetSection(ServerOptions.SectionName));
var serverOptions = builder.Configuration.GetSection(ServerOptions.SectionName).Get<ServerOptions>() ?? new ServerOptions();
serverOptions.Validate();

builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = serverOptions.MaxUploadBytes;
});
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = serverOptions.MaxUploadBytes);

// ----------------------------------------------------------------- services

var dataRoot = Path.GetDirectoryName(serverOptions.JobStorePath.TrimEnd('\\'))
               ?? AppContext.BaseDirectory;
var dbPath = Path.Combine(dataRoot, "printtoany.db");

// Install-Server.ps1 creates this, but the app must not depend on having been
// installed by it. Without this, running the server directly fails with
// "SQLite Error 14: unable to open database file", which says nothing useful
// about a missing directory.
Directory.CreateDirectory(dataRoot);
Directory.CreateDirectory(serverOptions.JobStorePath);

builder.Services.AddDbContext<AppDb>(o => o.UseSqlite($"Data Source={dbPath}"));

builder.Services.AddSingleton<JobStore>();
builder.Services.AddSingleton<PrinterCatalog>();
builder.Services.AddSingleton<ReleaseService>();
builder.Services.AddScoped<PrinterTagService>();   // scoped: touches AppDb
builder.Services.AddScoped<SamAccountResolver>();
builder.Services.AddHttpClient();
builder.Services.AddHostedService<PurgeService>();
builder.Services.AddHostedService<PrinterCatalogRefresher>();

// Behind Cloudflare Tunnel (or any reverse proxy) the app must be told the
// original request was HTTPS, or Secure cookies never get sent and the HTTPS
// redirect loops. cloudflared connects from loopback, so that is the known proxy.
if (serverOptions.BehindReverseProxy)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
                             | ForwardedHeaders.XForwardedHost;
        o.KnownProxies.Clear();
        o.KnownNetworks.Clear();
        o.KnownProxies.Add(System.Net.IPAddress.Loopback);
        o.KnownProxies.Add(System.Net.IPAddress.IPv6Loopback);
    });
}

// --------------------------------------------------------------------- auth
//
// The PWA authenticates server-side: Microsoft.Identity.Web runs the OIDC code
// flow and issues a cookie. No token ever reaches JavaScript, nothing is kept in
// browser storage, and there is no MSAL.js dependency to serve.
var azureAd = builder.Configuration.GetSection("AzureAd");
var entraConfigured = !string.IsNullOrWhiteSpace(azureAd["ClientId"])
                   && !string.IsNullOrWhiteSpace(azureAd["TenantId"]);

if (entraConfigured)
{
    builder.Services
        .AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApp(azureAd)
        // For Graph /me?$select=onPremisesSamAccountName. That property is not
        // available as an optional claim - see SamAccountResolver - so it has to
        // be fetched. User.Read is the lowest possible permission for it and is
        // granted to new app registrations by default.
        .EnableTokenAcquisitionToCallDownstreamApi(new[] { "User.Read" })
        .AddInMemoryTokenCaches();

    // Resolve the on-premises account name once, at sign-in, and store it as a
    // claim in the auth cookie. Every request afterwards reads the claim, so
    // there is one Graph call per sign-in rather than one per request.
    builder.Services.Configure<MicrosoftIdentityOptions>(
        OpenIdConnectDefaults.AuthenticationScheme, o =>
        {
            var onTokenValidated = o.Events.OnTokenValidated;
            o.Events.OnTokenValidated = async context =>
            {
                if (onTokenValidated is not null) await onTokenValidated(context);
                if (context.Principal is null) return;

                var resolver = context.HttpContext.RequestServices
                    .GetRequiredService<SamAccountResolver>();
                var logger = context.HttpContext.RequestServices
                    .GetRequiredService<ILogger<Program>>();

                var account = await resolver.ResolveAsync(context.Principal);
                if (string.IsNullOrWhiteSpace(account))
                {
                    // Sign-in still succeeds; the user simply sees an explanatory
                    // message instead of a job list. Failing the sign-in outright
                    // would be a worse experience and no more secure.
                    logger.LogError(
                        "Could not determine the on-premises account name for {User}. They will not see any print jobs.",
                        context.Principal.Identity?.Name ?? "(unknown)");
                    return;
                }

                if (context.Principal.Identity is ClaimsIdentity identity
                    && identity.FindFirst(SamAccountResolver.ClaimType) is null)
                {
                    identity.AddClaim(new Claim(SamAccountResolver.ClaimType, account));
                }
            };
        });
}
else if (builder.Environment.IsDevelopment())
{
    // Lets the agent upload path and the PWA's signed-out state be exercised
    // without a tenant. Protected endpoints answer 401 instead of redirecting to
    // Entra, which is what the page already handles.
    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie();
}
else
{
    // Never start unauthenticated outside Development. Without this the PWA would
    // happily serve one person's documents to anyone who asked.
    throw new InvalidOperationException(
        "AzureAd:ClientId and AzureAd:TenantId must be configured. Refusing to start without Entra " +
        "authentication, because every endpoint that lists or releases documents depends on it.");
}

var isDevelopment = builder.Environment.IsDevelopment();

builder.Services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
{
    o.Cookie.HttpOnly = true;
    // Always in production. Relaxed only for http://localhost during development.
    o.Cookie.SecurePolicy = isDevelopment ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    // Lax stops the cookie being attached to cross-site POSTs, which is what
    // protects the release endpoint from CSRF.
    o.Cookie.SameSite = SameSiteMode.Lax;
    o.SlidingExpiration = true;
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
});

builder.Services.AddAuthorization();
if (entraConfigured)
{
    // Supplies /MicrosoftIdentity/Account/SignIn and SignOut.
    builder.Services.AddRazorPages().AddMicrosoftIdentityUI();
}

var app = builder.Build();

// --------------------------------------------------------------- db + files

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDb>();
    db.Database.EnsureCreated();   // no migrations to manage for a single-server app
    app.Logger.LogInformation("Database ready at {Path}", dbPath);

    // Sweep documents with no matching row. Without this, anything that loses the
    // database - a restore, a manual delete - leaves people's documents on disk
    // with nothing left to expire them.
    try
    {
        var known = db.Jobs.Select(j => j.ContentPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orphans = Directory.Exists(serverOptions.JobStorePath)
            ? Directory.GetFiles(serverOptions.JobStorePath, "*.spl")
                       .Where(f => !known.Contains(f))
                       .ToList()
            : [];

        foreach (var orphan in orphans) File.Delete(orphan);

        if (orphans.Count > 0)
            app.Logger.LogWarning("Deleted {Count} orphaned document(s) with no database row.", orphans.Count);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Orphan sweep failed. Documents may remain in {Path}.", serverOptions.JobStorePath);
    }

    // Issue QR codes for any printer that has none. Existing codes are never
    // reissued - stickers already on walls must keep working.
    try
    {
        var tags = scope.ServiceProvider.GetRequiredService<PrinterTagService>();
        await tags.EnsureTagsAsync();
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Could not issue printer QR codes.");
    }
}

// Must run before anything that reads the scheme, host or client IP.
if (serverOptions.BehindReverseProxy) app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    // Non-negotiable in production: the auth cookie is Secure-only, and job
    // uploads are documents in transit.
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
if (entraConfigured)
{
    app.MapRazorPages();   // /MicrosoftIdentity/Account/SignIn|SignOut
}
else
{
    app.Logger.LogWarning(
        "Entra is NOT configured. Protected endpoints will return 401 and nobody can list or release jobs. Development only.");
}

// ============================================================ agent upload
//
// The only endpoint agents may call. Upload only - there is deliberately no read
// or release endpoint behind this key, so a leaked key permits submitting junk
// jobs rather than reading anyone's documents.
app.MapPost("/api/jobs", async (
        HttpRequest request,
        AppDb db,
        JobStore store,
        IOptions<ServerOptions> opts,
        ILogger<Program> log,
        CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "multipart/form-data required" });

    var form = await request.ReadFormAsync(ct);

    var metadataJson = form["metadata"].ToString();
    if (string.IsNullOrWhiteSpace(metadataJson))
        return Results.BadRequest(new { error = "metadata part missing" });

    var file = form.Files["content"];
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "content part missing or empty" });

    JobUploadMetadata? metadata;
    try
    {
        metadata = JsonSerializer.Deserialize<JobUploadMetadata>(metadataJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }
    catch (JsonException ex)
    {
        return Results.BadRequest(new { error = "metadata is not valid JSON: " + ex.Message });
    }

    if (metadata is null || string.IsNullOrWhiteSpace(metadata.Submitter))
        return Results.BadRequest(new { error = "metadata.submitter is required - without it nobody can ever claim this job" });

    // Write the document first, then the row. A failed commit must not leave the
    // file behind, so it is cleaned up explicitly.
    string contentPath;
    await using (var stream = file.OpenReadStream())
    {
        contentPath = await store.WriteAsync(stream, ct);
    }

    try
    {
        var record = new PrintJobRecord
        {
            Submitter = metadata.Submitter.Trim(),
            Document = string.IsNullOrWhiteSpace(metadata.Document) ? "(untitled)" : metadata.Document.Trim(),
            MachineName = metadata.MachineName,
            Datatype = string.IsNullOrWhiteSpace(metadata.Datatype) ? "RAW" : metadata.Datatype,
            SourceDriver = metadata.SourceDriver,
            PageSetupJson = metadata.PageSetup is null ? null : JsonSerializer.Serialize(metadata.PageSetup),
            Pages = metadata.Pages,
            Bytes = file.Length,
            CapturedUtc = metadata.CapturedUtc == default ? DateTime.UtcNow : metadata.CapturedUtc.UtcDateTime,
            ContentPath = contentPath
        };

        db.Jobs.Add(record);
        await db.SaveChangesAsync(ct);

        log.LogInformation("Accepted job {JobId} from {Submitter} on {Machine}: '{Document}' ({Bytes:N0} bytes)",
            record.Id, record.Submitter, record.MachineName, record.Document, record.Bytes);

        return Results.Created($"/api/jobs/{record.Id}", new { jobId = record.Id });
    }
    catch
    {
        store.Delete(contentPath);
        throw;
    }
})
.AllowAnonymous()
.AddEndpointFilter<AgentKeyFilter>()
.DisableAntiforgery();

// ================================================================= the PWA
//
// Every endpoint below is scoped to the caller. The ownership check is the line
// between this working and one person reading another person's documents, so it
// fails closed everywhere.

// Anonymous on purpose. If this required authorization, an unauthenticated fetch
// would be answered with an OIDC redirect to Entra, which the browser cannot
// follow from script. Returning a plain flag lets the page show a Sign in button.
app.MapGet("/api/me", (HttpContext http, IOptions<ServerOptions> opts) =>
{
    // The page needs to know WHERE to sign in: Entra in production, the dev stub
    // when running without a tenant.
    var signInUrl = entraConfigured ? "/MicrosoftIdentity/Account/SignIn" : "/dev/signin";
    var signOutUrl = entraConfigured ? "/MicrosoftIdentity/Account/SignOut" : "/dev/signout";

    // A template rather than a bare URL: after scanning a sticker the user must
    // come back to /p/<code>, not the home page, or they would have to find the
    // printer again by hand. The two providers spell the parameter differently.
    var signInUrlTemplate = entraConfigured
        ? "/MicrosoftIdentity/Account/SignIn?redirectUri={returnUrl}"
        : "/dev/signin?returnUrl={returnUrl}";

    if (http.User.Identity?.IsAuthenticated != true)
        return Results.Ok(new
        {
            authenticated = false, signInUrl, signInUrlTemplate, signOutUrl,
            devMode = !entraConfigured
        });

    var account = IdentityHelper.TryGetSamAccount(http.User, opts.Value, out var problem);
    if (account is null)
        return Results.Json(new { authenticated = true, error = problem, signInUrl, signInUrlTemplate, signOutUrl },
            statusCode: StatusCodes.Status403Forbidden);

    return Results.Ok(new
    {
        authenticated = true,
        samAccountName = account,
        displayName = http.User.FindFirst("name")?.Value ?? account,
        isAdmin = opts.Value.AdminSamAccounts.Contains(account, StringComparer.OrdinalIgnoreCase),
        signInUrl,
        signInUrlTemplate,
        signOutUrl,
        devMode = !entraConfigured,
        autoReleaseOnScan = opts.Value.AutoReleaseOnScan
    });
}).AllowAnonymous();

// ---------------------------------------------------------- dev sign-in stub
//
// Lets the PWA and the release path be exercised without an Entra tenant.
//
// Reachable ONLY when the environment is Development AND Entra is unconfigured.
// Production already refuses to start without Entra, so this cannot be mapped
// there - but the condition is stated explicitly rather than relying on that.
if (isDevelopment && !entraConfigured)
{
    app.Logger.LogWarning(
        "DEVELOPMENT SIGN-IN STUB IS ACTIVE at /dev/signin. Anyone can assume any identity. Never run this configuration anywhere real.");

    app.MapGet("/dev/signin", async (HttpContext http, string? user, string? returnUrl) =>
    {
        // Impersonates a chosen sAMAccountName - the same value the spooler
        // records as the job submitter, so ?user=asmith sees asmith's jobs.
        var account = string.IsNullOrWhiteSpace(user) ? Environment.UserName : user.Trim();
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim("onprem_sam_account_name", account),
                new Claim("name", $"{account} (dev)"),
                new Claim(ClaimTypes.NameIdentifier, $"dev:{account}")
            },
            CookieAuthenticationDefaults.AuthenticationScheme);

        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity));

        // Only ever redirect within this site. An unvalidated returnUrl is an open
        // redirect, and this one is reachable straight off a QR code.
        return Results.LocalRedirect(
            !string.IsNullOrEmpty(returnUrl) && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//")
                ? returnUrl
                : "/");
    }).AllowAnonymous();

    app.MapGet("/dev/signout", async (HttpContext http) =>
    {
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect("/");
    }).AllowAnonymous();
}

app.MapGet("/api/printers", (PrinterCatalog catalog) =>
    Results.Ok(catalog.List().Select(p => new
    {
        name = p.Name,
        location = p.Location,
        comment = p.Comment,
        online = p.IsOnline,
        status = p.StatusText
    }))).RequireAuthorization();

app.MapGet("/api/my/jobs", async (
        HttpContext http, AppDb db, IOptions<ServerOptions> opts, CancellationToken ct) =>
{
    var account = IdentityHelper.TryGetSamAccount(http.User, opts.Value, out var problem);
    if (account is null) return Results.Problem(problem, statusCode: StatusCodes.Status403Forbidden);

    var jobs = await db.Jobs
        .Where(j => j.Submitter == account && j.ReleasedUtc == null)
        .OrderByDescending(j => j.CapturedUtc)
        .ToListAsync(ct);

    return Results.Ok(jobs.Select(j => new
    {
        id = j.Id,
        document = j.Document,
        pages = j.Pages,
        bytes = j.Bytes,
        // Stamp Utc: SQLite returns Kind=Unspecified, which would serialise
        // without a 'Z' and make the browser read it as local time - a job
        // printed a minute ago would display as hours old.
        capturedUtc = DateTime.SpecifyKind(j.CapturedUtc, DateTimeKind.Utc),
        machineName = j.MachineName,
        pageSetup = j.PageSetupJson is null
            ? null
            : JsonSerializer.Deserialize<PageSetupDto>(j.PageSetupJson)?.Describe()
    }));
}).RequireAuthorization();

app.MapPost("/api/my/jobs/{id:int}/release", async (
        int id,
        ReleaseRequest body,
        HttpContext http,
        AppDb db,
        JobStore store,
        ReleaseService release,
        PrinterCatalog catalog,
        IOptions<ServerOptions> opts,
        ILogger<Program> log,
        CancellationToken ct) =>
{
    var account = IdentityHelper.TryGetSamAccount(http.User, opts.Value, out var problem);
    if (account is null) return Results.Problem(problem, statusCode: StatusCodes.Status403Forbidden);

    if (string.IsNullOrWhiteSpace(body.Printer))
        return Results.BadRequest(new { error = "printer is required" });

    // Validate against the catalogue rather than trusting the name: this string
    // is passed to the spooler.
    if (!catalog.Exists(body.Printer))
        return Results.BadRequest(new { error = $"unknown printer '{body.Printer}'" });

    var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == id, ct);
    if (job is null) return Results.NotFound();

    // Fail closed. Report 404 rather than 403 so this cannot be used to probe
    // whether a given job id exists.
    if (!string.Equals(job.Submitter, account, StringComparison.Ordinal))
    {
        log.LogWarning("SECURITY: {Caller} attempted to release job {JobId} belonging to {Owner}.",
            account, id, job.Submitter);
        return Results.NotFound();
    }

    if (job.IsReleased)
        return Results.Conflict(new { error = "job has already been released" });

    byte[] content;
    try
    {
        content = await store.ReadAsync(job.ContentPath, ct);
    }
    catch (FileNotFoundException)
    {
        log.LogError("Job {JobId} row exists but its content is gone ({Path}). Removing the row.", id, job.ContentPath);
        db.Jobs.Remove(job);
        await db.SaveChangesAsync(ct);
        return Results.Problem("The stored document is no longer available. Please print it again.",
            statusCode: StatusCodes.Status410Gone);
    }

    try
    {
        release.Release(job, content, body.Printer);
    }
    catch (Exception ex)
    {
        // Leave the job claimable so the user can retry on another device.
        log.LogError(ex, "Release of job {JobId} to '{Printer}' failed.", id, body.Printer);
        return Results.Problem($"Could not send to '{body.Printer}': {ex.Message}",
            statusCode: StatusCodes.Status502BadGateway);
    }

    job.ReleasedUtc = DateTime.UtcNow;
    job.ReleasedToPrinter = body.Printer;
    await db.SaveChangesAsync(ct);

    // The document has served its purpose - do not keep it.
    store.Delete(job.ContentPath);

    return Results.Ok(new { released = true, printer = body.Printer });
}).RequireAuthorization();

app.MapDelete("/api/my/jobs/{id:int}", async (
        int id, HttpContext http, AppDb db, JobStore store,
        IOptions<ServerOptions> opts, ILogger<Program> log, CancellationToken ct) =>
{
    var account = IdentityHelper.TryGetSamAccount(http.User, opts.Value, out var problem);
    if (account is null) return Results.Problem(problem, statusCode: StatusCodes.Status403Forbidden);

    var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == id, ct);
    if (job is null) return Results.NotFound();

    if (!string.Equals(job.Submitter, account, StringComparison.Ordinal))
    {
        log.LogWarning("SECURITY: {Caller} attempted to delete job {JobId} belonging to {Owner}.",
            account, id, job.Submitter);
        return Results.NotFound();
    }

    store.Delete(job.ContentPath);
    db.Jobs.Remove(job);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
}).RequireAuthorization();

// ======================================================== QR sticker flow
//
// A sticker on each printer carries https://<host>/p/<code>. Scan, sign in, tap.
// This is what makes the system usable where the Windows Location field is unset
// on much of the fleet - the sticker carries the identity, not the queue config.

// The scanned URL must serve the app itself. Static-file middleware knows nothing
// about /p/<code>, so hand back the shell and let it read the code from the path.
app.MapGet("/p/{code}", async (HttpContext http) =>
{
    var shell = Path.Combine(app.Environment.WebRootPath, "index.html");
    http.Response.ContentType = "text/html; charset=utf-8";
    // Never cache the shell: it is the entry point for every sticker.
    http.Response.Headers.CacheControl = "no-store";
    await http.Response.SendFileAsync(shell);
}).AllowAnonymous();

app.MapGet("/api/scan/{code}", async (
        string code,
        HttpContext http,
        AppDb db,
        PrinterTagService tags,
        PrinterCatalog catalog,
        IOptions<ServerOptions> opts,
        CancellationToken ct) =>
{
    var account = IdentityHelper.TryGetSamAccount(http.User, opts.Value, out var problem);
    if (account is null) return Results.Problem(problem, statusCode: StatusCodes.Status403Forbidden);

    var tag = await tags.FindByCodeAsync(code, ct);
    if (tag is null)
        return Results.NotFound(new { error = "That code does not match any printer. Check the sticker." });

    // The tag survives a queue being deleted, so confirm the target still exists
    // before offering to print to it.
    var printer = catalog.List().FirstOrDefault(p =>
        p.Name.Equals(tag.PrinterName, StringComparison.OrdinalIgnoreCase));
    if (printer is null)
        return Results.Problem(
            $"'{tag.PrinterName}' is no longer installed on the print server. Tell IT the sticker code is {tag.Code}.",
            statusCode: StatusCodes.Status410Gone);

    var jobs = await db.Jobs
        .Where(j => j.Submitter == account && j.ReleasedUtc == null)
        .OrderByDescending(j => j.CapturedUtc)
        .ToListAsync(ct);

    return Results.Ok(new
    {
        printer = new
        {
            code = tag.Code,
            name = printer.Name,
            label = tag.Label ?? printer.Name,
            online = printer.IsOnline,
            status = printer.StatusText
        },
        jobs = jobs.Select(j => new
        {
            id = j.Id,
            document = j.Document,
            pages = j.Pages,
            bytes = j.Bytes,
            capturedUtc = DateTime.SpecifyKind(j.CapturedUtc, DateTimeKind.Utc),
            pageSetup = j.PageSetupJson is null
                ? null
                : JsonSerializer.Deserialize<PageSetupDto>(j.PageSetupJson)?.Describe()
        })
    });
}).RequireAuthorization();

app.MapPost("/api/scan/{code}/release", async (
        string code,
        ScanReleaseRequest body,
        HttpContext http,
        AppDb db,
        JobStore store,
        ReleaseService release,
        PrinterTagService tags,
        PrinterCatalog catalog,
        IOptions<ServerOptions> opts,
        ILogger<Program> log,
        CancellationToken ct) =>
{
    var account = IdentityHelper.TryGetSamAccount(http.User, opts.Value, out var problem);
    if (account is null) return Results.Problem(problem, statusCode: StatusCodes.Status403Forbidden);

    var tag = await tags.FindByCodeAsync(code, ct);
    if (tag is null) return Results.NotFound(new { error = "Unknown printer code." });

    if (!catalog.Exists(tag.PrinterName))
        return Results.Problem($"'{tag.PrinterName}' is no longer installed.",
            statusCode: StatusCodes.Status410Gone);

    // Scope the query to the caller FIRST, then filter by the requested ids, so a
    // forged id can never widen the set beyond the caller's own jobs.
    var query = db.Jobs.Where(j => j.Submitter == account && j.ReleasedUtc == null);
    if (body.JobIds is { Length: > 0 })
        query = query.Where(j => body.JobIds.Contains(j.Id));

    var jobs = await query.OrderBy(j => j.CapturedUtc).ToListAsync(ct);
    if (jobs.Count == 0) return Results.NotFound(new { error = "Nothing waiting to print." });

    var released = new List<object>();
    var failed = new List<object>();

    foreach (var job in jobs)
    {
        byte[] content;
        try
        {
            content = await store.ReadAsync(job.ContentPath, ct);
        }
        catch (FileNotFoundException)
        {
            log.LogError("Job {JobId} has no content at {Path}; removing the row.", job.Id, job.ContentPath);
            db.Jobs.Remove(job);
            failed.Add(new { id = job.Id, document = job.Document, error = "No longer available - print it again." });
            continue;
        }

        try
        {
            release.Release(job, content, tag.PrinterName);
            job.ReleasedUtc = DateTime.UtcNow;
            job.ReleasedToPrinter = tag.PrinterName;
            released.Add(new { id = job.Id, document = job.Document });
        }
        catch (Exception ex)
        {
            // Keep it claimable: the user can walk to another device and retry.
            log.LogError(ex, "Release of job {JobId} to '{Printer}' failed.", job.Id, tag.PrinterName);
            failed.Add(new { id = job.Id, document = job.Document, error = ex.Message });
        }
    }

    await db.SaveChangesAsync(ct);
    foreach (var job in jobs.Where(j => j.ReleasedUtc.HasValue)) store.Delete(job.ContentPath);

    return Results.Ok(new { printer = tag.Label ?? tag.PrinterName, released, failed });
}).RequireAuthorization();

// ============================================================ sticker sheet

app.MapGet("/api/admin/printers", async (
        HttpContext http, PrinterTagService tags, PrinterCatalog catalog,
        IOptions<ServerOptions> opts, CancellationToken ct) =>
{
    // An explicit 403, not Results.Forbid(): with cookie auth, Forbid redirects to
    // an AccessDenied page that does not exist here, surfacing as a confusing 404.
    if (!AdminHelper.IsAdmin(http.User, opts.Value))
        return Results.Json(new { error = "Not an administrator of this print server." },
            statusCode: StatusCodes.Status403Forbidden);

    await tags.EnsureTagsAsync(ct);
    var all = await tags.ListAsync(ct);
    var installed = catalog.List().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    // Served from config, not the request, so the pages show the URL that will
    // actually be printed on the sticker.
    var baseUrl = string.IsNullOrWhiteSpace(opts.Value.PublicBaseUrl)
        ? $"{http.Request.Scheme}://{http.Request.Host}"
        : opts.Value.PublicBaseUrl.TrimEnd('/');

    return Results.Ok(new
    {
        baseUrl,
        publicBaseUrlConfigured = !string.IsNullOrWhiteSpace(opts.Value.PublicBaseUrl),
        printers = all.Select(t => new
        {
            code = t.Code,
            printerName = t.PrinterName,
            label = t.Label ?? t.PrinterName,
            installed = installed.ContainsKey(t.PrinterName),
            status = installed.TryGetValue(t.PrinterName, out var p) ? p.StatusText : "Not installed",
            url = $"{baseUrl}/p/{t.Code}"
        })
    });
}).RequireAuthorization();

// The label is the whole point of the sticker: it is what someone reads to know
// they are at the right device. Auto-generated labels are the queue name, which
// is meaningless in a corridor ("Brother DCP-L3551CDW series Printer"), so this
// has to be editable - "2F - Finance, by the kitchen".
app.MapPatch("/api/admin/printers/{code}", async (
        string code, UpdateLabelRequest body, HttpContext http,
        AppDb db, PrinterTagService tags, IOptions<ServerOptions> opts,
        ILogger<Program> log, CancellationToken ct) =>
{
    if (!AdminHelper.IsAdmin(http.User, opts.Value))
        return Results.Json(new { error = "Not an administrator of this print server." },
            statusCode: StatusCodes.Status403Forbidden);

    var tag = await tags.FindByCodeAsync(code, ct);
    if (tag is null) return Results.NotFound(new { error = "Unknown printer code." });

    var label = body.Label?.Trim();
    if (string.IsNullOrEmpty(label))
        return Results.BadRequest(new { error = "A label is required - it is what users read on the sticker." });
    if (label.Length > 256)
        return Results.BadRequest(new { error = "Label is too long (max 256 characters)." });

    tag.Label = label;
    await db.SaveChangesAsync(ct);
    log.LogInformation("Label for '{Printer}' ({Code}) set to '{Label}'.", tag.PrinterName, tag.Code, label);

    return Results.Ok(new { code = tag.Code, label = tag.Label });
}).RequireAuthorization();

// For a sticker that has been damaged, photographed somewhere it should not have
// been, or peeled off and moved to the wrong device.
app.MapPost("/api/admin/printers/{code}/regenerate", async (
        string code, HttpContext http, AppDb db, PrinterTagService tags,
        IOptions<ServerOptions> opts, ILogger<Program> log, CancellationToken ct) =>
{
    if (!AdminHelper.IsAdmin(http.User, opts.Value))
        return Results.Json(new { error = "Not an administrator of this print server." },
            statusCode: StatusCodes.Status403Forbidden);

    var tag = await tags.FindByCodeAsync(code, ct);
    if (tag is null) return Results.NotFound(new { error = "Unknown printer code." });

    var oldCode = tag.Code;
    tag.Code = await tags.NewCodeAsync(ct);
    await db.SaveChangesAsync(ct);

    // Deliberately invalidates the old code - that is the point. The sticker on
    // the device must be replaced or nobody can print there.
    log.LogWarning("Code for '{Printer}' changed {Old} -> {New}. The old sticker no longer works and must be replaced.",
        tag.PrinterName, oldCode, tag.Code);

    return Results.Ok(new { oldCode, code = tag.Code, label = tag.Label });
}).RequireAuthorization();

app.MapDelete("/api/admin/printers/{code}", async (
        string code, HttpContext http, AppDb db, PrinterTagService tags,
        IOptions<ServerOptions> opts, ILogger<Program> log, CancellationToken ct) =>
{
    if (!AdminHelper.IsAdmin(http.User, opts.Value))
        return Results.Json(new { error = "Not an administrator of this print server." },
            statusCode: StatusCodes.Status403Forbidden);

    var tag = await tags.FindByCodeAsync(code, ct);
    if (tag is null) return Results.NotFound(new { error = "Unknown printer code." });

    // If the queue still exists, startup will simply issue a fresh code - so this
    // is only meaningful for printers that have been decommissioned.
    db.PrinterTags.Remove(tag);
    await db.SaveChangesAsync(ct);
    log.LogWarning("Removed printer tag {Code} for '{Printer}'.", tag.Code, tag.PrinterName);

    return Results.NoContent();
}).RequireAuthorization();

app.MapGet("/api/admin/qr/{code}.svg", async (
        string code, HttpContext http, PrinterTagService tags,
        IOptions<ServerOptions> opts, CancellationToken ct) =>
{
    // An explicit 403, not Results.Forbid(): with cookie auth, Forbid redirects to
    // an AccessDenied page that does not exist here, surfacing as a confusing 404.
    if (!AdminHelper.IsAdmin(http.User, opts.Value))
        return Results.Json(new { error = "Not an administrator of this print server." },
            statusCode: StatusCodes.Status403Forbidden);

    var tag = await tags.FindByCodeAsync(code, ct);
    if (tag is null) return Results.NotFound();

    // Absolute URL, because the QR is read by a phone camera that has no notion of
    // the current origin.
    //
    // PublicBaseUrl wins over the incoming request: printing stickers from the
    // server console would otherwise encode http://localhost:5199 into all of
    // them, which is only discovered after they are on fifty printers.
    var baseUrl = string.IsNullOrWhiteSpace(opts.Value.PublicBaseUrl)
        ? $"{http.Request.Scheme}://{http.Request.Host}"
        : opts.Value.PublicBaseUrl.TrimEnd('/');
    var target = $"{baseUrl}/p/{tag.Code}";

    using var generator = new QRCoder.QRCodeGenerator();
    // ECC level Q: stickers get scuffed, toner-smudged and peeled at the corners.
    using var data = generator.CreateQrCode(target, QRCoder.QRCodeGenerator.ECCLevel.Q);
    var svg = new QRCoder.SvgQRCode(data).GetGraphic(6);

    http.Response.Headers.CacheControl = "no-store";
    return Results.Content(svg, "image/svg+xml");
}).RequireAuthorization();

// The administration pages are NOT static files - see the csproj note. Serving
// them from wwwroot would publish the admin UI to anyone who can reach the
// tunnel, even though its data endpoints are gated. Handed out here only to an
// administrator.
foreach (var page in new[] { "admin.html", "stickers.html" })
{
    var pageName = page;
    app.MapGet($"/{pageName}", async (HttpContext http, IOptions<ServerOptions> opts) =>
    {
        if (!AdminHelper.IsAdmin(http.User, opts.Value))
            return Results.NotFound();   // 404, not 403: do not advertise that it exists

        var path = Path.Combine(AppContext.BaseDirectory, "private", pageName);
        if (!File.Exists(path)) return Results.NotFound();

        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers.CacheControl = "no-store";
        await http.Response.SendFileAsync(path);
        return Results.Empty;
    }).RequireAuthorization();
}

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

if (string.IsNullOrWhiteSpace(serverOptions.PublicBaseUrl))
{
    app.Logger.LogWarning(
        "PrintToAny:PublicBaseUrl is not set. QR stickers will encode whatever host the request arrived on - print them from the server console and every sticker will point at localhost. Set it before printing any.");
}

app.Run();

// ------------------------------------------------------------------ helpers

internal static class IdentityHelper
{
    /// <summary>
    /// Resolves the caller's on-premises account name, which is what the spooler
    /// recorded as the job submitter.
    ///
    /// Fails closed. There is deliberately no silent fallback to the UPN prefix:
    /// where the prefix differs from sAMAccountName that would hand one member
    /// another member's documents. The fallback exists but must be switched on
    /// knowingly.
    /// </summary>
    public static string? TryGetSamAccount(ClaimsPrincipal user, ServerOptions options, out string problem)
    {
        problem = "";

        foreach (var claimType in new[] { options.OnPremSamClaim, "onprem_sam_account_name", "samAccountName" })
        {
            var value = user.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value)) return Normalise(value);
        }

        problem =
            "Your on-premises account name could not be determined, so your print jobs cannot be matched to you. " +
            "An administrator needs to grant this app the 'User.Read' delegated Microsoft Graph permission " +
            "(Entra > App registrations > API permissions), or add the 'onprem_sid' optional claim " +
            "(Token configuration) if the server is domain-joined. " +
            "Note there is no 'onpremisessamaccountname' optional claim in Entra - it is not available that way.";
        return null;
    }

    /// <summary>Strip any DOMAIN\ prefix; the spooler records the bare name.</summary>
    private static string Normalise(string value)
    {
        var slash = value.LastIndexOf('\\');
        return slash >= 0 ? value[(slash + 1)..] : value;
    }
}

internal static class AdminHelper
{
    /// <summary>
    /// Sticker administration is gated on an explicit allow-list. An empty list
    /// means nobody, so an unconfigured install does not expose it.
    /// </summary>
    public static bool IsAdmin(ClaimsPrincipal user, ServerOptions options)
    {
        var account = IdentityHelper.TryGetSamAccount(user, options, out _);
        return account is not null
            && options.AdminSamAccounts.Contains(account, StringComparer.OrdinalIgnoreCase);
    }
}

internal sealed record ReleaseRequest(string Printer);
internal sealed record UpdateLabelRequest(string? Label);

/// <summary>Empty or absent JobIds means "everything waiting".</summary>
internal sealed record ScanReleaseRequest(int[]? JobIds);

internal sealed class JobUploadMetadata
{
    public string? Submitter { get; set; }
    public string? Document { get; set; }
    public string? MachineName { get; set; }
    public string? Datatype { get; set; }
    public string? SourceDriver { get; set; }
    public int Pages { get; set; }
    public long Bytes { get; set; }
    public DateTimeOffset CapturedUtc { get; set; }
    public PageSetupDto? PageSetup { get; set; }
}
