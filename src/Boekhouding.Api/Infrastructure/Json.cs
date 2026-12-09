using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Boekhouding.Api.Infrastructure;

/// <summary>
/// Monetary values travel as strings ("1210.00") so no client parses them into binary floats.
/// Money has at least two decimals; quantities keep their stored scale ("1.0000").
/// </summary>
public sealed class DecimalAsStringConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String ? decimal.Parse(reader.GetString()!, CultureInfo.InvariantCulture) : reader.GetDecimal();

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
    {
        var s = value.Scale < 2 ? value.ToString("0.00", CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture);
        writer.WriteStringValue(s);
    }
}

/// <summary>PostgreSQL DATE arrives as an unspecified DateTime at midnight: write it as "yyyy-MM-dd".
/// timestamptz arrives as UTC: write ISO 8601 with Z.</summary>
public sealed class DateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDateTime();

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        if (value.Kind == DateTimeKind.Unspecified && value.TimeOfDay == TimeSpan.Zero) writer.WriteStringValue(value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        else writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
    }
}

public static class Rows
{
    static readonly HashSet<string> JsonColumns = ["snapshot", "data"];

    /// <summary>Dapper rows to plain dictionaries (snake_case keys, jsonb parsed, dates as strings).</summary>
    public static Dictionary<string, object?> One(object row)
    {
        var d = new Dictionary<string, object?>();
        foreach (var (k, v) in (IDictionary<string, object?>)row)
        {
            d[k] = v switch
            {
                string s when JsonColumns.Contains(k) => JsonDocument.Parse(s).RootElement.Clone(),
                DateTime dt when dt.Kind == DateTimeKind.Unspecified && dt.TimeOfDay == TimeSpan.Zero => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateOnly d0 => d0.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DBNull => null,
                _ => v,
            };
        }
        return d;
    }

    public static List<Dictionary<string, object?>> Many(IEnumerable<object> rows) => rows.Select(One).ToList();

    public static string Date(object? v) => v switch
    {
        DateTime dt => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        string s => s,
        _ => throw new InvalidOperationException("not a date"),
    };
}
