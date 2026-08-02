using System.Management;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PrintToAny.Agent;

/// <summary>
/// Polls the paused capture queue, hands each finished job to the server, and
/// only then removes it from the queue.
///
/// The ordering matters: read -> upload -> delete. Nothing is written to disk,
/// so there is no second plaintext copy of the document to protect, and a failed
/// upload simply leaves the job where it was. The paused queue is the retry
/// buffer - it is already durable and already ACLed by Windows.
/// </summary>
public sealed class CaptureWorker : BackgroundService
{
    private readonly AgentOptions _options;
    private readonly JobUploader _uploader;
    private readonly ILogger<CaptureWorker> _log;

    // Jobs whose bytes could not be read. Retrying every tick would spam the log
    // to no purpose, so complain once each.
    private readonly HashSet<int> _unreadable = new();

    public CaptureWorker(IOptions<AgentOptions> options, JobUploader uploader, ILogger<CaptureWorker> log)
    {
        _options = options.Value;
        _uploader = uploader;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _options.Validate();

        _log.LogInformation("Capture agent started. Queue='{Queue}' Server='{Server}' Poll={Poll}s",
            _options.QueueName, _options.ServerUrl, _options.PollSeconds);

        var period = TimeSpan.FromSeconds(_options.PollSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_options.EnforcePaused) EnsurePaused();
                await ProcessQueueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Never let one bad tick kill the service - the queue would then
                // fill up silently with nobody's jobs being collected.
                _log.LogError(ex, "Capture tick failed; continuing.");
            }

            try { await Task.Delay(period, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        _log.LogInformation("Capture agent stopping.");
    }

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        PtaSpool.JobSummary[] jobs;
        try
        {
            jobs = PtaSpool.EnumJobIds(_options.QueueName);
        }
        catch (Exception ex)
        {
            _log.LogError("Cannot enumerate '{Queue}': {Message}. Is the queue installed?",
                _options.QueueName, ex.Message);
            return;
        }

        if (jobs.Length == 0) return;

        foreach (var summary in jobs)
        {
            ct.ThrowIfCancellationRequested();

            // Still being written by the application - its bytes are incomplete.
            if (summary.IsSpooling || summary.IsDeleting) continue;
            if (_unreadable.Contains(summary.JobId)) continue;

            PtaSpool.JobDetail? detail;
            try
            {
                detail = PtaSpool.GetJobDetail(_options.QueueName, summary.JobId);
            }
            catch (Exception ex)
            {
                _log.LogWarning("Job {JobId}: cannot read details: {Message}", summary.JobId, ex.Message);
                _unreadable.Add(summary.JobId);
                continue;
            }

            if (detail is null)
            {
                // Vanished between enumerate and read - normal if a user cancelled.
                continue;
            }

            if (summary.TotalPages == 0 && detail.Size == 0)
            {
                _log.LogWarning("Job {JobId} reports zero size; skipping this tick.", summary.JobId);
                continue;
            }

            if (detail.Size > _options.MaxJobBytes)
            {
                _log.LogError(
                    "Job {JobId} from {User} is {Size:N0} bytes, over the {Max:N0} limit. Left in the queue - raise Agent:MaxJobBytes or have the user split it.",
                    summary.JobId, detail.UserName, detail.Size, _options.MaxJobBytes);
                _unreadable.Add(summary.JobId);
                continue;
            }

            byte[] content;
            try
            {
                content = PtaSpool.ReadJobBytes(_options.QueueName, summary.JobId);
            }
            catch (Exception ex)
            {
                _log.LogWarning("Job {JobId}: cannot read spool bytes: {Message}", summary.JobId, ex.Message);
                _unreadable.Add(summary.JobId);
                continue;
            }

            if (content.Length == 0)
            {
                _log.LogWarning("Job {JobId} returned zero bytes; retrying next tick.", summary.JobId);
                continue;
            }

            if (detail.Setup is null)
            {
                // Release will fall back to the target queue's defaults, which is
                // how a landscape document ends up portrait. Worth knowing about.
                _log.LogWarning("Job {JobId} carried no DEVMODE - page setup cannot be reproduced on release.",
                    summary.JobId);
            }

            bool accepted = await _uploader.TryUploadAsync(detail, content, ct);
            if (!accepted) continue;   // leave it queued; retry next tick

            try
            {
                PtaSpool.DeleteJob(_options.QueueName, summary.JobId);
                _log.LogInformation("Job {JobId} handed off and removed from '{Queue}'.",
                    summary.JobId, _options.QueueName);
            }
            catch (Exception ex)
            {
                // The server already has it. Failing to delete means we may upload
                // a duplicate next tick - visible and recoverable, unlike deleting
                // a job the server never received.
                _log.LogError("Job {JobId} uploaded but could not be removed from the queue: {Message}. It may upload again.",
                    summary.JobId, ex.Message);
            }
        }
    }

    /// <summary>
    /// A user with Manage Printers rights can resume the queue, at which point
    /// every job drains to the dead port and is silently lost. Re-assert it.
    /// </summary>
    /// <summary>PRINTER_STATUS_PAUSED. See remarks in <see cref="EnsurePaused"/>.</summary>
    private const int PrinterStatusPaused = 0x00000001;

    private void EnsurePaused()
    {
        try
        {
            string escaped = _options.QueueName.Replace("'", "''");

            // PrinterState, NOT PrinterStatus. Measured on Windows 11:
            //   paused  -> PrinterStatus=1, PrinterState=1
            //   offline -> PrinterStatus=1, PrinterState=128
            //   ready   -> PrinterStatus=3, PrinterState=0
            // PrinterStatus is 1 ("Other") for both paused and offline, so it
            // cannot distinguish them. PrinterState carries the PRINTER_STATUS_*
            // bitmask and can.
            //
            // Getting this wrong is not harmless: Pause() on an already-paused
            // queue returns 0, so a bad check silently re-pauses on every tick and
            // fills the event log with warnings on every PC in the estate.
            using var searcher = new ManagementObjectSearcher(
                $"SELECT Name, PrinterState FROM Win32_Printer WHERE Name = '{escaped}'");

            foreach (ManagementObject printer in searcher.Get())
            {
                using (printer)
                {
                    var state = Convert.ToInt32(printer["PrinterState"] ?? 0);
                    if ((state & PrinterStatusPaused) != 0) return;   // already paused, nothing to say

                    _log.LogWarning("Queue '{Queue}' was not paused (PrinterState 0x{State:X}); re-pausing.",
                        _options.QueueName, state);
                    var rc = Convert.ToInt32(printer.InvokeMethod("Pause", null) ?? -1);
                    if (rc != 0)
                        _log.LogError("Failed to re-pause '{Queue}' (rc={Rc}). Jobs may be discarded to the dead port.",
                            _options.QueueName, rc);
                }
                return;
            }

            _log.LogError("Queue '{Queue}' not found while enforcing pause.", _options.QueueName);
        }
        catch (Exception ex)
        {
            _log.LogError("Could not verify pause state of '{Queue}': {Message}", _options.QueueName, ex.Message);
        }
    }
}
