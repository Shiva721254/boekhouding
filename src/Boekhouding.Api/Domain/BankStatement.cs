using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Boekhouding.Api.Domain;

/// <summary>A parsed bank file: the rows, the parser that read it, and the account the bank says it belongs to (null for CSV).</summary>
public sealed record StatementParse(ParseResult Result, string ParserVersion, string? AccountIban);

/// <summary>
/// Entry point for every supported bank file format. The format is detected from the content, never from the file name,
/// and stored on the import (parser_version) so the commit step reads the file with the same parser as the preview.
/// Formats: our own CSV template (BankCsv), ISO 20022 camt.053 (Camt053) and SWIFT MT940 (Mt940). See docs/BANK-CSV-FORMAT.md.
/// </summary>
public static class BankStatement
{
    public static string Detect(string content)
    {
        var t = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (t.StartsWith('<')) return Camt053.ParserVersion;
        if (Regex.IsMatch(t, @"(^|\n):20:") && Regex.IsMatch(t, @"\n:(60F|60M):")) return Mt940.ParserVersion;
        return BankCsv.ParserVersion;
    }

    public static StatementParse Parse(string content) => Parse(content, Detect(content));

    public static StatementParse Parse(string content, string parserVersion) => parserVersion switch
    {
        BankCsv.ParserVersion => new(BankCsv.Parse(content), parserVersion, null),
        Camt053.ParserVersion => Camt053.Parse(content),
        Mt940.ParserVersion => Mt940.Parse(content),
        _ => throw new InvalidOperationException($"Unknown parser {parserVersion}"),
    };

    /// <summary>"NL91 abna 0417164300" → "NL91ABNA0417164300".</summary>
    public static string NormalizeIban(string? s) => Regex.Replace(s ?? "", @"\s", "").ToUpperInvariant();

    public static bool LooksLikeIban(string s) => Regex.IsMatch(s, @"^[A-Z]{2}\d{2}[A-Z0-9]{8,30}$");

    internal static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>
/// ISO 20022 camt.053 (BankToCustomerStatement), versions .001.02 up to .001.13: namespaces are ignored and
/// both the old (Sts = "BOOK") and new (Sts/Cd = "BOOK") status forms are read. One row per booked entry (Ntry);
/// pending and information-only entries are skipped. A batch entry with several transactions stays one row,
/// because that is the amount the bank booked. Opening (OPBD/PRCD) + entries must equal closing (CLBD).
/// </summary>
public static class Camt053
{
    public const string ParserVersion = "camt053-v1";

    static IEnumerable<XElement> Kids(XElement? e, string name) => e?.Elements().Where(x => x.Name.LocalName == name) ?? [];
    static XElement? Kid(XElement? e, string name) => Kids(e, name).FirstOrDefault();
    static XElement? At(XElement? e, params string[] path) { foreach (var p in path) e = Kid(e, p); return e; }
    static string Txt(XElement? e) => e?.Value.Trim() ?? "";

    static decimal Signed(XElement holder)
    {
        var amt = Kid(holder, "Amt") ?? throw new FormatException("Bedrag (Amt) ontbreekt");
        var ccy = (string?)amt.Attribute("Ccy") ?? "";
        if (ccy != "EUR") throw new FormatException($"Alleen euro's worden ondersteund (gevonden: {ccy})");
        var v = decimal.Parse(amt.Value.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        if (decimal.Round(v, 2) != v) throw new FormatException($"Te veel decimalen: {amt.Value.Trim()}");
        return Txt(Kid(holder, "CdtDbtInd")) switch
        {
            "CRDT" => v,
            "DBIT" => -v,
            var x => throw new FormatException($"Onbekende CdtDbtInd \"{x}\""),
        };
    }

    static DateOnly Date(XElement? holder, string what)
    {
        var s = Txt(Kid(holder, "Dt"));
        if (s == "") s = Txt(Kid(holder, "DtTm"));
        if (s.Length < 10 || !DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new FormatException($"{what} ontbreekt of is ongeldig");
        return d;
    }

    static string Status(XElement ntry)
    {
        var sts = Kid(ntry, "Sts");
        return Kid(sts, "Cd") is { } cd ? Txt(cd) : Txt(sts);
    }

    /// <summary>Party name: Nm directly (v02–v04) or under Pty (v08+).</summary>
    static string PartyName(XElement? party) => Txt(Kid(party, "Nm")) is { Length: > 0 } n ? n : Txt(At(party, "Pty", "Nm"));

    public static StatementParse Parse(string content)
    {
        var sha = BankCsv.Sha256Hex(content);
        var rows = new List<ParsedRow>();
        var errors = new List<RowError>();
        XDocument doc;
        try
        {
            // No DTDs and no external resources: a bank file is data, never a reason to fetch something.
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(content.TrimStart('\uFEFF')), settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException e)
        {
            return new(new(rows, [new(0, $"Geen geldig XML-bestand: {e.Message}")], sha), ParserVersion, null);
        }
        var root = doc.Root!;
        var stmts = Kids(Kid(root, "BkToCstmrStmt"), "Stmt").ToList();
        if (stmts.Count == 0)
            return new(new(rows, [new(0, "Dit is geen camt.053-afschrift (BkToCstmrStmt/Stmt ontbreekt).")], sha), ParserVersion, null);
        string? iban = null;
        var entryNo = 0;
        foreach (var stmt in stmts)
        {
            var acct = Kid(stmt, "Acct");
            var stmtIban = BankStatement.NormalizeIban(Txt(At(acct, "Id", "IBAN")));
            if (iban is not null && stmtIban != iban) return new(new([], [new(0, "Het bestand bevat afschriften van meer dan één rekening.")], sha), ParserVersion, null);
            iban = stmtIban;
            if (Txt(Kid(acct, "Ccy")) is { Length: > 0 } ccy && ccy != "EUR")
                return new(new([], [new(0, $"Alleen euro-rekeningen worden ondersteund (gevonden: {ccy}).")], sha), ParserVersion, iban);

            decimal? opening = null, closing = null;
            foreach (var bal in Kids(stmt, "Bal"))
            {
                var code = Txt(At(bal, "Tp", "CdOrPrtry", "Cd"));
                try
                {
                    if (code is "OPBD" or "PRCD") opening ??= Signed(bal);
                    else if (code == "CLBD") closing = Signed(bal);
                }
                catch (FormatException e) { errors.Add(new(0, $"Saldo {code}: {e.Message}")); }
            }

            decimal sum = 0;
            foreach (var ntry in Kids(stmt, "Ntry"))
            {
                entryNo++;
                if (Status(ntry) != "BOOK") continue;
                try
                {
                    var amount = Signed(ntry);
                    if (amount == 0) throw new FormatException("Bedrag mag niet 0 zijn");
                    sum += amount;
                    var date = Date(Kid(ntry, "BookgDt"), "Boekdatum (BookgDt)");
                    var txs = Kids(Kid(ntry, "NtryDtls"), "TxDtls").ToList();
                    var tx = txs.Count == 1 ? txs[0] : null;
                    var incoming = amount > 0;
                    var parties = Kid(tx, "RltdPties");
                    var name = PartyName(Kid(parties, incoming ? "Dbtr" : "Cdtr"));
                    var cpIban = Txt(At(parties, incoming ? "DbtrAcct" : "CdtrAcct", "Id", "IBAN"));
                    var rmt = Kid(tx, "RmtInf");
                    var description = string.Join(' ', Kids(rmt, "Ustrd").Select(Txt).Where(s => s != ""));
                    if (description == "") description = Txt(At(rmt, "Strd", "CdtrRefInf", "Ref"));
                    if (description == "") description = Txt(Kid(tx, "AddtlTxInf"));
                    if (description == "") description = Txt(Kid(ntry, "AddtlNtryInf"));
                    if (txs.Count > 1) description = $"Verzamelboeking ({txs.Count} posten) {description}".Trim();
                    var reference = Txt(Kid(ntry, "AcctSvcrRef"));
                    if (reference == "") reference = Txt(At(tx, "Refs", "AcctSvcrRef"));
                    if (reference == "" && Txt(At(tx, "Refs", "EndToEndId")) is { Length: > 0 } e2e && e2e != "NOTPROVIDED") reference = e2e;
                    rows.Add(new ParsedRow(entryNo, date, amount, BankStatement.NormalizeIban(cpIban), BankStatement.Clip(name, 200),
                        BankStatement.Clip(description, 500), BankStatement.Clip(reference, 100)));
                }
                catch (Exception e) when (e is FormatException or OverflowException)
                {
                    errors.Add(new RowError(entryNo, e.Message));
                }
            }
            if (errors.Count == 0 && opening is { } o && closing is { } c && o + sum != c)
                errors.Add(new(0, $"Saldo klopt niet: begin {Money.Euro(o)} + boekingen {Money.Euro(sum)} ≠ eind {Money.Euro(c)}. Is het bestand compleet?"));
        }
        if (rows.Count > BankCsv.MaxRows) return new(new([], [new(0, $"Maximaal {BankCsv.MaxRows} boekingen per bestand.")], sha), ParserVersion, iban);
        if (rows.Count == 0 && errors.Count == 0) errors.Add(new(0, "Het afschrift bevat geen geboekte transacties."));
        return new(new(rows, errors, sha), ParserVersion, iban == "" ? null : iban);
    }
}

/// <summary>
/// SWIFT MT940 customer statement, as exported by Dutch banks (ING, Rabobank, ABN AMRO). Reads :20: (new statement),
/// :25: (account), :60F:/:60M: (opening), :61: (statement line), :86: (details) and :62F:/:62M: (closing).
/// Lines before the first :20:, SWIFT block wrappers ({1:...}) and "-" separators are ignored.
/// The :86: field is read in the structured form with codewords (/EREF/, /CNTP/, /REMI/, also ABN AMRO's /IBAN/ /NAME/);
/// anything else is kept as free text in the description. Opening + lines must equal closing for every statement.
/// </summary>
public static partial class Mt940
{
    public const string ParserVersion = "mt940-v1";

    [GeneratedRegex(@"^(\d{6})(\d{4})?(RC|RD|C|D)([A-Z])?(\d{1,12},\d{0,2})([NFS][A-Z0-9]{3})(.*)$")] private static partial Regex LineRe();
    [GeneratedRegex(@"^(C|D)(\d{6})([A-Z]{3})(\d{1,12},\d{0,2})$")] private static partial Regex BalanceRe();
    [GeneratedRegex(@"^:(\d{2}[A-Z]?):(.*)$")] private static partial Regex TagRe();
    [GeneratedRegex(@"/(RTRN|CREF|EREF|PREF|IREF|MARF|CSID|CNTP|REMI|PURP|ULTC|ULTD|EXCH|CHGS|TRTP|IBAN|BIC|NAME|ADDR|ORDP|BENM)/")] private static partial Regex CodewordRe();
    [GeneratedRegex(@"[A-Z]{2}\d{2}[A-Z0-9]{8,30}")] private static partial Regex IbanRe();

    sealed record Field(string Tag, string Value, int LineNo);

    static decimal Amount(string s)
    {
        var parts = s.Split(',');
        var frac = parts[1].PadRight(2, '0');
        return decimal.Parse($"{parts[0]}.{frac}", CultureInfo.InvariantCulture);
    }

    static DateOnly YyMmDd(string s)
    {
        if (!DateOnly.TryParseExact(s, "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new FormatException($"Ongeldige datum \"{s}\"");
        return d;
    }

    /// <summary>Balance field (:60F:, :62F:, ...): C/D, YYMMDD, currency, amount.</summary>
    static decimal Balance(string value)
    {
        var m = BalanceRe().Match(value.Trim());
        if (!m.Success) throw new FormatException($"Ongeldig saldoveld \"{value}\"");
        if (m.Groups[3].Value != "EUR") throw new FormatException($"Alleen euro's worden ondersteund (gevonden: {m.Groups[3].Value})");
        var v = Amount(m.Groups[4].Value);
        return m.Groups[1].Value == "D" ? -v : v;
    }

    /// <summary>The structured :86: as codeword → value. Empty when the field is free text.</summary>
    public static Dictionary<string, string> Codewords(string info)
    {
        var map = new Dictionary<string, string>();
        var ms = CodewordRe().Matches(info);
        if (ms.Count == 0 || ms[0].Index != 0) return map;
        for (var i = 0; i < ms.Count; i++)
        {
            var start = ms[i].Index + ms[i].Length;
            var end = i + 1 < ms.Count ? ms[i + 1].Index : info.Length;
            if (end < start) continue;
            map.TryAdd(ms[i].Groups[1].Value, info[start..end].TrimEnd('/').Trim());
        }
        return map;
    }

    static (string Name, string Iban, string Description, string? Reference) Details(string info)
    {
        var cw = Codewords(info);
        if (cw.Count == 0) return ("", "", info.Trim(), null);
        string name = "", iban = "";
        if (cw.TryGetValue("CNTP", out var cntp))
        {
            // account / BIC / name / city
            var p = cntp.Split('/');
            iban = p.ElementAtOrDefault(0) ?? "";
            name = p.ElementAtOrDefault(2) ?? "";
        }
        if (name == "" && cw.TryGetValue("NAME", out var n)) name = n;
        if (iban == "" && cw.TryGetValue("IBAN", out var ib)) iban = ib;
        var remi = cw.GetValueOrDefault("REMI", "");
        if (remi.StartsWith("USTD/")) remi = remi[5..].TrimStart('/');
        else if (remi.StartsWith("STRD/CUR/") || remi.StartsWith("STRD/ISO/")) remi = remi[9..];
        if (remi == "") remi = cw.GetValueOrDefault("TRTP", "");
        var eref = cw.GetValueOrDefault("EREF", "");
        return (name.Trim(), iban, remi.Trim(), eref is "" or "NOTPROVIDED" ? null : eref);
    }

    static List<Field> Fields(string content)
    {
        var fields = new List<Field>();
        var started = false;
        var lines = content.TrimStart('\uFEFF').Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var m = TagRe().Match(line);
            if (m.Success)
            {
                if (m.Groups[1].Value == "20") started = true;
                if (started) fields.Add(new Field(m.Groups[1].Value, m.Groups[2].Value, i + 1));
                continue;
            }
            if (!started || fields.Count == 0 || line.Trim() is "" or "-" or "-}" || line.StartsWith('{')) continue;
            // Continuation line. :86: is wrapped at 65 characters, so a structured :86: continues without a space.
            var last = fields[^1];
            var sep = last.Tag == "86" && last.Value.StartsWith('/') ? "" : last.Tag == "86" ? " " : "\n";
            fields[^1] = last with { Value = last.Value + sep + line };
        }
        return fields;
    }

    public static StatementParse Parse(string content)
    {
        var sha = BankCsv.Sha256Hex(content);
        var rows = new List<ParsedRow>();
        var errors = new List<RowError>();
        var fields = Fields(content);
        if (fields.Count == 0) return new(new(rows, [new(0, "Dit is geen MT940-afschrift (:20: ontbreekt).")], sha), ParserVersion, null);

        string? iban = null;
        decimal? opening = null;
        decimal sum = 0;
        var stmtErrors = 0;
        for (var i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            try
            {
                switch (f.Tag)
                {
                    case "20":
                        opening = null; sum = 0; stmtErrors = errors.Count;
                        break;
                    case "25":
                        var acc = IbanRe().Match(BankStatement.NormalizeIban(f.Value));
                        var found = acc.Success ? acc.Value : BankStatement.NormalizeIban(f.Value);
                        // ABN AMRO and others may append the currency: NL..1234EUR.
                        if (acc.Success && found.EndsWith("EUR") && found.Length > 18) found = found[..^3];
                        if (iban is not null && found != iban) return new(new([], [new(f.LineNo, "Het bestand bevat afschriften van meer dan één rekening.")], sha), ParserVersion, null);
                        iban = found;
                        break;
                    case "60F" or "60M":
                        opening = Balance(f.Value);
                        break;
                    case "61":
                        var firstLine = f.Value.Split('\n')[0];
                        var m = LineRe().Match(firstLine);
                        if (!m.Success) throw new FormatException($"Ongeldige transactieregel \":61:{firstLine}\"");
                        var valueDate = YyMmDd(m.Groups[1].Value);
                        var date = valueDate;
                        if (m.Groups[2].Success)
                        {
                            // Entry date MMDD: the year comes from the value date, corrected around new year.
                            var mm = int.Parse(m.Groups[2].Value[..2]); var dd = int.Parse(m.Groups[2].Value[2..]);
                            var year = valueDate.Year + (mm == 12 && valueDate.Month == 1 ? -1 : mm == 1 && valueDate.Month == 12 ? 1 : 0);
                            if (!DateOnly.TryParseExact($"{year:D4}{mm:D2}{dd:D2}", "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                                throw new FormatException($"Ongeldige boekdatum \"{m.Groups[2].Value}\"");
                        }
                        // RC = reversal of a credit (money goes out), RD = reversal of a debit (money comes in).
                        var credit = m.Groups[3].Value is "C" or "RD";
                        var amount = Amount(m.Groups[5].Value) * (credit ? 1 : -1);
                        if (amount == 0) throw new FormatException("Bedrag mag niet 0 zijn");
                        sum += amount;
                        var refs = m.Groups[7].Value;
                        var bankRef = refs.Contains("//") ? refs[(refs.IndexOf("//", StringComparison.Ordinal) + 2)..].Trim() : "";
                        var ownRef = (refs.Contains("//") ? refs[..refs.IndexOf("//", StringComparison.Ordinal)] : refs).Trim();
                        var info = i + 1 < fields.Count && fields[i + 1].Tag == "86" ? fields[i + 1].Value : "";
                        var (name, cpIban, description, eref) = Details(info);
                        var reference = bankRef != "" ? bankRef : eref ?? (ownRef is "" or "NONREF" ? "" : ownRef);
                        rows.Add(new ParsedRow(f.LineNo, date, amount, BankStatement.NormalizeIban(cpIban), BankStatement.Clip(name, 200),
                            BankStatement.Clip(description, 500), BankStatement.Clip(reference, 100)));
                        break;
                    case "62F" or "62M":
                        var closing = Balance(f.Value);
                        if (errors.Count == stmtErrors && opening is { } o && o + sum != closing)
                            errors.Add(new(f.LineNo, $"Saldo klopt niet: begin {Money.Euro(o)} + boekingen {Money.Euro(sum)} ≠ eind {Money.Euro(closing)}. Is het bestand compleet?"));
                        break;
                }
            }
            catch (Exception e) when (e is FormatException or OverflowException)
            {
                errors.Add(new RowError(f.LineNo, e.Message));
            }
        }
        if (rows.Count > BankCsv.MaxRows) return new(new([], [new(0, $"Maximaal {BankCsv.MaxRows} boekingen per bestand.")], sha), ParserVersion, iban);
        if (rows.Count == 0 && errors.Count == 0) errors.Add(new(0, "Het afschrift bevat geen transacties."));
        return new(new(rows, errors, sha), ParserVersion, iban);
    }
}
