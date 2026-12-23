using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LogAlyzer.Models;

namespace LogAlyzer.Services.LiveIpc;

/// <summary>The entries of a list at the time of a live tool request, in load order.</summary>
public sealed record LiveLogQuerySource(
    int ListIndex,
    IReadOnlyList<LogFileEntry> Entries,
    IReadOnlyList<string> Files,
    string? SourcePattern,
    int? SelectedLineNumber);

/// <summary>
/// Search, summary and context of the entries of a list for the live MCP tools. Runs on a copy of
/// the entries, off the UI thread, and keeps each answer below <see cref="MaxResponseChars"/>.
/// </summary>
public sealed class LiveLogQuery
{
    public const string SearchCommand = "search_entries";
    public const string SummarizeCommand = "summarize_entries";
    public const string ContextCommand = "get_entry_context";

    // The MCP server puts the answer into another JSON string, which adds escapes: stays below ~20 KB.
    private const int MaxResponseChars = 16_000;
    private const int MaxFieldChars = 2_000;
    private const int MaxTemplateChars = 300;
    private const int MaxDetailLines = 30;

    private static readonly string[] AllFields =
        ["line", "fileLine", "file", "time", "level", "source", "logger", "message", "text", "detail", "detailLines", "rawLine"];

    private static readonly string[] DefaultFields =
        ["line", "fileLine", "file", "time", "level", "source", "logger", "message", "detailLines"];

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    // GUIDs, long hex strings (certificate thumbprints) and any other number.
    private static readonly Regex VariablePartsRegex = new(
        @"(?<guid>\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b)|(?<hex>\b[0-9a-fA-F]{32,}\b)|\d+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The JSON options of the live pipe: levels as names, and quotes, '&lt;' and umlauts unescaped,
    /// which keeps the answers short and readable.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly LiveLogQuerySource _source;
    private readonly LivePipeRequest _request;
    private readonly Regex? _sourceRegex;
    private readonly string[] _fields;
    private readonly Func<string, bool>? _queryMatch;
    private readonly HashSet<LogType>? _levels;
    private readonly DateTime? _from;
    private readonly DateTime? _to;
    private readonly Regex[] _exclude;
    private int _responseChars;

    public LiveLogQuery(LiveLogQuerySource source, LivePipeRequest request)
    {
        _source = source;
        _request = request;
        _sourceRegex = string.IsNullOrWhiteSpace(source.SourcePattern)
            ? null
            : CreateRegex(source.SourcePattern, "the source pattern of the parser profile");

        _fields = request.Fields is { Length: > 0 } fields ? fields : DefaultFields;
        var unknownField = Array.Find(_fields, field => !AllFields.Contains(field));
        if (unknownField is not null)
        {
            throw new ArgumentException($"Unknown field '{unknownField}'. Fields: {string.Join(", ", AllFields)}.");
        }

        if (!string.IsNullOrEmpty(request.Query))
        {
            var query = request.Query;
            _queryMatch = request.Regex == true
                ? CreateRegex(query, "query").IsMatch
                : text => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        _levels = request.Levels is { Length: > 0 } levels ? [.. levels.Select(ParseLevel)] : null;
        _from = ParseTime(request.From, "from");
        _to = ParseTime(request.To, "to");
        _exclude = [.. (request.Exclude ?? []).Where(pattern => !string.IsNullOrWhiteSpace(pattern)).Select(pattern => CreateRegex(pattern, "exclude"))];
    }

    public static bool Handles(string command) => command is SearchCommand or SummarizeCommand or ContextCommand;

    public object Execute() => _request.Command switch
    {
        SearchCommand => Search(),
        SummarizeCommand => Summarize(),
        ContextCommand => Context(),
        _ => throw new InvalidOperationException($"Unknown command: {_request.Command}")
    };

    /// <summary>The entries with the requested fields, as many as fit into one answer.</summary>
    public List<Dictionary<string, object>> FormatWithinLimit(IEnumerable<LogFileEntry> entries)
    {
        var items = new List<Dictionary<string, object>>();
        foreach (var entry in entries)
        {
            var item = Format(entry);
            if (!Fits(item))
            {
                break;
            }

            items.Add(item);
        }

        return items;
    }

    private object Search()
    {
        var entries = _source.Entries;
        var limit = Math.Clamp(_request.Limit ?? 50, 1, 500);
        var items = new List<Dictionary<string, object>>();
        int? nextCursor = null;
        var matchCount = 0;

        for (var i = IndexAtOrAfter(_request.Cursor ?? 1); i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!Matches(entry))
            {
                continue;
            }

            matchCount++;
            if (nextCursor is not null)
            {
                continue;
            }

            var item = Format(entry);
            if (items.Count >= limit || !Fits(item))
            {
                nextCursor = entry.LineNumber;
                continue;
            }

            items.Add(item);
        }

        return new
        {
            listIndex = _source.ListIndex,
            entryCount = entries.Count,
            matchCount,
            returnedCount = items.Count,
            nextCursor,
            entries = items
        };
    }

    private object Summarize()
    {
        var top = Math.Clamp(_request.Top ?? 15, 1, 50);
        var groupBySource = _request.GroupBySource == true;
        var levelCounts = new SortedDictionary<LogType, int>();
        var groups = new Dictionary<(LogType Level, string? Source, string Message), MessageGroup>();
        DateTime? first = null;
        DateTime? last = null;
        var matchCount = 0;

        foreach (var entry in _source.Entries)
        {
            if (!Matches(entry))
            {
                continue;
            }

            matchCount++;
            if (first is null || entry.Date < first) first = entry.Date;
            if (last is null || entry.Date > last) last = entry.Date;
            levelCounts[entry.Type] = levelCounts.GetValueOrDefault(entry.Type) + 1;

            if (entry.Type is not (LogType.Error or LogType.Warning))
            {
                continue;
            }

            var (source, _, message) = Split(entry.Text);
            var key = (entry.Type, groupBySource ? source : null, Normalize(message));
            if (!groups.TryGetValue(key, out var group))
            {
                groups[key] = group = new MessageGroup(entry);
            }

            group.Add(entry);
        }

        return new
        {
            listIndex = _source.ListIndex,
            entryCount = _source.Entries.Count,
            matchCount,
            from = first is { } from ? FormatTime(from) : null,
            to = last is { } to ? FormatTime(to) : null,
            levels = levelCounts.ToDictionary(pair => pair.Key.ToString(), pair => pair.Value),
            distinctErrorMessages = groups.Keys.Count(key => key.Level == LogType.Error),
            distinctWarningMessages = groups.Keys.Count(key => key.Level == LogType.Warning),
            topErrors = TopMessages(groups, LogType.Error, top),
            topWarnings = TopMessages(groups, LogType.Warning, top)
        };
    }

    private List<Dictionary<string, object>> TopMessages(
        Dictionary<(LogType Level, string? Source, string Message), MessageGroup> groups,
        LogType level,
        int top)
    {
        var items = new List<Dictionary<string, object>>();
        foreach (var (key, group) in groups.Where(pair => pair.Key.Level == level).OrderByDescending(pair => pair.Value.Count).Take(top))
        {
            var item = new Dictionary<string, object> { ["message"] = Clip(key.Message, MaxTemplateChars) };
            if (key.Source is not null)
            {
                item["source"] = key.Source;
            }

            item["count"] = group.Count;
            item["first"] = FormatTime(group.First);
            item["last"] = FormatTime(group.Last);
            item["exampleLine"] = group.ExampleLine;
            if (!Fits(item))
            {
                break;
            }

            items.Add(item);
        }

        return items;
    }

    private object Context()
    {
        var entries = _source.Entries;
        var line = _request.LineNumber ?? _source.SelectedLineNumber
            ?? throw new InvalidOperationException("No lineNumber was given and no entry is selected in the list.");
        var anchor = IndexAtOrAfter(line);
        if (anchor >= entries.Count || entries[anchor].LineNumber != line)
        {
            throw new InvalidOperationException($"Line {line} is not loaded in list {_source.ListIndex}.");
        }

        var before = Math.Clamp(_request.Before ?? 10, 0, 200);
        var after = Math.Clamp(_request.After ?? 10, 0, 200);
        var anchorSource = Split(entries[anchor].Text).Source;
        bool Include(LogFileEntry entry) =>
            Matches(entry) && (_request.SameSource != true || Split(entry.Text).Source == anchorSource);

        var indices = new List<int> { anchor };
        for (int i = anchor - 1, found = 0; i >= 0 && found < before; i--)
        {
            if (Include(entries[i])) { indices.Add(i); found++; }
        }

        for (int i = anchor + 1, found = 0; i < entries.Count && found < after; i++)
        {
            if (Include(entries[i])) { indices.Add(i); found++; }
        }

        // Nearest first, so that the size limit drops the far ends.
        var kept = new List<(int Index, Dictionary<string, object> Item)>();
        foreach (var i in indices.OrderBy(i => Math.Abs(i - anchor)))
        {
            var item = Format(entries[i]);
            if (!Fits(item))
            {
                break;
            }

            kept.Add((i, item));
        }

        return new
        {
            listIndex = _source.ListIndex,
            line,
            truncated = kept.Count < indices.Count,
            entries = kept.OrderBy(pair => pair.Index).Select(pair => pair.Item).ToList()
        };
    }

    private bool Matches(LogFileEntry entry)
    {
        if (_levels is not null && !_levels.Contains(entry.Type)) return false;

        // A missing bound compares false.
        if (entry.Date < _from || entry.Date > _to) return false;

        if (!string.IsNullOrEmpty(_request.Source) || !string.IsNullOrEmpty(_request.Logger))
        {
            var (source, logger, _) = Split(entry.Text);
            if (!ContainsIgnoreCase(source, _request.Source) || !ContainsIgnoreCase(logger, _request.Logger)) return false;
        }

        if (_queryMatch is not null && !_queryMatch(entry.Text) && !entry.Detail.Any(_queryMatch)) return false;

        return !_exclude.Any(regex => regex.IsMatch(entry.Text));
    }

    private Dictionary<string, object> Format(LogFileEntry entry)
    {
        var item = new Dictionary<string, object>();
        (string? Source, string? Logger, string Message)? split = null;

        // Without the blank lines that separate entries in the file and end up in the detail.
        var detailLength = entry.Detail.Length;
        while (detailLength > 0 && string.IsNullOrWhiteSpace(entry.Detail[detailLength - 1]))
        {
            detailLength--;
        }

        foreach (var field in _fields)
        {
            object? value = field switch
            {
                "line" => entry.LineNumber,
                "fileLine" => entry.FileLineNumber > 0 ? entry.FileLineNumber : null,
                "file" => _source.Files.Count > 1 && entry.FileIndex < _source.Files.Count
                    ? Path.GetFileName(_source.Files[entry.FileIndex])
                    : null,
                "time" => FormatTime(entry.Date),
                "level" => entry.Type.ToString(),
                "source" => (split ??= Split(entry.Text)).Source,
                "logger" => (split ??= Split(entry.Text)).Logger,
                "message" => Clip((split ??= Split(entry.Text)).Message, MaxFieldChars),
                "text" => Clip(entry.Text, MaxFieldChars),
                "detail" => detailLength > 0 ? ClipDetail(entry.Detail[..detailLength]) : null,
                "detailLines" => detailLength > 0 ? detailLength : null,
                "rawLine" => Clip(entry.RawLine, MaxFieldChars),
                _ => null
            };

            if (value is not null)
            {
                item[field] = value;
            }
        }

        return item;
    }

    // Counts the item into the answer if it fits; the first item of an answer always does.
    private bool Fits(object item)
    {
        var size = JsonSerializer.Serialize(item, JsonOptions).Length;
        if (_responseChars > 0 && _responseChars + size > MaxResponseChars)
        {
            return false;
        }

        _responseChars += size;
        return true;
    }

    // Line numbers ascend in load order.
    private int IndexAtOrAfter(int lineNumber)
    {
        var index = 0;
        while (index < _source.Entries.Count && _source.Entries[index].LineNumber < lineNumber)
        {
            index++;
        }

        return index;
    }

    private (string? Source, string? Logger, string Message) Split(string text)
    {
        var match = _sourceRegex?.Match(text);
        if (match is not { Success: true })
        {
            return (null, null, text);
        }

        return (GroupValue(match, "source"), GroupValue(match, "logger"), GroupValue(match, "message") ?? text);
    }

    private static string? GroupValue(Match match, string name) =>
        match.Groups[name] is { Success: true, Length: > 0 } group ? group.Value.Trim() : null;

    /// <summary>Replaces GUIDs, thumbprints and numbers, so that messages that differ only in them group together.</summary>
    internal static string Normalize(string message) =>
        VariablePartsRegex.Replace(message, match =>
            match.Groups["guid"].Success ? "<guid>" : match.Groups["hex"].Success ? "<hex>" : "<n>");

    private static bool ContainsIgnoreCase(string? value, string? part) =>
        string.IsNullOrEmpty(part) || (value?.Contains(part, StringComparison.OrdinalIgnoreCase) ?? false);

    private static string FormatTime(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string Clip(string text, int maxChars) =>
        text.Length <= maxChars ? text : $"{text[..maxChars]}… (+{text.Length - maxChars} chars)";

    private static string[] ClipDetail(string[] detail) =>
        detail.Length <= MaxDetailLines
            ? [.. detail.Select(line => Clip(line, MaxFieldChars))]
            : [.. detail.Take(MaxDetailLines).Select(line => Clip(line, MaxFieldChars)), $"… (+{detail.Length - MaxDetailLines} lines)"];

    private static LogType ParseLevel(string level) =>
        Enum.TryParse<LogType>(level, ignoreCase: true, out var type) && type != LogType.All
            ? type
            : throw new ArgumentException($"Unknown level '{level}'. Levels: Error, Warning, Info, Debug.");

    private static DateTime? ParseTime(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Without NoCurrentDateDefault a time without a date would fall on today; with it, on 1 January 0001.
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var time)
            || time.Date == DateTime.MinValue.Date)
        {
            throw new ArgumentException($"'{name}' needs a date and a time, e.g. 2026-12-21T16:10:00.");
        }

        return time;
    }

    private static Regex CreateRegex(string pattern, string name)
    {
        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Invalid regex in {name}: {ex.Message}");
        }
    }

    private sealed class MessageGroup(LogFileEntry first)
    {
        public int ExampleLine { get; } = first.LineNumber;
        public int Count { get; private set; }
        public DateTime First { get; private set; } = first.Date;
        public DateTime Last { get; private set; } = first.Date;

        public void Add(LogFileEntry entry)
        {
            Count++;
            if (entry.Date < First) First = entry.Date;
            if (entry.Date > Last) Last = entry.Date;
        }
    }
}
