using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Boekhouding.Api.Domain;

public sealed record ParsedRow(int RowNo, DateOnly BookingDate, decimal Amount, string CounterpartyIban, string CounterpartyName, string Description, string BankReference);
public sealed record RowError(int RowNo, string Message);
public sealed record ParseResult(IReadOnlyList<ParsedRow> Rows, IReadOnlyList<RowError> Errors, string Sha256);

/// <summary>
/// Bank CSV template v1 ("boekhouding-csv-v1"), documented in docs/BANK-CSV-FORMAT.md:
/// UTF-8 (BOM allowed), ';' delimiter, '"' quotes, header
/// Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie. Datum dd-mm-jjjj,
/// Bedrag with decimal comma, negative for debits. EUR only.
/// </summary>
public static class BankCsv
{
    public const string ParserVersion = "boekhouding-csv-v1";
    public static readonly string[] Header = ["Datum", "Bedrag", "Tegenrekening", "Naam tegenpartij", "Omschrijving", "Referentie"];
    public const int MaxRows = 5000;

    public static List<string> SplitLine(string line, char delimiter = ';')
    {
        var outp = new List<string>();
        var cur = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cur.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == delimiter) { outp.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(ch);
        }
        if (quoted) throw new FormatException("Niet afgesloten aanhalingsteken");
        outp.Add(cur.ToString());
        return outp.Select(s => s.Trim()).ToList();
    }

    public static DateOnly ParseDutchDate(string s)
    {
        if (!DateOnly.TryParseExact(s.Trim(), "dd-MM-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new FormatException($"Ongeldige datum \"{s}\" (verwacht dd-mm-jjjj)");
        return d;
    }

    public static string Sha256Hex(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public static ParseResult Parse(string content)
    {
        var sha = Sha256Hex(content);
        var text = content.TrimStart('﻿');
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim() != "").ToList();
        var errors = new List<RowError>();
        var rows = new List<ParsedRow>();
        if (lines.Count == 0) return new(rows, [new(0, "Het bestand is leeg.")], sha);
        if (string.Join(';', SplitLine(lines[0])) != string.Join(';', Header))
            return new(rows, [new(1, $"Onverwachte kolomkoppen. Verwacht: {string.Join(';', Header)}")], sha);
        if (lines.Count - 1 > MaxRows) return new(rows, [new(0, $"Maximaal {MaxRows} regels per bestand.")], sha);
        for (var i = 1; i < lines.Count; i++)
        {
            var rowNo = i + 1;
            try
            {
                var c = SplitLine(lines[i]);
                if (c.Count != Header.Length) throw new FormatException($"Verwacht {Header.Length} kolommen, gevonden {c.Count}");
                var amount = Money.ParseDutch(c[1]);
                if (amount == 0) throw new FormatException("Bedrag mag niet 0 zijn");
                rows.Add(new ParsedRow(rowNo, ParseDutchDate(c[0]), amount, c[2].Replace(" ", "").ToUpperInvariant(), c[3], c[4], c[5]));
            }
            catch (Exception e) when (e is FormatException or MoneyException)
            {
                errors.Add(new RowError(rowNo, e.Message));
            }
        }
        return new(rows, errors, sha);
    }

    /// <summary>Content fingerprint for overlap detection between files.</summary>
    public static string Fingerprint(ParsedRow r) =>
        string.Join('|', r.BookingDate.ToString("yyyy-MM-dd"), Money.Str(r.Amount), r.CounterpartyIban, r.Description, r.BankReference);

    /// <summary>Fingerprint plus occurrence number: two genuine identical rows in one file stay distinct ("#1", "#2").</summary>
    public static List<string> OccurrenceKeys(IReadOnlyList<ParsedRow> rows)
    {
        var seen = new Dictionary<string, int>();
        return rows.Select(r =>
        {
            var f = Fingerprint(r);
            seen[f] = seen.GetValueOrDefault(f) + 1;
            return $"{f}#{seen[f]}";
        }).ToList();
    }
}
