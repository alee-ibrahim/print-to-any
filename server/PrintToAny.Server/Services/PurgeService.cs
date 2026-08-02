using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PrintToAny.Server.Data;

namespace PrintToAny.Server.Services;

/// <summary>
/// Deletes jobs nobody released. This is the privacy control that matters most:
/// without it, every document anyone ever printed accumulates on disk forever -
/// which is exactly the defect FollowMeFree has, where printed jobs are moved to
/// a "Printed" folder rather than deleted.
/// </summary>
public sealed class PurgeService(
    IServiceScopeFactory scopeFactory,
    JobStore store,
    IOptions<ServerOptions> options,
    ILogger<PurgeService> log) : BackgroundService
{
    private readonly ServerOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, _options.PurgeIntervalMinutes));
        log.LogInformation("Purge service started. TTL {Ttl}h, checking every {Interval}.",
            _options.JobTtlHours, interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PurgeOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Purge pass failed; will retry.");
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PurgeOnceAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddHours(-_options.JobTtlHours);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();

        var expired = await db.Jobs
            .Where(j => j.CapturedUtc < cutoff)
            .ToListAsync(ct);

        if (expired.Count == 0) return;

        foreach (var job in expired)
        {
            // Delete the document first. If the row survives a crash we get a
            // harmless orphan row; the reverse would leave a document with no
            // record that it should be gone.
            store.Delete(job.ContentPath);
            db.Jobs.Remove(job);
        }

        await db.SaveChangesAsync(ct);
        log.LogInformation("Purged {Count} job(s) older than {Ttl}h.", expired.Count, _options.JobTtlHours);
    }
}
