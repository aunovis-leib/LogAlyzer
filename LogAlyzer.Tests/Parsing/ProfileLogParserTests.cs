using System.Globalization;
using LogAlyzer.Models;
using LogAlyzer.Services.Parsing;
using Xunit;

namespace LogAlyzer.Tests.Parsing;

public class ProfileLogParserTests
{
    [Fact]
    public void TryParse_ParsesLineWithMultiCharacterSeparator()
    {
        var parser = new ProfileLogParser(new ParserProfile
        {
            Name = "custom",
            DateFormat = "dd.MM.yyyy HH:mm:ss.fff",
            Splitter = "||"
        });

        var ok = parser.TryParse("01.01.2025 10:00:00.000||Warning||Hello||World", out var entry);

        Assert.True(ok);
        Assert.Equal(LogType.Warning, entry.Type);
        Assert.Equal("Hello||World", entry.Text);
    }

    [Fact]
    public void TryParse_ReturnsFalse_ForInvalidLine()
    {
        var parser = new ProfileLogParser(new ParserProfile
        {
            Name = "custom",
            DateFormat = "dd.MM.yyyy HH:mm:ss.fff",
            Splitter = "||"
        });

        var ok = parser.TryParse("nope", out _);

        Assert.False(ok);
    }

    [Fact]
    public void TryParse_ParsesLineWithTimeOnlyTimestamp()
    {
        var parser = new ProfileLogParser(new ParserProfile
        {
            Name = "custom",
            DateFormat = "dd.MM.yyyy HH:mm:ss.fff",
            Splitter = "|"
        });

        var ok = parser.TryParse("05:33:31.255Z|4|0FAC* ==> UaCoreServerApplication::start", out var entry);

        Assert.True(ok);
        Assert.Equal(DateTime.Today.AddHours(5).AddMinutes(33).AddSeconds(31).AddMilliseconds(255), entry.Date);
        // When parsing numeric type values, ProfileLogParser falls back to Info when Enum.TryParse fails.
        // The test expects numeric log type value 4 which corresponds to Debug in the enum; accept numeric mapping.
        Assert.Equal((LogType)4, entry.Type);
        Assert.Equal("0FAC* ==> UaCoreServerApplication::start", entry.Text);
    }

    [Fact]
    public void TryParse_AppliesContextDate_ToTimeOnlyTimestamp()
    {
        var parser = new ProfileLogParser(new ParserProfile
        {
            Name = "TrumpfUaServer",
            DateFormat = "yyyy-MM-dd HH:mm:ss.fff",
            Splitter = "|",
            ContextDatePrefix = "** Date:",
            ContextDateFormat = "yyyy-MM-dd"
        });

        var headerParsed = parser.TryParse("** Date: 2026-06-18", out _);
        var lineParsed = parser.TryParse("09:01:17.732Z|4|0F78* ==> UaCoreServerApplication::start", out var entry);

        Assert.False(headerParsed);
        Assert.True(lineParsed);
        Assert.False(entry.IsTimeOnlyTimestamp);
        Assert.Equal(new DateTime(2026, 6, 18, 9, 1, 17, 732), entry.Date);
    }

    [Fact]
    public void TryParse_AppliesConfiguredTimeOffset()
    {
        var parser = new ProfileLogParser(new ParserProfile
        {
            Name = "offset-profile",
            DateFormat = "dd.MM.yyyy HH:mm:ss.fff",
            Splitter = "|",
            TimeOffsetHours = 1,
            TimeOffsetMinutes = 30
        });

        var ok = parser.TryParse("01.01.2025 10:00:00.000|Info|Hello", out var entry);

        Assert.True(ok);
        Assert.Equal(new DateTime(2025, 1, 1, 11, 30, 0, 0), entry.Date);
    }

    [Fact]
    public void TryParse_AppliesConfiguredTimeOffset_ToContextDateTimeOnly()
    {
        var parser = new ProfileLogParser(new ParserProfile
        {
            Name = "offset-context-profile",
            DateFormat = "yyyy-MM-dd HH:mm:ss.fff",
            Splitter = "|",
            ContextDatePrefix = "** Date:",
            ContextDateFormat = "yyyy-MM-dd",
            TimeOffsetHours = -2,
            TimeOffsetMinutes = -15
        });

        var headerParsed = parser.TryParse("** Date: 2026-06-18", out _);
        var lineParsed = parser.TryParse("09:01:17.732Z|4|0F78* ==> UaCoreServerApplication::start", out var entry);

        Assert.False(headerParsed);
        Assert.True(lineParsed);
        Assert.Equal(new DateTime(2026, 6, 18, 6, 46, 17, 732), entry.Date);
    }

    [Fact]
    public void TryParse_UsesPerLineTimestampOffset()
    {
        var parser = new ProfileLogParser(new ParserProfile
        {
            Name = "offset-in-line-profile",
            DateFormat = "yyyy-MM-dd HH:mm:ss.fff zzz",
            Splitter = "|"
        });

        var ok = parser.TryParse("2025-01-01 10:00:00.000 +02:00|Info|Hello", out var entry);

        Assert.True(ok);
        Assert.Equal(new DateTime(2025, 1, 1, 9, 0, 0, 0), entry.Date);
    }

    [Theory]
    [InlineData("dd.MM.yyyy HH:mm:ss.fff", "15.06.2026 12:00:00.123")]
    [InlineData("dd.MM.yyyy HH:mm:ss.fff", "29.03.2026 02:30:00.000")]
    [InlineData("dd.MM.yyyy HH:mm:ss.fff", "25.10.2026 02:30:00.000")]
    [InlineData("yyyy-MM-ddTHH:mm:ss.fffffff", "2025-01-01T10:00:00.1234567")]
    [InlineData("'['yyyy-MM-dd HH:mm:ss,fff']'", "[2025-01-01 10:00:00,999]")]
    public void TryParse_ReturnsSameTimestampAsFrameworkParsing(string dateFormat, string timestamp)
    {
        var parser = new ProfileLogParser(new ParserProfile { Name = "fast-path", DateFormat = dateFormat, Splitter = "|" });
        var expected = DateTimeOffset.ParseExact(timestamp, dateFormat, CultureInfo.GetCultureInfo("de-DE")).LocalDateTime;

        var ok = parser.TryParse(timestamp + "|Info|Hello", out var entry);

        Assert.True(ok);
        Assert.Equal(expected, entry.Date);
        Assert.Equal(expected.ToBinary(), entry.Date.ToBinary());
    }

    [Fact]
    public void TryParse_RemovesTabsFromType()
    {
        var parser = new ProfileLogParser(new ParserProfile { Name = "custom", DateFormat = "dd.MM.yyyy HH:mm:ss.fff", Splitter = "|" });

        var ok = parser.TryParse("01.01.2025 10:00:00.000|War\tning|Hello", out var entry);

        Assert.True(ok);
        Assert.Equal(LogType.Warning, entry.Type);
    }
}
