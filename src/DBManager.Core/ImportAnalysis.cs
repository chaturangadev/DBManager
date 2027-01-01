using System.Globalization;

namespace DBManager.Core;

public enum DateOrder { YearFirst, DayFirst, MonthFirst }

public static class ImportDates
{
    private static readonly string[] Times = ["", " H:mm", " H:mm:ss", " H:mm:ss.FFFFFFF", " h:mm tt", " h:mm:ss tt"];
    private static readonly string[][] Formats =
    [
        [.. Times.SelectMany(t => new[] { "yyyy-M-d" + t, "yyyy/M/d" + t }), "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF"],
        [.. Times.SelectMany(t => new[] { "d/M/yyyy" + t, "d-M-yyyy" + t, "d.M.yyyy" + t })],
        [.. Times.SelectMany(t => new[] { "M/d/yyyy" + t, "M-d-yyyy" + t, "M.d.yyyy" + t })],
    ];

    /// <summary>Year-first dates are always accepted, because they can only be read one way.</summary>
    public static bool TryParse(string text, DateOrder order, out DateTime value)
    {
        value = default;
        text = text.Trim();
        if (text.Length is < 8 or > 35 || !char.IsAsciiDigit(text[0])) return false;
        var c = CultureInfo.InvariantCulture;
        if (text.AsSpan(0, 4).IndexOfAnyExceptInRange('0', '9') < 0) return text[4] is '-' or '/' && DateTime.TryParseExact(text, Formats[0], c, DateTimeStyles.None, out value);
        return order != DateOrder.YearFirst && text.AsSpan(1, 2).IndexOfAny('/', '-', '.') >= 0 && DateTime.TryParseExact(text, Formats[(int)order], c, DateTimeStyles.None, out value);
    }
}

public enum ImportKind { Empty, Text, Integer, Decimal, Float, Boolean, Date, DateTime, Time, Guid }

/// <summary>What one column of the file holds, from every row of it.</summary>
public sealed class ImportProfile(string name)
{
    private bool _integer = true, _decimal = true, _float = true, _boolean = true, _time = true, _guid = true, _dayFirst = true, _monthFirst = true, _yearFirst = true;
    private bool _hasTime;

    public string Name { get; } = name;
    public string Example { get; private set; } = "";
    public int MaxLength { get; private set; }
    public int WholeDigits { get; private set; }
    public int DecimalDigits { get; private set; }
    public bool HasValues { get; private set; }

    /// <summary>Dates that aren't year-first, and the ways every one of them can be read.</summary>
    internal (bool DayFirst, bool MonthFirst)? OtherDates => HasValues && !_yearFirst && (_dayFirst || _monthFirst) ? (_dayFirst, _monthFirst) : null;

    internal void Add(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!HasValues) Example = text;
        HasValues = true;
        MaxLength = Math.Max(MaxLength, text.Length);

        if (_float) AddNumber(text);
        if (_boolean) _boolean = text.ToLowerInvariant() is "true" or "false";
        if (_guid) _guid = text.Length == 36 && Guid.TryParse(text, out _);
        if (_time) _time = text.Length <= 16 && text.Contains(':') && TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1);
        if (_yearFirst) _yearFirst = IsDate(text, DateOrder.YearFirst);
        if (_dayFirst) _dayFirst = IsDate(text, DateOrder.DayFirst);
        if (_monthFirst) _monthFirst = IsDate(text, DateOrder.MonthFirst);
    }

    private bool IsDate(string text, DateOrder order)
    {
        if (!ImportDates.TryParse(text, order, out var value)) return false;
        if (value.TimeOfDay != TimeSpan.Zero) _hasTime = true;
        return true;
    }

    private void AddNumber(string text)
    {
        var digits = text.AsSpan(text[0] == '-' ? 1 : 0);
        var point = digits.IndexOf('.');
        var whole = point < 0 ? digits : digits[..point];
        var rest = point < 0 ? default : digits[(point + 1)..];
        var plain = whole.Length > 0 && whole.IndexOfAnyExceptInRange('0', '9') < 0 && rest.IndexOfAnyExceptInRange('0', '9') < 0 && (point < 0 || rest.Length > 0);
        // 0771234567 and 007 are codes. As numbers they would lose their zeros.
        if (plain && whole.Length > 1 && whole[0] == '0') plain = _float = false;
        if (!plain)
        {
            _integer = _decimal = false;
            _float &= digits.Length > 0 && char.IsAsciiDigit(digits[0]) && digits.IndexOfAny('e', 'E') > 0 && double.TryParse(digits, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d);
            return;
        }
        if (point >= 0) _integer = false;
        WholeDigits = Math.Max(WholeDigits, whole.Length);
        DecimalDigits = Math.Max(DecimalDigits, rest.Length);
    }

    public ImportKind Kind(DateOrder order)
    {
        if (!HasValues) return ImportKind.Empty;
        if (_integer) return ImportKind.Integer;
        if (_decimal) return ImportKind.Decimal;
        if (_float) return ImportKind.Float;
        if (_boolean) return ImportKind.Boolean;
        if (_guid) return ImportKind.Guid;
        if (_time) return ImportKind.Time;
        if (order switch { DateOrder.DayFirst => _dayFirst, DateOrder.MonthFirst => _monthFirst, _ => _yearFirst }) return _hasTime ? ImportKind.DateTime : ImportKind.Date;
        return ImportKind.Text;
    }
}

/// <param name="Dates">The order that fits every date in the file, or year-first when that can't be told.</param>
/// <param name="DatesUnclear">Some dates can be read two ways, such as 03/04/2025.</param>
public sealed record ImportAnalysis(IReadOnlyList<ImportProfile> Columns, long RowCount, DateOrder Dates, bool DatesUnclear)
{
    public static ImportAnalysis Of(IImportSource source, CancellationToken ct)
    {
        var columns = source.Columns.Select(c => new ImportProfile(c)).ToList();
        long count = 0;
        foreach (var row in source.ReadRows())
        {
            ct.ThrowIfCancellationRequested();
            count++;
            for (var i = 0; i < columns.Count && i < row.Values.Length; i++) columns[i].Add(row.Values[i]);
        }
        var dates = columns.Select(c => c.OtherDates).OfType<(bool DayFirst, bool MonthFirst)>().ToList();
        var order = dates.Any(d => !d.MonthFirst) && dates.All(d => d.DayFirst) ? DateOrder.DayFirst
            : dates.Any(d => !d.DayFirst) && dates.All(d => d.MonthFirst) ? DateOrder.MonthFirst : DateOrder.YearFirst;
        return new ImportAnalysis(columns, count, order, dates.Count > 0 && order == DateOrder.YearFirst);
    }
}
