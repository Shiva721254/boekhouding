using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Boekhouding.Api.Domain;

/// <summary>An open item a bank line could pay: a sales invoice, a purchase bill or a refund owed to a customer.</summary>
/// <param name="Kind">invoice, bill or refund.</param>
/// <param name="Numbers">The numbers a payer may quote: the invoice number, the supplier's reference, credit note numbers.</param>
/// <param name="Open">What is still open, always positive (to receive, to pay or to refund).</param>
public sealed record MatchCandidate(string Kind, Guid Id, string Number, IReadOnlyList<string> Numbers, Guid PartyId, string PartyName, decimal Open, DateOnly Date);

/// <summary>The bank line seen from the matcher: the amount still to explain (positive), and the words the bank gave us.</summary>
public sealed record MatchLine(decimal Unallocated, string Text, string CounterpartyName, string CounterpartyIban);

public sealed record MatchPart(MatchCandidate Candidate, decimal Amount);

/// <summary>One proposal: one or more open items, the amount per item, and the evidence behind the score.</summary>
public sealed record MatchSuggestion(string Kind, IReadOnlyList<MatchPart> Parts, int Score, string Confidence, IReadOnlyList<string> Reasons)
{
    public decimal Total => Parts.Sum(p => p.Amount);
    public string Key => string.Join("+", Parts.Select(p => p.Candidate.Id));
}

/// <summary>
/// Scores open items against a bank line. Pure (no database), so every rule is unit tested.
/// The score only ranks proposals: nothing is ever booked without the user confirming.
/// <list type="bullet">
/// <item>Invoice number in the description or reference: +50. Separators are ignored (F2025117 = F-2025-117),
/// but the number must stand on its own (F-2025-11 does not match inside F-2025-117).</item>
/// <item>Amount equals what is open: +30. Lower (a partial payment): +10. Higher: +0, the rest stays in clearing.</item>
/// <item>The counterparty IBAN paid this customer or supplier before (a confirmed earlier match): +25.</item>
/// <item>The counterparty name equals the relation's name (+20) or shares a distinctive word of 5+ letters (+10), ignoring B.V., VOF etc.</item>
/// <item>Several invoices of one relation whose open amounts add up exactly to the bank amount: one combined proposal.</item>
/// </list>
/// Confidence: hoog from 70, middel from 30; anything lower is not shown. When two different proposals share the top score,
/// neither is "hoog": the user has to choose.
/// </summary>
public static class BankMatching
{
    public const int ReferenceScore = 50, ExactAmountScore = 30, PartialAmountScore = 10, IbanScore = 25, NameExactScore = 20, NamePartScore = 10;
    const int MaxCombinationItems = 12;
    /// <summary>Proposals scoring lower are not shown: an exact amount alone (30) is the weakest evidence worth a look.</summary>
    public const int MinimumScore = 30;

    public static string ConfidenceFor(int score) => score >= 70 ? "hoog" : score >= 30 ? "middel" : "laag";

    /// <summary>True when <paramref name="number"/> appears in <paramref name="text"/> as a whole, separators between its characters allowed.</summary>
    public static bool ContainsReference(string text, string number)
    {
        var chars = number.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        if (chars.Length < 2 || !chars.Any(char.IsDigit)) return false; // "7" or "ABC" would match almost anything
        var pattern = new StringBuilder("(?<![a-z0-9])");
        for (var i = 0; i < chars.Length; i++)
        {
            if (i > 0) pattern.Append(@"[\s\-_./:]*");
            pattern.Append(Regex.Escape(chars[i].ToString()));
        }
        pattern.Append("(?![0-9])");
        return Regex.IsMatch(text.ToLowerInvariant(), pattern.ToString(), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    static readonly HashSet<string> LegalForms = ["bv", "b.v", "b.v.", "nv", "n.v.", "vof", "v.o.f.", "cv", "c.v.", "holding", "stichting", "vereniging", "de", "het", "en", "the", "eenmanszaak", "bvba"];

    /// <summary>Words many company names share: a match on these alone says nothing.</summary>
    static readonly HashSet<string> CommonWords = ["groep", "group", "service", "services", "nederland", "international", "trading", "consultancy", "advies", "beheer", "techniek", "solutions"];

    /// <summary>Lower case words without accents, punctuation and legal forms: "Klant Testbedrijf B.V." → ["klant", "testbedrijf"].</summary>
    public static List<string> NameWords(string name)
    {
        var plain = new string(name.Normalize(NormalizationForm.FormD).Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
        var words = Regex.Split(plain, @"[^a-z0-9.]+").Select(w => w.Trim('.')).Where(w => w.Length > 0);
        return words.Where(w => !LegalForms.Contains(w) && !LegalForms.Contains(w.Replace(".", ""))).Select(w => w.Replace(".", "")).Where(w => w.Length > 0).ToList();
    }

    /// <summary>2 = same name, 1 = a significant word in common, 0 = no relation.</summary>
    public static int NameMatch(string counterparty, string relation)
    {
        var a = NameWords(counterparty); var b = NameWords(relation);
        if (a.Count == 0 || b.Count == 0) return 0;
        if (string.Join(" ", a) == string.Join(" ", b) || string.Concat(a) == string.Concat(b)) return 2;
        return a.Intersect(b).Any(w => w.Length >= 5 && !CommonWords.Contains(w)) ? 1 : 0;
    }

    public static string NormalizeIban(string iban) => new string(iban.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    /// <summary>Ranks the candidates of one kind for one bank line, best first.</summary>
    /// <param name="knownIbans">Normalized IBAN → relations it paid or was paid by in confirmed earlier matches.</param>
    public static List<MatchSuggestion> Suggest(MatchLine line, IEnumerable<MatchCandidate> candidates, IReadOnlyDictionary<string, HashSet<Guid>> knownIbans, int take = 5)
    {
        if (line.Unallocated <= 0) return [];
        var iban = NormalizeIban(line.CounterpartyIban);
        var ibanParties = iban.Length > 0 && knownIbans.TryGetValue(iban, out var set) ? set : [];
        var open = candidates.Where(c => c.Open > 0).ToList();
        var singles = new List<MatchSuggestion>();
        var evidence = new Dictionary<Guid, (bool Reference, bool Iban, int Name)>();
        foreach (var cand in open)
        {
            var reasons = new List<string>(); var score = 0;
            var refHit = cand.Numbers.FirstOrDefault(n => ContainsReference(line.Text, n));
            if (refHit is not null) { score += ReferenceScore; reasons.Add($"{Noun(cand.Kind, refHit != cand.Number)} {refHit} staat in de omschrijving"); }
            decimal proposed;
            if (cand.Open == line.Unallocated) { score += ExactAmountScore; reasons.Add($"Bedrag is gelijk aan het {OpenWord(cand.Kind)} bedrag"); proposed = cand.Open; }
            else if (line.Unallocated < cand.Open)
            {
                score += PartialAmountScore; proposed = line.Unallocated;
                reasons.Add($"Deelbetaling: na koppeling blijft {Money.Str(cand.Open - line.Unallocated)} open");
            }
            else { proposed = cand.Open; reasons.Add($"Bedrag is hoger dan het {OpenWord(cand.Kind)} bedrag: {Money.Str(line.Unallocated - cand.Open)} blijft op kruisposten staan"); }
            var ibanHit = ibanParties.Contains(cand.PartyId);
            if (ibanHit) { score += IbanScore; reasons.Add($"IBAN {iban} is eerder gekoppeld aan {cand.PartyName}"); }
            var name = NameMatch(line.CounterpartyName, cand.PartyName);
            if (name == 2) { score += NameExactScore; reasons.Add($"Naam tegenpartij komt overeen met {(cand.Kind == "bill" ? "de leverancier" : "de klant")}"); }
            else if (name == 1) { score += NamePartScore; reasons.Add($"Naam tegenpartij lijkt op {cand.PartyName}"); }
            evidence[cand.Id] = (refHit is not null, ibanHit, name);
            // Below "middel" a proposal is mostly noise (a lower amount and a similar word): leave it out.
            if (score < MinimumScore) continue;
            singles.Add(new MatchSuggestion(cand.Kind, [new MatchPart(cand, proposed)], Math.Min(score, 100), "", reasons));
        }

        var all = new List<MatchSuggestion>(singles);
        all.AddRange(Combinations(line, open.Where(c => c.Kind != "refund").ToList(), evidence, iban)); // a refund is paid back one invoice at a time

        var ranked = all.OrderByDescending(s => s.Score).ThenByDescending(s => s.Total).ThenBy(s => s.Parts.Min(p => p.Candidate.Date)).ThenBy(s => s.Parts[0].Candidate.Number, StringComparer.Ordinal).ToList();
        var tie = ranked.Count > 1 && ranked[0].Score == ranked[1].Score;
        return ranked.Take(take).Select((s, i) =>
        {
            var confidence = ConfidenceFor(s.Score);
            var reasons = s.Reasons.ToList();
            if (tie && s.Score == ranked[0].Score && confidence == "hoog")
            {
                confidence = "middel";
                reasons.Add("Meerdere voorstellen passen even goed: kies zelf");
            }
            return s with { Confidence = confidence, Reasons = reasons };
        }).ToList();
    }

    /// <summary>
    /// Several open items paid at once: either every item whose number is quoted (when they fit in the amount),
    /// or items of one recognised relation whose open amounts add up exactly to the bank amount.
    /// </summary>
    static IEnumerable<MatchSuggestion> Combinations(MatchLine line, List<MatchCandidate> open, Dictionary<Guid, (bool Reference, bool Iban, int Name)> evidence, string iban)
    {
        var quoted = open.Where(c => evidence[c.Id].Reference).OrderBy(c => c.Date).ThenBy(c => c.Number, StringComparer.Ordinal).ToList();
        if (quoted.Count >= 2 && quoted.Sum(c => c.Open) <= line.Unallocated)
        {
            var exact = quoted.Sum(c => c.Open) == line.Unallocated;
            var reasons = new List<string> { $"Nummers {string.Join(", ", quoted.Select(c => c.Number))} staan in de omschrijving" };
            if (exact) reasons.Add("Bedrag is gelijk aan het totaal van deze posten");
            else reasons.Add($"{Money.Str(line.Unallocated - quoted.Sum(c => c.Open))} blijft op kruisposten staan");
            yield return new MatchSuggestion(quoted[0].Kind, quoted.Select(c => new MatchPart(c, c.Open)).ToList(), Math.Min(100, ReferenceScore + (exact ? ExactAmountScore : 0) + 15), "", reasons);
            yield break;
        }
        // Relations we recognise through IBAN or name: look for a set of their items that adds up exactly.
        foreach (var party in open.Where(c => evidence[c.Id].Iban || evidence[c.Id].Name > 0).GroupBy(c => c.PartyId))
        {
            var items = party.OrderBy(c => c.Date).ThenBy(c => c.Number, StringComparer.Ordinal).Take(MaxCombinationItems).ToList();
            if (items.Count < 2) continue;
            var subset = ExactSubset(items, line.Unallocated);
            if (subset is null || subset.Count < 2) continue;
            var ev = evidence[items[0].Id];
            var score = ExactAmountScore + 10 + (ev.Iban ? IbanScore : 0) + (ev.Name == 2 ? NameExactScore : ev.Name == 1 ? NamePartScore : 0);
            var reasons = new List<string> { $"Bedrag is gelijk aan het totaal van {subset.Count} openstaande posten van {items[0].PartyName}" };
            if (ev.Iban) reasons.Add($"IBAN {iban} is eerder gekoppeld aan {items[0].PartyName}");
            if (ev.Name > 0) reasons.Add($"Naam tegenpartij {(ev.Name == 2 ? "komt overeen met" : "lijkt op")} {items[0].PartyName}");
            yield return new MatchSuggestion(items[0].Kind, subset.Select(c => new MatchPart(c, c.Open)).ToList(), Math.Min(score, 100), "", reasons);
        }
    }

    /// <summary>The oldest-first subset whose open amounts sum exactly to <paramref name="target"/>, or null (at most 2^12 sets).</summary>
    static List<MatchCandidate>? ExactSubset(List<MatchCandidate> items, decimal target)
    {
        var n = items.Count;
        List<MatchCandidate>? best = null;
        for (var mask = 1; mask < 1 << n; mask++)
        {
            decimal sum = 0;
            for (var i = 0; i < n; i++) if ((mask & (1 << i)) != 0) sum += items[i].Open;
            if (sum != target) continue;
            var set = Enumerable.Range(0, n).Where(i => (mask & (1 << i)) != 0).Select(i => items[i]).ToList();
            if (best is null || set.Count > best.Count) best = set; // prefer settling more (and so older) items
        }
        return best;
    }

    static string Noun(string kind, bool creditNote) => creditNote ? "Creditnotanummer" : kind == "bill" ? "Factuurnummer leverancier" : "Factuurnummer";
    static string OpenWord(string kind) => kind == "refund" ? "terug te betalen" : "openstaande";
}
