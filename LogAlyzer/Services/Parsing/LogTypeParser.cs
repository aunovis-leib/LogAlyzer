using LogAlyzer.Models;

namespace LogAlyzer.Services.Parsing;

internal static class LogTypeParser
{
    /// <summary>
    /// Parses the type column. Tabs are removed, numeric values are mapped directly and unknown values fall back to <see cref="LogType.Info"/>.
    /// </summary>
    public static LogType Parse(ReadOnlySpan<char> typePart)
    {
        if (typePart.Contains('\t'))
        {
            return ParseSanitized(typePart.ToString().Replace("\t", string.Empty).AsSpan().Trim());
        }

        return ParseSanitized(typePart.Trim());
    }

    private static LogType ParseSanitized(ReadOnlySpan<char> value)
    {
        if (int.TryParse(value, out var numeric))
        {
            return (LogType)numeric;
        }

        return Enum.TryParse<LogType>(value, ignoreCase: true, out var type) ? type : LogType.Info;
    }
}
