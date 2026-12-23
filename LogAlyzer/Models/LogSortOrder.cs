using System.ComponentModel;

namespace LogAlyzer.Models;

/// <summary>The value a log list is sorted by.</summary>
public enum LogSortColumn
{
    Date,
    Type,
    Text,

    /// <summary>A dynamic CSV column, named by <see cref="LogSortOrder.CsvColumn"/>.</summary>
    CsvField
}

/// <summary>
/// How a log list is sorted. Equal values are ordered by line number in the same direction
/// (see <see cref="Collections.LogFileEntryComparer"/>).
/// </summary>
public sealed record LogSortOrder
{
    public LogSortOrder(LogSortColumn column, ListSortDirection direction, string? csvColumn = null)
    {
        if ((column == LogSortColumn.CsvField) != (csvColumn is not null))
        {
            throw new ArgumentException(
                "A CSV column name is required for LogSortColumn.CsvField and not allowed otherwise.",
                nameof(csvColumn));
        }

        Column = column;
        Direction = direction;
        CsvColumn = csvColumn;
    }

    public LogSortColumn Column { get; }

    public ListSortDirection Direction { get; }

    /// <summary>The CSV column name when <see cref="Column"/> is <see cref="LogSortColumn.CsvField"/>.</summary>
    public string? CsvColumn { get; }
}
