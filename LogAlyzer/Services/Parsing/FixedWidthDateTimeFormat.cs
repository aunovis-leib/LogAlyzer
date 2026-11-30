namespace LogAlyzer.Services.Parsing;

/// <summary>
/// Allocation-free parser for fixed-width numeric custom formats such as <c>dd.MM.yyyy HH:mm:ss.fff</c>.
/// It accepts only input that <see cref="DateTime.TryParseExact(ReadOnlySpan{char}, ReadOnlySpan{char}, IFormatProvider?, System.Globalization.DateTimeStyles, out DateTime)"/>
/// would accept for the same format with the same result. Everything else is rejected so callers can
/// fall back to the framework parser and keep its exact behavior.
/// </summary>
internal sealed class FixedWidthDateTimeFormat
{
    private enum TokenKind : byte
    {
        Literal,
        Year,
        Month,
        Day,
        Hour,
        Minute,
        Second,
        Fraction
    }

    private readonly record struct Token(TokenKind Kind, int Length, string? Literal);

    private static readonly long[] Pow10 = [1, 10, 100, 1_000, 10_000, 100_000, 1_000_000, 10_000_000];

    private readonly Token[] _tokens;
    private readonly int _length;

    private FixedWidthDateTimeFormat(Token[] tokens)
    {
        _tokens = tokens;
        foreach (var token in tokens)
        {
            _length += token.Length;
        }

        var first = tokens[0];
        RejectsTimeOfDayInput = first.Kind == TokenKind.Year
            || (first.Kind is TokenKind.Month or TokenKind.Day or TokenKind.Hour or TokenKind.Minute or TokenKind.Second
                && tokens.Length > 1
                && tokens[1].Kind == TokenKind.Literal
                && tokens[1].Literal![0] != ':'
                && !char.IsWhiteSpace(tokens[1].Literal![0]));
    }

    /// <summary>
    /// True when no input that starts with two digits followed by <c>':'</c> (e.g. <c>05:33:31.255Z</c>)
    /// can be matched by an exact parse with this format.
    /// </summary>
    public bool RejectsTimeOfDayInput { get; }

    /// <summary>
    /// Compiles <paramref name="format"/> or returns <c>null</c> when it contains anything other than
    /// <c>yyyy</c>, <c>MM</c>, <c>dd</c>, <c>HH</c>, <c>mm</c>, <c>ss</c>, <c>f</c>..<c>fffffff</c>, quoted literals
    /// and culture-independent separator characters.
    /// </summary>
    public static FixedWidthDateTimeFormat? TryCreate(string? format, bool requireDate)
    {
        if (string.IsNullOrEmpty(format))
        {
            return null;
        }

        var tokens = new List<Token>();
        var seen = new HashSet<TokenKind>();
        var i = 0;
        while (i < format.Length)
        {
            var ch = format[i];
            if (ch is '\'' or '"')
            {
                var end = format.IndexOf(ch, i + 1);
                if (end < 0)
                {
                    return null;
                }

                var literal = format.Substring(i + 1, end - i - 1);
                if (literal.Contains('\\'))
                {
                    return null;
                }

                if (literal.Length > 0)
                {
                    tokens.Add(new Token(TokenKind.Literal, literal.Length, literal));
                }

                i = end + 1;
                continue;
            }

            var run = 1;
            while (i + run < format.Length && format[i + run] == ch)
            {
                run++;
            }

            TokenKind? kind = ch switch
            {
                'y' when run == 4 => TokenKind.Year,
                'M' when run == 2 => TokenKind.Month,
                'd' when run == 2 => TokenKind.Day,
                'H' when run == 2 => TokenKind.Hour,
                'm' when run == 2 => TokenKind.Minute,
                's' when run == 2 => TokenKind.Second,
                'f' when run <= 7 => TokenKind.Fraction,
                _ => null
            };

            if (kind is { } numericKind)
            {
                if (!seen.Add(numericKind))
                {
                    return null;
                }

                tokens.Add(new Token(numericKind, run, null));
                i += run;
                continue;
            }

            // Letters are format specifiers (except a plain 'T' separator); '/', '%' and '\' are culture- or escape-dependent.
            if ((char.IsLetter(ch) && ch != 'T') || char.IsDigit(ch) || ch is '/' or '%' or '\\')
            {
                return null;
            }

            tokens.Add(new Token(TokenKind.Literal, 1, ch.ToString()));
            i++;
        }

        var hasDate = seen.Contains(TokenKind.Year) || seen.Contains(TokenKind.Month) || seen.Contains(TokenKind.Day);
        var hasFullDate = seen.Contains(TokenKind.Year) && seen.Contains(TokenKind.Month) && seen.Contains(TokenKind.Day);
        if (tokens.Count == 0 || (requireDate ? !hasFullDate : hasDate))
        {
            return null;
        }

        return new FixedWidthDateTimeFormat([.. tokens]);
    }

    /// <summary>Parses a date and time. Requires a format created with <c>requireDate: true</c>.</summary>
    public bool TryParse(ReadOnlySpan<char> s, out DateTime value)
    {
        value = default;
        if (!TryParseComponents(s, out var year, out var month, out var day, out var timeTicks)
            || year < 1 || year > 9999 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        value = new DateTime(year, month, day).AddTicks(timeTicks);
        return true;
    }

    /// <summary>Parses a time of day. Requires a format created with <c>requireDate: false</c>.</summary>
    public bool TryParseTimeOfDay(ReadOnlySpan<char> s, out TimeSpan value)
    {
        value = default;
        if (!TryParseComponents(s, out _, out _, out _, out var timeTicks))
        {
            return false;
        }

        value = new TimeSpan(timeTicks);
        return true;
    }

    private bool TryParseComponents(ReadOnlySpan<char> s, out int year, out int month, out int day, out long timeTicks)
    {
        year = month = day = 0;
        timeTicks = 0;
        if (s.Length != _length)
        {
            return false;
        }

        int hour = 0, minute = 0, second = 0;
        long fractionTicks = 0;
        var pos = 0;
        foreach (var token in _tokens)
        {
            if (token.Kind == TokenKind.Literal)
            {
                if (!s.Slice(pos, token.Length).SequenceEqual(token.Literal))
                {
                    return false;
                }
            }
            else
            {
                var number = 0;
                for (var k = pos; k < pos + token.Length; k++)
                {
                    var digit = (uint)(s[k] - '0');
                    if (digit > 9)
                    {
                        return false;
                    }

                    number = (number * 10) + (int)digit;
                }

                switch (token.Kind)
                {
                    case TokenKind.Year: year = number; break;
                    case TokenKind.Month: month = number; break;
                    case TokenKind.Day: day = number; break;
                    case TokenKind.Hour: hour = number; break;
                    case TokenKind.Minute: minute = number; break;
                    case TokenKind.Second: second = number; break;
                    case TokenKind.Fraction:
                        // Same floating point steps as the framework parser, so rounding is identical.
                        double fraction = number;
                        fraction /= Pow10[token.Length];
                        fractionTicks = (long)Math.Round(fraction * TimeSpan.TicksPerSecond);
                        break;
                }
            }

            pos += token.Length;
        }

        if (hour > 23 || minute > 59 || second > 59)
        {
            return false;
        }

        timeTicks = (hour * TimeSpan.TicksPerHour) + (minute * TimeSpan.TicksPerMinute) + (second * TimeSpan.TicksPerSecond) + fractionTicks;
        return true;
    }
}
