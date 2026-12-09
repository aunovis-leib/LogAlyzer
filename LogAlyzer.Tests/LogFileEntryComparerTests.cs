#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using LogAlyzer.Collections;
using LogAlyzer.Models;
using Xunit;

namespace LogAlyzer.Tests
{
    public class LogFileEntryComparerTests
    {
        private static readonly DateTime Start = new(2026, 12, 1, 8, 0, 0);

        [Fact]
        public void Date_BreaksTiesByLineNumber_InSortDirection()
        {
            var a = Entry(1, Start.AddSeconds(1));
            var b = Entry(2, Start);
            var c = Entry(3, Start);

            Assert.Equal(new[] { b, c, a }, Sort(new LogSortOrder(LogSortColumn.Date, ListSortDirection.Ascending), a, b, c));
            Assert.Equal(new[] { a, c, b }, Sort(new LogSortOrder(LogSortColumn.Date, ListSortDirection.Descending), a, b, c));
        }

        [Fact]
        public void Type_ComparesByEnumValue()
        {
            var warning = Entry(1, Start, LogType.Warning);
            var error = Entry(2, Start, LogType.Error);
            var debug = Entry(3, Start, LogType.Debug);
            var info = Entry(4, Start, LogType.Info);

            Assert.Equal(
                new[] { error, info, warning, debug },
                Sort(new LogSortOrder(LogSortColumn.Type, ListSortDirection.Ascending), warning, error, debug, info));
        }

        [Fact]
        public void Text_ComparesLinguistically_NotOrdinally()
        {
            var upper = Entry(1, Start, text: "Bravo");
            var lower = Entry(2, Start, text: "alpha");

            // Ordinal comparison would put "Bravo" first (uppercase letters sort before lowercase).
            Assert.Equal(
                new[] { lower, upper },
                Sort(new LogSortOrder(LogSortColumn.Text, ListSortDirection.Ascending), upper, lower));
        }

        [Fact]
        public void CsvField_ComparesNumbersNumerically_AndTextIgnoringCase()
        {
            var nine = CsvEntry(1, "Count", "9");
            var ten = CsvEntry(2, "Count", "10");
            var hundred = CsvEntry(3, "Count", "100");
            Assert.Equal(
                new[] { nine, ten, hundred },
                Sort(new LogSortOrder(LogSortColumn.CsvField, ListSortDirection.Ascending, "Count"), hundred, nine, ten));

            var lowerB = CsvEntry(4, "Name", "b");
            var upperA = CsvEntry(5, "Name", "A");
            var missing = CsvEntry(6, "Other", "x");
            Assert.Equal(
                new[] { lowerB, upperA, missing },
                Sort(new LogSortOrder(LogSortColumn.CsvField, ListSortDirection.Descending, "Name"), missing, upperA, lowerB));
        }

        [Fact]
        public void NonGenericCompare_MatchesTypedCompare()
        {
            var comparer = new LogFileEntryComparer(new LogSortOrder(LogSortColumn.Date, ListSortDirection.Descending));
            var older = Entry(1, Start);
            var newer = Entry(2, Start.AddSeconds(1));

            Assert.True(((IComparer)comparer).Compare(newer, older) < 0);
            Assert.True(comparer.Compare(newer, older) < 0);
            Assert.Equal(0, ((IComparer)comparer).Compare(older, older));
        }

        [Fact]
        public void SortOrder_RequiresCsvColumnExactlyForCsvField()
        {
            Assert.Throws<ArgumentException>(() => new LogSortOrder(LogSortColumn.CsvField, ListSortDirection.Ascending));
            Assert.Throws<ArgumentException>(() => new LogSortOrder(LogSortColumn.Date, ListSortDirection.Ascending, "Count"));
            Assert.Equal(
                new LogSortOrder(LogSortColumn.CsvField, ListSortDirection.Ascending, "Count"),
                new LogSortOrder(LogSortColumn.CsvField, ListSortDirection.Ascending, "Count"));
        }

        private static LogFileEntry[] Sort(LogSortOrder sortOrder, params LogFileEntry[] entries)
        {
            var sorted = entries.ToArray();
            Array.Sort(sorted, new LogFileEntryComparer(sortOrder, CultureInfo.InvariantCulture));
            return sorted;
        }

        private static LogFileEntry Entry(int lineNumber, DateTime date, LogType type = LogType.Info, string text = "")
            => new() { LineNumber = lineNumber, Date = date, Type = type, Text = text };

        private static LogFileEntry CsvEntry(int lineNumber, string column, string value)
            => new()
            {
                LineNumber = lineNumber,
                Date = Start,
                Fields = new Dictionary<string, string> { [column] = value }
            };
    }
}
