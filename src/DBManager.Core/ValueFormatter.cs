using System.Globalization;

namespace DBManager.Core;

/// <summary>Turns database values into text the same way everywhere, independent of Windows regional settings.</summary>
public static class ValueFormatter
{
    public static string Format(object? value, string dataType) => value switch
    {
        null or DBNull => "NULL",
        string s => s,
        bool b => b ? "1" : "0",
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        DateTime d => FormatDate(d, dataType),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
        TimeSpan t => t.ToString("c", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static string FormatDate(DateTime value, string dataType) => dataType.ToLowerInvariant() switch
    {
        "date" => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "smalldatetime" => value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        "datetime" => value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        _ => value.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
    };

    public static string FormatSize(long bytes) => bytes >= 1L << 30
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):N2} GB")
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):N1} MB");

    /// <summary>Shortens long values and flattens line breaks so a grid row stays one line high.</summary>
    public static string FormatForGrid(object? value, string dataType, int maxLength = 500)
    {
        if (value is byte[] bytes && bytes.Length > maxLength / 2)
            return "0x" + Convert.ToHexString(bytes, 0, maxLength / 2) + "…";
        var text = Format(value, dataType);
        if (text.Length > maxLength) text = text[..maxLength] + "…";
        return text.AsSpan().IndexOfAny('\r', '\n') < 0 ? text : text.ReplaceLineEndings(" ");
    }
}
