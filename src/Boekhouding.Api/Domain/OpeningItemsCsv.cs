namespace Boekhouding.Api.Domain;

public enum OpeningItemKind { Customer, Supplier }

/// <summary>One row of an open-items file. DueDate is null when the column was left empty (the import derives it).</summary>
public sealed record OpeningCsvRow(int RowNo, OpeningItemKind Kind, string PartyName, string Number, DateOnly InvoiceDate, DateOnly? DueDate, decimal Amount);
public sealed record OpeningCsvResult(IReadOnlyList<OpeningCsvRow> Rows, IReadOnlyList<RowError> Errors, string Sha256);

/// <summary>
/// Open-items template v1 ("openstaande-posten-csv-v1"), documented in docs/OPENING-ITEMS-CSV-FORMAT.md:
/// UTF-8 (BOM allowed), ';' delimiter, '"' quotes, header
/// Soort;Relatie;Factuurnummer;Factuurdatum;Vervaldatum;Openstaand bedrag.
/// Soort is debiteur (unpaid sales invoice) or crediteur (unpaid purchase bill). Dates dd-mm-jjjj; Vervaldatum may be empty.
/// The amount is what is still open, including VAT, with a decimal comma, and must be positive.
/// Only the file's syntax is checked here; parties, duplicates and dates against the opening date are checked by the import.
/// </summary>
public static class OpeningItemsCsv
{
    public const string ParserVersion = "openstaande-posten-csv-v1";
    public static readonly string[] Header = ["Soort", "Relatie", "Factuurnummer", "Factuurdatum", "Vervaldatum", "Openstaand bedrag"];
    public const int MaxRows = 5000;

    /// <summary>Same comparison everywhere: trimmed, inner whitespace collapsed, case-insensitive.</summary>
    public static string NormaliseName(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    static OpeningItemKind ParseKind(string s) => s.Trim().ToLowerInvariant() switch
    {
        "debiteur" or "verkoop" or "klant" => OpeningItemKind.Customer,
        "crediteur" or "inkoop" or "leverancier" => OpeningItemKind.Supplier,
        _ => throw new FormatException($"Onbekende soort \"{s}\" (gebruik debiteur of crediteur)"),
    };

    public static OpeningCsvResult Parse(string content)
    {
        var sha = BankCsv.Sha256Hex(content);
        var text = content.TrimStart('\uFEFF');
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var errors = new List<RowError>();
        var rows = new List<OpeningCsvRow>();
        var first = lines.FindIndex(l => l.Trim() != "");
        if (first < 0) return new(rows, [new(0, "Het bestand is leeg.")], sha);
        List<string> header;
        try { header = BankCsv.SplitLine(lines[first]); }
        catch (FormatException) { header = []; }
        if (!header.Select(h => h.ToLowerInvariant()).SequenceEqual(Header.Select(h => h.ToLowerInvariant())))
            return new(rows, [new(first + 1, $"Onverwachte kolomkoppen. Verwacht: {string.Join(';', Header)}")], sha);
        if (lines.Skip(first + 1).Count(l => l.Trim() != "") > MaxRows) return new(rows, [new(0, $"Maximaal {MaxRows} regels per bestand.")], sha);
        for (var i = first + 1; i < lines.Count; i++)
        {
            if (lines[i].Trim() == "" || lines[i].Trim(';', ' ') == "") continue; // blank lines and Excel's empty ";;;;;" rows
            var rowNo = i + 1; // the line number the user sees in a text editor or Excel
            try
            {
                var c = BankCsv.SplitLine(lines[i]);
                if (c.Count != Header.Length) throw new FormatException($"Verwacht {Header.Length} kolommen, gevonden {c.Count}");
                var kind = ParseKind(c[0]);
                if (c[1].Length is 0 or > 200) throw new FormatException("Relatie is verplicht (max. 200 tekens)");
                if (c[2].Length is 0 or > 50) throw new FormatException("Factuurnummer is verplicht (max. 50 tekens)");
                var invoiceDate = BankCsv.ParseDutchDate(c[3]);
                DateOnly? due = c[4] == "" ? null : BankCsv.ParseDutchDate(c[4]);
                if (due < invoiceDate) throw new FormatException("De vervaldatum ligt vóór de factuurdatum");
                var amount = Money.ParseDutch(c[5]);
                if (amount <= 0) throw new FormatException("Het openstaande bedrag moet groter dan 0 zijn");
                rows.Add(new OpeningCsvRow(rowNo, kind, string.Join(' ', c[1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), c[2], invoiceDate, due, amount));
            }
            catch (Exception e) when (e is FormatException or MoneyException)
            {
                errors.Add(new RowError(rowNo, e.Message));
            }
        }
        if (rows.Count == 0 && errors.Count == 0) errors.Add(new RowError(0, "Het bestand bevat geen openstaande posten."));
        return new(rows, errors, sha);
    }
}
