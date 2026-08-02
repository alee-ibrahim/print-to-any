using System.Management;
using Microsoft.Extensions.Options;

namespace PrintToAny.Server.Services;

public sealed record PrinterInfo(
    string Name,
    string? Location,
    string? Comment,
    string? DriverName,
    bool IsOnline,
    string StatusText);

/// <summary>
/// The release targets: physical printer queues installed locally on this server.
/// Nothing is shared, and clients never see these - the server drives its own
/// queues on the user's behalf.
/// </summary>
/// <summary>
/// The release targets: physical printer queues installed locally on this server.
///
/// Enumerating Win32_Printer is SLOW - measured at ~6.4 seconds on a machine with
/// one unreachable printer, because WMI probes each device. Calling it per request
/// made /api/printers take 6s and the admin page 12s, and the PWA polls every 10
/// seconds. So the result is cached and refreshed on a background timer: user
/// requests read a snapshot and never wait on WMI.
/// </summary>
public sealed class PrinterCatalog(IOptions<ServerOptions> options, ILogger<PrinterCatalog> log)
{
    private readonly ServerOptions _options = options.Value;

    private readonly object _loadLock = new();
    private volatile IReadOnlyList<PrinterInfo>? _snapshot;
    private DateTime _snapshotUtc = DateTime.MinValue;

    /// <summary>Age at which a snapshot is refreshed on the next read, if the
    /// background refresher has somehow not done it.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

    public DateTime SnapshotUtc => _snapshotUtc;

    /// <summary>
    /// Cached view. Blocks on WMI only for the very first caller after startup,
    /// and only if the background warm-up has not finished yet.
    /// </summary>
    public IReadOnlyList<PrinterInfo> List()
    {
        var snapshot = _snapshot;
        if (snapshot is not null && DateTime.UtcNow - _snapshotUtc < MaxAge) return snapshot;

        lock (_loadLock)
        {
            // Another thread may have refreshed while we waited for the lock -
            // without this check a burst of requests each pays the 6s cost.
            snapshot = _snapshot;
            if (snapshot is not null && DateTime.UtcNow - _snapshotUtc < MaxAge) return snapshot;
            return RefreshLocked();
        }
    }

    /// <summary>Called by the background refresher.</summary>
    public IReadOnlyList<PrinterInfo> Refresh()
    {
        lock (_loadLock) return RefreshLocked();
    }

    private IReadOnlyList<PrinterInfo> RefreshLocked()
    {
        var started = DateTime.UtcNow;
        var result = Enumerate();
        var elapsed = DateTime.UtcNow - started;

        _snapshot = result;
        _snapshotUtc = DateTime.UtcNow;

        if (elapsed > TimeSpan.FromSeconds(2))
        {
            log.LogWarning(
                "Enumerating printers took {Elapsed:N1}s for {Count} queue(s). An unreachable printer makes WMI slow; the cache hides it from users but check for offline queues.",
                elapsed.TotalSeconds, result.Count);
        }
        return result;
    }

    /// <summary>Matches the "(redirected 7)" suffix Windows appends to session-
    /// redirected printers.</summary>
    private static readonly System.Text.RegularExpressions.Regex RedirectedSuffix =
        new(@"\(redirected \d+\)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase
            | System.Text.RegularExpressions.RegexOptions.Compiled);

    private IReadOnlyList<PrinterInfo> Enumerate()
    {
        var excluded = new HashSet<string>(_options.ExcludedPrinters, StringComparer.OrdinalIgnoreCase);
        var results = new List<PrinterInfo>();

        try
        {
            // Every property read below must appear here. Reading one that was not
            // selected throws ManagementException("Not found") rather than
            // returning null - PortName being absent silently emptied this list.
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, Location, Comment, DriverName, PortName, WorkOffline, PrinterState FROM Win32_Printer");

            foreach (ManagementObject printer in searcher.Get())
            {
                using (printer)
                {
                    var name = printer["Name"] as string;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (excluded.Contains(name)) continue;

                    // RDP/session-redirected printers belong to whoever is logged
                    // into the server console, not to the estate. Releasing to one
                    // would print on an administrator's own desk.
                    if (RedirectedSuffix.IsMatch(name)) continue;

                    var driver = printer["DriverName"] as string;
                    if (driver is not null &&
                        driver.Equals("Remote Desktop Easy Print", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Virtual devices that would silently swallow a released job,
                    // or block on a save-file prompt nobody can see in a service.
                    var port = printer["PortName"] as string;
                    if (port is not null &&
                        (port.StartsWith("nul", StringComparison.OrdinalIgnoreCase) ||
                         port.Equals("PORTPROMPT:", StringComparison.OrdinalIgnoreCase) ||
                         port.Equals("SHRFAX:", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var state = Convert.ToInt32(printer["PrinterState"] ?? 0);

                    // WorkOffline alone is not enough: the HP that Get-Printer
                    // reports as Offline has WorkOffline = False, and would have
                    // been offered as a working target.
                    //
                    // Paused counts as unusable too. A paused queue accepts the job
                    // and never prints it, which from the user's side is
                    // indistinguishable from the document vanishing.
                    var offline = (printer["WorkOffline"] is bool w && w)
                                  || (state & PrinterStatusOffline) != 0
                                  || (state & PrinterStatusNotAvailable) != 0
                                  || (state & PrinterStatusPaused) != 0;

                    results.Add(new PrinterInfo(
                        Name: name,
                        Location: CleanLocation(printer["Location"] as string),
                        Comment: printer["Comment"] as string,
                        DriverName: printer["DriverName"] as string,
                        IsOnline: !offline,
                        StatusText: DescribeState(state, printer["WorkOffline"] is bool wo && wo)));
                }
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Could not enumerate printers.");
        }

        // Location often encodes floor and department, e.g. "2F - Finance", so ordering
        // by it groups the list the way people actually navigate the building.
        return results
            .OrderBy(p => string.IsNullOrEmpty(p.Location) ? "zzz" : p.Location, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool Exists(string name) =>
        List().Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// WSD-discovered queues put the device URL in Location, which is useless to
    /// someone trying to find a printer. Treat that as no location.
    ///
    /// A meaningful value has to be set per queue on the server (printer
    /// properties, Location field) - e.g. "2F - Finance". The devices themselves
    /// already report exactly that over IPP as printer-location, so it can be
    /// copied from there rather than invented.
    /// </summary>
    private static string? CleanLocation(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        var trimmed = location.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("://"))
            return null;
        return trimmed;
    }

    // PRINTER_STATUS_* flags, as carried by Win32_Printer.PrinterState.
    //
    // Measured on Windows 11: a paused queue reports PrinterStatus=1 and
    // PrinterState=1; an offline one reports PrinterStatus=1 and PrinterState=128.
    // PrinterStatus is "Other" for both, so only PrinterState can tell them apart.
    private const int PrinterStatusPaused        = 0x00000001;
    private const int PrinterStatusError         = 0x00000002;
    private const int PrinterStatusPaperJam      = 0x00000008;
    private const int PrinterStatusPaperOut      = 0x00000010;
    private const int PrinterStatusPaperProblem  = 0x00000040;
    private const int PrinterStatusOffline       = 0x00000080;
    private const int PrinterStatusBusy          = 0x00000200;
    private const int PrinterStatusPrinting      = 0x00000400;
    private const int PrinterStatusOutputBinFull = 0x00000800;
    private const int PrinterStatusNotAvailable  = 0x00001000;
    private const int PrinterStatusWarmingUp     = 0x00010000;
    private const int PrinterStatusTonerLow      = 0x00020000;
    private const int PrinterStatusNoToner       = 0x00040000;
    private const int PrinterStatusUserAction    = 0x00100000;
    private const int PrinterStatusDoorOpen      = 0x00400000;

    /// <summary>
    /// Most-blocking condition first: someone standing at the device wants to know
    /// the reason it will not print, not a list of flags.
    /// </summary>
    private static string DescribeState(int state, bool workOffline)
    {
        if (workOffline || (state & PrinterStatusOffline) != 0) return "Offline";
        if ((state & PrinterStatusNotAvailable) != 0) return "Not available";
        if ((state & PrinterStatusPaused) != 0) return "Paused";
        if ((state & PrinterStatusDoorOpen) != 0) return "Door open";
        if ((state & PrinterStatusPaperJam) != 0) return "Paper jam";
        if ((state & PrinterStatusPaperOut) != 0) return "Out of paper";
        if ((state & PrinterStatusPaperProblem) != 0) return "Paper problem";
        if ((state & PrinterStatusNoToner) != 0) return "Out of toner";
        if ((state & PrinterStatusOutputBinFull) != 0) return "Output tray full";
        if ((state & PrinterStatusUserAction) != 0) return "Needs attention";
        if ((state & PrinterStatusError) != 0) return "Error";
        if ((state & PrinterStatusPrinting) != 0) return "Printing";
        if ((state & PrinterStatusWarmingUp) != 0) return "Warming up";
        if ((state & PrinterStatusBusy) != 0) return "Busy";
        // Toner low is worth surfacing but does not stop a job.
        if ((state & PrinterStatusTonerLow) != 0) return "Ready (toner low)";
        if (state == 0) return "Ready";
        return $"Ready (0x{state:X})";
    }
}
