using System;
using System.Globalization;
using LogAlyzer.Models;
using Microsoft.Extensions.Logging;

namespace LogAlyzer.Services.Parsing
{
    public sealed class ProfileLogParser : ILogParser
    {
        private readonly ParserProfile _profile;
        private readonly ILogger<ProfileLogParser> _logger = AppServices.CreateLogger<ProfileLogParser>();
        private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");

        // Same order as the TimeOnly formats in TryParseTimeOnly.
        private static readonly FixedWidthDateTimeFormat[] FastTimeOfDayFormats =
        [
            FixedWidthDateTimeFormat.TryCreate("HH:mm:ss.fff'Z'", requireDate: false)!,
            FixedWidthDateTimeFormat.TryCreate("HH:mm:ss.fff", requireDate: false)!,
            FixedWidthDateTimeFormat.TryCreate("HH:mm:ss'Z'", requireDate: false)!,
            FixedWidthDateTimeFormat.TryCreate("HH:mm:ss", requireDate: false)!
        ];

        private DateTime? _contextDate;
        private readonly TimeSpan _timeOffset;
        private string? _fastDateFormatSource;
        private FixedWidthDateTimeFormat? _fastDateFormat;
        private long _lastOffsetCheckHour = -1;
        private bool _lastOffsetCheckHourIsStable;
        private readonly Dictionary<long, bool> _stableOffsetHours = new();

        public ProfileLogParser(ParserProfile profile)
        {
            _profile = profile ?? throw new ArgumentNullException(nameof(profile));
            _timeOffset = TimeSpan.FromHours(_profile.TimeOffsetHours) + TimeSpan.FromMinutes(_profile.TimeOffsetMinutes);
            _logger.LogInformation(
                "Profile-Parser initialisiert: {ProfileName}, Datumsformat {DateFormat}, Trenner {Splitter}, Zeitoffset {TimeOffset}",
                _profile.Name,
                _profile.DateFormat,
                _profile.Splitter,
                _timeOffset);
        }

        public bool TryParse(string line, out LogFileEntry entry)
        {
            entry = new LogFileEntry();
            if (string.IsNullOrWhiteSpace(line)) return false;

            if (TryCaptureContextDate(line))
            {
                return false;
            }

            var splitter = _profile.Splitter;
            var firstSep = IndexOfSplitter(line, splitter, 0);
            if (firstSep < 0) return false;

            var secondSep = IndexOfSplitter(line, splitter, firstSep + splitter.Length);
            if (secondSep < 0) return false;

            var datePart = line.AsSpan(0, firstSep).Trim();
            var typePart = line.AsSpan(firstSep + splitter.Length, secondSep - firstSep - splitter.Length).Trim();
            var textPart = line.AsSpan(secondSep + splitter.Length).Trim();

            if (!TryParseDate(datePart, out var dt, out var timeOfDay))
                return false;

            if (timeOfDay is { } time)
            {
                // Time-only timestamps use the context date if known, otherwise today.
                entry.Date = _contextDate.HasValue ? _contextDate.Value.Date.Add(time) : DateTime.Today.Add(time);
                entry.IsTimeOnlyTimestamp = !_contextDate.HasValue;
            }
            else
            {
                entry.Date = dt;
            }

            if (_timeOffset != TimeSpan.Zero)
            {
                entry.Date = entry.Date.Add(_timeOffset);
            }

            entry.Type = LogTypeParser.Parse(typePart);
            entry.Text = textPart.ToString();
            entry.RawLine = line;
            return true;
        }

        private bool TryCaptureContextDate(string line)
        {
            if (string.IsNullOrWhiteSpace(_profile.ContextDatePrefix)
                || string.IsNullOrWhiteSpace(_profile.ContextDateFormat))
            {
                return false;
            }

            var prefix = _profile.ContextDatePrefix;
            var index = line.IndexOf(prefix, StringComparison.Ordinal);
            if (index < 0)
            {
                return false;
            }

            var valueStart = index + prefix.Length;
            if (valueStart > line.Length)
            {
                return false;
            }

            var dateText = line.AsSpan(valueStart).Trim();
            if (DateTime.TryParseExact(dateText, _profile.ContextDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate)
                || DateTime.TryParseExact(dateText, _profile.ContextDateFormat, GermanCulture, DateTimeStyles.None, out parsedDate))
            {
                _contextDate = parsedDate.Date;
                _logger.LogDebug("Kontextdatum erkannt: {ContextDate}", _contextDate.Value);
                return true;
            }

            return false;
        }

        private static int IndexOfSplitter(string line, string splitter, int startIndex) =>
            splitter.Length == 1
                ? line.IndexOf(splitter[0], startIndex)
                : line.IndexOf(splitter, startIndex, StringComparison.Ordinal);

        /// <summary>
        /// Parses the timestamp. For time-only timestamps <paramref name="timeOfDay"/> is set instead of <paramref name="dt"/>.
        /// </summary>
        private bool TryParseDate(ReadOnlySpan<char> datePart, out DateTime dt, out TimeSpan? timeOfDay)
        {
            timeOfDay = null;
            var dateFormat = _profile.DateFormat;
            var fastFormat = GetFastDateFormat(dateFormat);
            if (fastFormat is not null)
            {
                if (fastFormat.TryParse(datePart, out var parsed))
                {
                    if (TryConvertToLocalTime(parsed, out dt))
                    {
                        return true;
                    }
                }
                else if (fastFormat.RejectsTimeOfDayInput && TryParseTimeOfDayFast(datePart, out var fastTime))
                {
                    // The configured format cannot match "HH:mm:ss..." input, so the framework would end up in TryParseTimeOnly as well.
                    dt = default;
                    timeOfDay = fastTime;
                    return true;
                }
            }

            return TryParseDateSlow(datePart, dateFormat, out dt, out timeOfDay);
        }

        private FixedWidthDateTimeFormat? GetFastDateFormat(string dateFormat)
        {
            if (!ReferenceEquals(dateFormat, _fastDateFormatSource))
            {
                _fastDateFormatSource = dateFormat;
                _fastDateFormat = FixedWidthDateTimeFormat.TryCreate(dateFormat, requireDate: true);
            }

            return _fastDateFormat;
        }

        /// <summary>
        /// Produces the same value as <c>DateTimeOffset.TryParseExact(...).LocalDateTime</c> for a timestamp without offset.
        /// Away from UTC offset changes that round trip only marks the value as local time; close to a change
        /// (DST transitions) this returns false and the framework conversion is used.
        /// </summary>
        private bool TryConvertToLocalTime(DateTime parsed, out DateTime local)
        {
            var hour = parsed.Ticks / TimeSpan.TicksPerHour;
            if (hour != _lastOffsetCheckHour)
            {
                if (!_stableOffsetHours.TryGetValue(hour, out var isStable))
                {
                    isStable = HasStableLocalUtcOffset(new DateTime(hour * TimeSpan.TicksPerHour));
                    _stableOffsetHours[hour] = isStable;
                }

                _lastOffsetCheckHour = hour;
                _lastOffsetCheckHourIsStable = isStable;
            }

            local = _lastOffsetCheckHourIsStable ? DateTime.SpecifyKind(parsed, DateTimeKind.Local) : default;
            return _lastOffsetCheckHourIsStable;
        }

        private static bool HasStableLocalUtcOffset(DateTime hourStart)
        {
            // The UTC conversion can overflow at the ends of the DateTime range.
            if (hourStart.Year <= 1 || hourStart.Year >= 9999)
            {
                return false;
            }

            // The margin covers the shift between local and UTC transition times.
            var zone = TimeZoneInfo.Local;
            var offset = zone.GetUtcOffset(hourStart);
            for (var i = -3; i <= 4; i++)
            {
                if (zone.GetUtcOffset(hourStart.AddHours(i)) != offset)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryParseTimeOfDayFast(ReadOnlySpan<char> datePart, out TimeSpan timeOfDay)
        {
            foreach (var format in FastTimeOfDayFormats)
            {
                if (format.TryParseTimeOfDay(datePart, out timeOfDay))
                {
                    return true;
                }
            }

            timeOfDay = default;
            return false;
        }

        private static bool TryParseDateSlow(ReadOnlySpan<char> datePart, string dateFormat, out DateTime dt, out TimeSpan? timeOfDay)
        {
            timeOfDay = null;
            if (DateTimeOffset.TryParseExact(datePart, dateFormat, GermanCulture, DateTimeStyles.None, out var dtoFromFormatGerman)
                || DateTimeOffset.TryParseExact(datePart, dateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out dtoFromFormatGerman))
            {
                dt = dtoFromFormatGerman.LocalDateTime;
                return true;
            }

            if (DateTime.TryParseExact(datePart, dateFormat, GermanCulture, DateTimeStyles.None, out dt))
            {
                return true;
            }

            if (TryParseTimeOnly(datePart, out var time))
            {
                dt = default;
                timeOfDay = time;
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

            if (System.DateTimeOffset.TryParse(
                datePart,
                GermanCulture,
                DateTimeStyles.None,
                out dto))
            {
                dt = dto.LocalDateTime;
                return true;
            }

            return false;
        }

        private static bool TryParseTimeOnly(ReadOnlySpan<char> datePart, out TimeSpan timeOfDay)
        {
            if (TimeOnly.TryParseExact(datePart, "HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture, DateTimeStyles.None, out var utcTime)
                || TimeOnly.TryParseExact(datePart, "HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out utcTime)
                || TimeOnly.TryParseExact(datePart, "HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.None, out utcTime)
                || TimeOnly.TryParseExact(datePart, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out utcTime))
            {
                timeOfDay = utcTime.ToTimeSpan();
                return true;
            }

            timeOfDay = default;
            return false;
        }
    }
}
