using System.Text.Json;
using PrintToAny.Server.Data;

namespace PrintToAny.Server.Services;

public sealed class ReleaseService(ILogger<ReleaseService> log)
{
    /// <summary>
    /// Sends a held job to a physical queue on this server. The Windows spooler
    /// then renders it through that printer's own driver and ships the result over
    /// TCP - which is why a host-based printer that speaks neither PostScript nor
    /// PDF works with no rasteriser anywhere in this system.
    /// </summary>
    public void Release(PrintJobRecord job, byte[] content, string targetPrinter)
    {
        var datatype = ResolveDatatype(job.Datatype, content);

        PtaSpool.PageSetup? setup = null;
        if (!string.IsNullOrEmpty(job.PageSetupJson))
        {
            try
            {
                setup = JsonSerializer.Deserialize<PageSetupDto>(job.PageSetupJson)?.ToPageSetup();
            }
            catch (JsonException ex)
            {
                // Better to print with the target's defaults than not at all, but
                // the user may get portrait Letter, so this must be visible.
                log.LogError(ex, "Job {JobId}: page setup could not be read; releasing with the target queue's defaults.", job.Id);
            }
        }

        if (setup is null)
        {
            log.LogWarning("Job {JobId}: no page setup available. Orientation and paper size will come from '{Printer}' defaults.",
                job.Id, targetPrinter);
        }

        log.LogInformation("Releasing job {JobId} ({Bytes:N0} bytes) for {Submitter} to '{Printer}' as datatype '{Datatype}'{Setup}",
            job.Id, content.Length, job.Submitter, targetPrinter, datatype,
            setup is null ? "" : $" with {new PageSetupDto { Orientation = setup.Orientation, PaperSize = setup.PaperSize, Duplex = setup.Duplex, Color = setup.Color, Copies = setup.Copies, FormName = setup.FormName }.Describe()}");

        PtaSpool.SendBytes(targetPrinter, content, job.Document, datatype, setup);
    }

    /// <summary>
    /// Decides the datatype to re-inject under. This is the crux of the whole
    /// design and the easiest thing to get wrong.
    ///
    /// The capture queue reports datatype "RAW" even though it spooled an XPS
    /// package. RAW means "pass these bytes to the device untouched", so releasing
    /// an XPS payload as RAW sends zip binary to the printer and produces garbage.
    /// XPS has to go back as "XPS2GDI", which makes the spooler convert it to GDI
    /// for whichever driver the user picked.
    ///
    /// EMF payloads keep their own "NT EMF 1.00x" datatype. Anything already
    /// committed to a specific PDL is passed through as captured.
    /// </summary>
    public static string ResolveDatatype(string capturedDatatype, byte[] content)
    {
        if (capturedDatatype.Contains("EMF", StringComparison.OrdinalIgnoreCase))
            return capturedDatatype;

        if (LooksLikeXps(content))
            return "XPS2GDI";

        return string.IsNullOrWhiteSpace(capturedDatatype) ? "RAW" : capturedDatatype;
    }

    /// <summary>An XPS spool payload is an OPC package, i.e. a zip: "PK\x03\x04".</summary>
    private static bool LooksLikeXps(byte[] content) =>
        content.Length >= 4 &&
        content[0] == 0x50 && content[1] == 0x4B && content[2] == 0x03 && content[3] == 0x04;
}
