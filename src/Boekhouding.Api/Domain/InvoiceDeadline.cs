using System.Globalization;

namespace Boekhouding.Api.Domain;

public sealed record DeadlineInfo(string Deadline, string State, int DaysLeft, int DaysLate);

/// <summary>
/// R-INV-3: the invoice is sent no later than the 15th of the month after the month of supply
/// (Belastingdienst, "Facturen maken"). A warning only: a late invoice must still be issued.
/// </summary>
public static class InvoiceDeadline
{
    public const int SoonDays = 5;
    static readonly TimeZoneInfo Amsterdam = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");

    /// <summary>The calendar date in the Netherlands, which is what legal deadlines refer to.</summary>
    public static DateOnly DutchDate(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Amsterdam).DateTime);
    public static DateOnly DutchToday() => DutchDate(DateTimeOffset.UtcNow);

    public static DateOnly For(DateOnly supplyDate) => new DateOnly(supplyDate.Year, supplyDate.Month, 15).AddMonths(1);

    /// <param name="day">For a draft: the day it is looked at. For an issued invoice: the day it was issued.</param>
    public static DeadlineInfo Evaluate(DateOnly supplyDate, DateOnly invoiceDate, DateOnly day, bool issued)
    {
        var deadline = For(supplyDate);
        var text = deadline.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // A back-dated invoice is still sent on the day it is issued; a future invoice date is later still.
        var moment = invoiceDate > day ? invoiceDate : day;
        var late = moment.DayNumber - deadline.DayNumber;
        if (late > 0) return new(text, "late", 0, late);
        if (issued) return new(text, "on_time", 0, 0);
        var left = deadline.DayNumber - day.DayNumber;
        return new(text, left <= SoonDays ? "soon" : "ok", left, 0);
    }
}
