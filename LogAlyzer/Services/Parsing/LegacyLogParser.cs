using System;
using System.Globalization;
using LogAlyzer.Models;
using Microsoft.Extensions.Logging;

namespace LogAlyzer.Services.Parsing
{
    public sealed class LegacyLogParser : ILogParser
    {
        private const string DateFormat = "dd.MM.yyyy HH:mm:ss.fff";
        private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");
        private static readonly FixedWidthDateTimeFormat FastDateFormat = FixedWidthDateTimeFormat.TryCreate(DateFormat, requireDate: true)!;
        private readonly ILogger<LegacyLogParser> _logger = AppServices.CreateLogger<LegacyLogParser>();

        public LegacyLogParser()
        {
            _logger.LogInformation("Legacy-Parser initialisiert");
        }

        public bool TryParse(string line, out LogFileEntry entry)
        {
            entry = new LogFileEntry();
            if (string.IsNullOrWhiteSpace(line)) return false;

            var firstSep = line.IndexOf('|');
            if (firstSep < 0) return false;

            var secondSep = line.IndexOf('|', firstSep + 1);
            if (secondSep < 0) return false;

            var datePart = line.AsSpan(0, firstSep).Trim();
            var typePart = line.AsSpan(firstSep + 1, secondSep - firstSep - 1).Trim();
            var textPart = line.AsSpan(secondSep + 1).Trim();

            if (!TryParseDate(datePart, out var dt))
                return false;

            entry.Date = dt;
            entry.Type = LogTypeParser.Parse(typePart);
            entry.Text = textPart.ToString();
            entry.RawLine = line;
            return true;
        }

        private static bool TryParseDate(ReadOnlySpan<char> datePart, out DateTime dt)
        {
            if (FastDateFormat.TryParse(datePart, out dt))
            {
                return true;
            }

            if (DateTime.TryParseExact(datePart, DateFormat, GermanCulture, DateTimeStyles.None, out dt))
            {
                return true;
            }
            if (System.DateTimeOffset.TryParse(
                datePart,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var dto))
            {
                dt = dto.LocalDateTime;
                return true;
            }
            return false;
        }
    }
}
