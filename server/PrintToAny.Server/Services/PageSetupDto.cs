namespace PrintToAny.Server.Services;

/// <summary>
/// Portable DEVMODE fields, as sent by the agent and stored as JSON.
///
/// Only the Windows-defined public fields travel. A driver's private
/// dmDriverExtra tail is meaningless to any other driver, so it is never carried
/// - release stamps these values onto a DEVMODE the destination driver produced
/// for itself.
/// </summary>
public sealed class PageSetupDto
{
    public int Fields { get; set; }
    public short Orientation { get; set; }   // 1 = portrait, 2 = landscape
    public short PaperSize { get; set; }     // DMPAPER_*: 9 = A4, 8 = A3, 1 = Letter
    public short PaperLength { get; set; }   // tenths of a mm
    public short PaperWidth { get; set; }
    public short Scale { get; set; }
    public short Copies { get; set; }
    public short PrintQuality { get; set; }
    public short Color { get; set; }         // 1 = mono, 2 = colour
    public short Duplex { get; set; }        // 1 = simplex, 2 = long edge, 3 = short edge
    public short Collate { get; set; }
    public string? FormName { get; set; }

    public PtaSpool.PageSetup ToPageSetup() => new()
    {
        Fields = Fields,
        Orientation = Orientation,
        PaperSize = PaperSize,
        PaperLength = PaperLength,
        PaperWidth = PaperWidth,
        Scale = Scale,
        Copies = Copies,
        PrintQuality = PrintQuality,
        Color = Color,
        Duplex = Duplex,
        Collate = Collate,
        FormName = FormName ?? string.Empty
    };

    public string Describe()
    {
        var orientation = Orientation switch { 2 => "landscape", 1 => "portrait", _ => "?" };
        var duplex = Duplex switch { 2 => "duplex (long edge)", 3 => "duplex (short edge)", 1 => "single-sided", _ => "?" };
        var colour = Color switch { 2 => "colour", 1 => "mono", _ => "?" };
        var paper = string.IsNullOrEmpty(FormName) ? $"paper {PaperSize}" : FormName;
        return $"{paper} {orientation}, {duplex}, {colour}, {Copies} cop{(Copies == 1 ? "y" : "ies")}";
    }
}
