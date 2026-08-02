using Microsoft.EntityFrameworkCore;

namespace PrintToAny.Server.Data;

public sealed class PrintJobRecord
{
    public int Id { get; set; }

    /// <summary>
    /// The spooler's own pUserName for the submitting job, e.g. "asmith" - bare
    /// sAMAccountName with no domain prefix. Matched against the caller's
    /// on-premises account claim to decide who may see this job.
    /// </summary>
    public string Submitter { get; set; } = "";

    public string Document { get; set; } = "";

    /// <summary>Client machine the job came from. Audit only.</summary>
    public string? MachineName { get; set; }

    /// <summary>Datatype as captured. Usually "RAW" even for an XPS payload.</summary>
    public string Datatype { get; set; } = "RAW";

    public string? SourceDriver { get; set; }

    /// <summary>
    /// Portable DEVMODE fields as JSON. Without these, release renders against
    /// the target queue's defaults and a landscape A4 job prints portrait Letter.
    /// </summary>
    public string? PageSetupJson { get; set; }

    public int Pages { get; set; }
    public long Bytes { get; set; }

    // DateTime, not DateTimeOffset: the SQLite provider cannot translate
    // DateTimeOffset in ORDER BY or comparisons. Always UTC by convention - the
    // Kind is Unspecified when read back, so anything serialising these must
    // stamp Utc explicitly or clients will read them as local time.
    public DateTime CapturedUtc { get; set; }
    public DateTime? ReleasedUtc { get; set; }
    public string? ReleasedToPrinter { get; set; }

    /// <summary>File holding the spool bytes. Deleted on release or TTL purge.</summary>
    public string ContentPath { get; set; } = "";

    public bool IsReleased => ReleasedUtc.HasValue;
}

/// <summary>
/// Maps the short code on a printer's QR sticker to a Windows queue.
///
/// The code is an identifier, not a secret - the sticker is physically stuck to a
/// printer where anyone can photograph it. It grants nothing on its own: the
/// scanner still has to sign in with Entra, and still only ever sees their own
/// jobs. It is random rather than sequential only so the whole estate cannot be
/// enumerated from one sticker.
/// </summary>
public sealed class PrinterTag
{
    public int Id { get; set; }

    /// <summary>Short code embedded in the QR URL, e.g. /p/K7MPQ2.</summary>
    public string Code { get; set; } = "";

    /// <summary>Windows queue name on the server. Passed to the spooler.</summary>
    public string PrinterName { get; set; } = "";

    /// <summary>
    /// What the user sees after scanning, e.g. "2F - Finance, by the kitchen".
    /// Independent of the queue name, and the reason this works where the
    /// Location field is unset on much of the fleet.
    /// </summary>
    public string? Label { get; set; }

    public DateTime CreatedUtc { get; set; }
}

public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<PrintJobRecord> Jobs => Set<PrintJobRecord>();
    public DbSet<PrinterTag> PrinterTags => Set<PrinterTag>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var job = b.Entity<PrintJobRecord>();
        job.HasKey(x => x.Id);

        // Every list query filters on submitter, and the purge filters on capture
        // time - both worth an index even at this scale.
        job.HasIndex(x => x.Submitter);
        job.HasIndex(x => x.CapturedUtc);

        job.Property(x => x.Submitter).IsRequired().HasMaxLength(256);
        job.Property(x => x.Document).IsRequired().HasMaxLength(512);
        job.Property(x => x.Datatype).IsRequired().HasMaxLength(64);
        job.Property(x => x.ContentPath).IsRequired().HasMaxLength(1024);

        var tag = b.Entity<PrinterTag>();
        tag.HasKey(x => x.Id);
        tag.HasIndex(x => x.Code).IsUnique();
        tag.HasIndex(x => x.PrinterName).IsUnique();
        tag.Property(x => x.Code).IsRequired().HasMaxLength(32);
        tag.Property(x => x.PrinterName).IsRequired().HasMaxLength(256);
        tag.Property(x => x.Label).HasMaxLength(256);
    }
}
