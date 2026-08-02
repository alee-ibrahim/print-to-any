using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using PrintToAny.Server.Data;

namespace PrintToAny.Server.Services;

/// <summary>
/// Issues and resolves the short codes behind the QR stickers.
///
/// Codes exist so a sticker survives a queue being renamed, and so the URL stays
/// short - a shorter payload means a lower-density QR, which matters when someone
/// is scanning a sticker at an angle in bad corridor lighting.
/// </summary>
public sealed class PrinterTagService(AppDb db, PrinterCatalog catalog, ILogger<PrinterTagService> log)
{
    // Crockford-ish alphabet: no 0/O/1/I/L/U. Codes get read aloud and typed by
    // hand when a camera will not cooperate, and those characters get confused.
    private const string Alphabet = "23456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int CodeLength = 6;

    /// <summary>
    /// Gives every currently installed printer a code, without disturbing codes
    /// already issued - a re-run must not invalidate stickers already on walls.
    /// </summary>
    public async Task<int> EnsureTagsAsync(CancellationToken ct = default)
    {
        var printers = catalog.List();
        if (printers.Count == 0) return 0;

        var existing = await db.PrinterTags
            .Select(t => t.PrinterName)
            .ToListAsync(ct);
        var known = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);

        var added = 0;
        foreach (var printer in printers)
        {
            if (known.Contains(printer.Name)) continue;

            db.PrinterTags.Add(new PrinterTag
            {
                Code = await GenerateUniqueCodeAsync(ct),
                PrinterName = printer.Name,
                Label = printer.Location is null ? printer.Name : $"{printer.Location} - {printer.Name}",
                CreatedUtc = DateTime.UtcNow
            });
            added++;
        }

        if (added > 0)
        {
            await db.SaveChangesAsync(ct);
            log.LogInformation("Issued QR codes for {Count} new printer(s).", added);
        }
        return added;
    }

    public Task<PrinterTag?> FindByCodeAsync(string code, CancellationToken ct = default)
    {
        var normalised = Normalise(code);
        return db.PrinterTags.FirstOrDefaultAsync(t => t.Code == normalised, ct);
    }

    public Task<List<PrinterTag>> ListAsync(CancellationToken ct = default) =>
        db.PrinterTags.OrderBy(t => t.Label).ThenBy(t => t.PrinterName).ToListAsync(ct);

    /// <summary>
    /// Codes get typed by hand when a camera will not cooperate, so accept lower
    /// case and ignore separators people add ("k7m-pq2").
    ///
    /// No character substitution: the alphabet already excludes every ambiguous
    /// character (0/O, 1/I/L, U), so an ambiguous character in the input is simply
    /// not part of any real code and guessing at it would resolve to the wrong
    /// printer.
    /// </summary>
    public static string Normalise(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";

        var result = new char[code.Length];
        var n = 0;
        foreach (var c in code.Trim().ToUpperInvariant())
            if (char.IsLetterOrDigit(c)) result[n++] = c;

        return new string(result, 0, n);
    }

    /// <summary>A fresh unique code, for reissuing a damaged or compromised sticker.</summary>
    public Task<string> NewCodeAsync(CancellationToken ct = default) => GenerateUniqueCodeAsync(ct);

    private async Task<string> GenerateUniqueCodeAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var code = RandomCode();
            if (!await db.PrinterTags.AnyAsync(t => t.Code == code, ct)) return code;
        }
        throw new InvalidOperationException("Could not generate a unique printer code after 20 attempts.");
    }

    private static string RandomCode()
    {
        var buffer = RandomNumberGenerator.GetBytes(CodeLength);
        var chars = new char[CodeLength];
        for (var i = 0; i < CodeLength; i++)
            chars[i] = Alphabet[buffer[i] % Alphabet.Length];
        return new string(chars);
    }
}
