using Microsoft.Extensions.Options;

namespace PrintToAny.Server.Services;

/// <summary>
/// Keeps the printer snapshot warm so no user request ever pays for a WMI
/// enumeration - measured at ~6.4 seconds on a server with one unreachable
/// printer.
///
/// The interval is a freshness-versus-cost trade: printer status does not change
/// second to second, and someone standing at a device cares far more about the
/// page appearing instantly than about a status that is 20 seconds stale.
/// </summary>
public sealed class PrinterCatalogRefresher(
    PrinterCatalog catalog,
    IOptions<ServerOptions> options,
    ILogger<PrinterCatalogRefresher> log) : BackgroundService
{
    private readonly ServerOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, _options.PrinterRefreshSeconds));
        log.LogInformation("Printer catalogue refresher started, every {Interval}.", interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Off the request path on purpose, so the cost is invisible to users.
                var printers = await Task.Run(catalog.Refresh, stoppingToken);
                log.LogDebug("Printer catalogue refreshed: {Count} queue(s).", printers.Count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Keep the last good snapshot rather than emptying the printer list,
                // which would leave users unable to release anything.
                log.LogError(ex, "Printer refresh failed; keeping the previous snapshot.");
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
