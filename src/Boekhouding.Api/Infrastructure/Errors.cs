using Npgsql;

namespace Boekhouding.Api.Infrastructure;

/// <summary>Application error with a stable code, an HTTP status and a Dutch user message.</summary>
public sealed class AppError(int status, string code, string message, object? details = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public object? Details { get; } = details;

    public static AppError NotFound(string what = "Niet gevonden") => new(404, "NOT_FOUND", what);
    public static AppError Forbidden() => new(403, "FORBIDDEN", "Je hebt geen toestemming voor deze actie.");
    public static AppError Conflict(string code, string msg, object? details = null) => new(409, code, msg, details);
    public static AppError Invalid(string msg, object? details = null) => new(422, "VALIDATION", msg, details);

    /// <summary>Map errors raised by our database triggers and constraints.</summary>
    public static AppError? FromDb(Exception e)
    {
        if (e is not PostgresException pg) return null;
        if (pg.SqlState == "P0002" || pg.MessageText.StartsWith("PERIOD_CLOSED"))
            return Conflict("PERIOD_CLOSED", "De periode van deze boekingsdatum is afgesloten. Heropen de periode of kies een andere datum.");
        if (pg.SqlState == "P0003") return new(500, "UNBALANCED", "Interne fout: boeking is niet in balans.");
        if (pg.SqlState == "P0004") return Invalid("Een omzet- of kostenregel heeft een kostenplaats nodig; een balansregel heeft er geen.");
        if (pg.SqlState == "P0005") return Conflict("COST_CENTRE_DEFAULT", "De standaard-kostenplaats kan niet worden uitgezet. Kies eerst een andere standaard.");
        if (pg.SqlState == "P0006")
            return Conflict("VAT_RETURN_FILED", "De btw-aangifte over deze datum is al ingediend, dus er kan geen btw meer bij komen. Kies een datum na die aangifteperiode.");
        if (pg.SqlState == "P0001") return Conflict("IMMUTABLE", "Geboekte gegevens kunnen niet worden gewijzigd. Gebruik een correctie.");
        if (pg.SqlState == "23514" && pg.ConstraintName?.Contains("allocated_total") == true || pg.SqlState == "23514" && pg.MessageText.Contains("bank_item_check"))
            return Conflict("ALLOCATION_EXCEEDS", "Het toegewezen bedrag is hoger dan het beschikbare bedrag.");
        return null;
    }
}
