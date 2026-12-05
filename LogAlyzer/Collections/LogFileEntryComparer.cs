using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using LogAlyzer.Models;

namespace LogAlyzer.Collections;

/// <summary>
/// Compares <see cref="LogFileEntry"/> instances for a <see cref="LogSortOrder"/>; meant for
/// <c>ListCollectionView.CustomSort</c>. SortDescriptions sort through WPF's reflection-based
/// SortFieldComparer, which boxes every value and is several times slower on large logs.
/// </summary>
/// <remarks>
/// Equal values are ordered by <see cref="LogFileEntry.LineNumber"/> in the same direction, so the
/// order is deterministic (the view's sort is not stable) and descending by date means newest first.
/// </remarks>
public sealed class LogFileEntryComparer : IComparer, IComparer<LogFileEntry>
{
    private readonly LogSortColumn _column;
    private readonly string _csvColumn;
    private readonly CompareInfo _compareInfo;
    private readonly int _sign;

    /// <param name="sortOrder">The sort order to apply.</param>
    /// <param name="culture">
    /// Culture for comparing text, as the view's SortDescriptions did; null means invariant.
    /// </param>
    public LogFileEntryComparer(LogSortOrder sortOrder, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(sortOrder);

        SortOrder = sortOrder;
        _column = sortOrder.Column;
        _csvColumn = sortOrder.CsvColumn ?? string.Empty;
        _compareInfo = (culture ?? CultureInfo.InvariantCulture).CompareInfo;
        _sign = sortOrder.Direction == ListSortDirection.Ascending ? 1 : -1;
    }

    public LogSortOrder SortOrder { get; }

    int IComparer.Compare(object? x, object? y) => Compare(x as LogFileEntry, y as LogFileEntry);

    public int Compare(LogFileEntry? x, LogFileEntry? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -_sign;
        }

        if (y is null)
        {
            return _sign;
        }

        var result = _column switch
        {
            LogSortColumn.Date => x.Date.CompareTo(y.Date),
            LogSortColumn.Type => ((int)x.Type).CompareTo((int)y.Type),
            LogSortColumn.Text => _compareInfo.Compare(x.Text, y.Text, CompareOptions.None),
            _ => CompareCsvValues(x[_csvColumn], y[_csvColumn])
        };

        if (result == 0)
        {
            result = x.LineNumber.CompareTo(y.LineNumber);
        }

        return result < 0 ? -_sign : result > 0 ? _sign : 0;
    }

    /// <summary>
    /// Values that both parse as numbers are compared numerically, others case-insensitively.
    /// </summary>
    private static int CompareCsvValues(string a, string b)
    {
        if (double.TryParse(a, NumberStyles.Any, CultureInfo.InvariantCulture, out var da)
            && double.TryParse(b, NumberStyles.Any, CultureInfo.InvariantCulture, out var db))
        {
            return da.CompareTo(db);
        }

        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
