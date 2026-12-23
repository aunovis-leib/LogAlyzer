using System;
using System.Linq;
using System.Text.Json;
using LogAlyzer.Models;
using LogAlyzer.Services.LiveIpc;
using Xunit;

namespace LogAlyzer.Tests.Services;

public class LiveLogQueryTests
{
    private static readonly DateTime Start = new(2026, 12, 21, 16, 0, 0);

    // An entry at minute <line> after 16:00, in the QDS format "'source<logger>' => message".
    private static LogFileEntry Entry(int line, LogType type, string source, string message, params string[] detail) => new()
    {
        LineNumber = line,
        FileLineNumber = line * 2,
        Date = Start.AddMinutes(line),
        Type = type,
        Text = $"'{source}<TL.Api.Qds.QdsClient20>'\t=>\t{message}",
        RawLine = "raw line",
        Detail = detail
    };

    private static JsonElement Run(LivePipeRequest request, LogFileEntry[] entries, int? selectedLine = null)
    {
        var source = new LiveLogQuerySource(0, entries, ["Service.log"], ParserProfile.DefaultSourcePattern, selectedLine);
        return JsonSerializer.SerializeToElement(new LiveLogQuery(source, request).Execute(), LiveLogQuery.JsonOptions);
    }

    private static int[] Lines(JsonElement result) =>
        [.. result.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("line").GetInt32())];

    [Fact]
    public void Search_FiltersByLevelSourceAndTime_AndPagesWithTheCursor()
    {
        LogFileEntry[] entries =
        [
            Entry(1, LogType.Error, "Z-Achse", "Connect failed"),
            Entry(2, LogType.Info, "Z-Achse", "Connected"),
            Entry(3, LogType.Error, "Y-Achse", "Connect failed"),
            Entry(4, LogType.Error, "Z-Achse", "Move failed", "   at Axis.Move()", ""),
            Entry(5, LogType.Error, "Z-Achse", "Move failed"),
            Entry(30, LogType.Error, "Z-Achse", "Too late")
        ];
        var request = new LivePipeRequest
        {
            Command = LiveLogQuery.SearchCommand,
            Levels = ["error"],
            Source = "z-achse",
            From = "2026-12-21T16:01:00",
            To = "2026-12-21T16:25:00",
            Limit = 2
        };

        var firstPage = Run(request, entries);

        Assert.Equal(3, firstPage.GetProperty("matchCount").GetInt32());
        Assert.Equal([1, 4], Lines(firstPage));
        Assert.Equal(5, firstPage.GetProperty("nextCursor").GetInt32());

        var first = firstPage.GetProperty("entries")[0];
        Assert.Equal(2, first.GetProperty("fileLine").GetInt32());
        Assert.Equal("2026-12-21T16:01:00.000", first.GetProperty("time").GetString());
        Assert.Equal("Error", first.GetProperty("level").GetString());
        Assert.Equal("Z-Achse", first.GetProperty("source").GetString());
        Assert.Equal("TL.Api.Qds.QdsClient20", first.GetProperty("logger").GetString());
        Assert.Equal("Connect failed", first.GetProperty("message").GetString());
        Assert.False(first.TryGetProperty("rawLine", out _));
        Assert.False(first.TryGetProperty("file", out _));
        Assert.Equal(1, firstPage.GetProperty("entries")[1].GetProperty("detailLines").GetInt32());

        request.Cursor = 5;
        var secondPage = Run(request, entries);

        Assert.Equal([5], Lines(secondPage));
        Assert.Equal(JsonValueKind.Null, secondPage.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    public void Search_KeepsTheAnswerBelowTheSizeLimit()
    {
        var entries = Enumerable.Range(1, 300)
            .Select(line => Entry(line, LogType.Info, "Z-Achse", new string('x', 1000)))
            .ToArray();

        var result = Run(new LivePipeRequest { Command = LiveLogQuery.SearchCommand, Limit = 500 }, entries);

        var returned = Lines(result);
        Assert.InRange(returned.Length, 1, 299);
        Assert.Equal(returned.Length + 1, result.GetProperty("nextCursor").GetInt32());
        Assert.True(result.GetRawText().Length < 20_000);
    }

    [Fact]
    public void Search_FindsAnIdInTheDetailLines_AndLeavesOutNoise()
    {
        LogFileEntry[] entries =
        [
            Entry(1, LogType.Info, "Z-Achse", "Loaded record 1868239771076"),
            Entry(2, LogType.Error, "Z-Achse", "Save failed", "   at Records.Save(1868239771076)"),
            Entry(3, LogType.Info, "Host", "AutofacPluginLoader: No trusted key found for 1868239771076"),
            Entry(4, LogType.Info, "Z-Achse", "Loaded record 42")
        ];

        var result = Run(new LivePipeRequest
        {
            Command = LiveLogQuery.SearchCommand,
            Query = "1868239771076",
            Exclude = ["AutofacPluginLoader.*No trusted key found"]
        }, entries);

        Assert.Equal([1, 2], Lines(result));
    }

    [Fact]
    public void Summarize_GroupsMessagesThatDifferOnlyInNumbersGuidsAndThumbprints()
    {
        LogFileEntry[] entries =
        [
            Entry(1, LogType.Error, "Z-Achse", "Timeout after 500 ms for image 3f2504e0-4f89-11d3-9a0c-0305e82c3301"),
            Entry(2, LogType.Error, "Y-Achse", "Timeout after 750 ms for image 6f9619ff-8b86-d011-b42d-00c04fc964ff"),
            Entry(3, LogType.Warning, "Z-Achse", "Certificate 0123456789ABCDEF0123456789ABCDEF01234567 expires"),
            Entry(4, LogType.Info, "Z-Achse", "ok"),
            Entry(5, LogType.Error, "Z-Achse", "Disk full")
        ];

        var result = Run(new LivePipeRequest { Command = LiveLogQuery.SummarizeCommand }, entries);

        Assert.Equal("2026-12-21T16:01:00.000", result.GetProperty("from").GetString());
        Assert.Equal("2026-12-21T16:05:00.000", result.GetProperty("to").GetString());
        Assert.Equal(3, result.GetProperty("levels").GetProperty("Error").GetInt32());
        Assert.Equal(1, result.GetProperty("levels").GetProperty("Info").GetInt32());

        var timeout = result.GetProperty("topErrors")[0];
        Assert.Equal("Timeout after <n> ms for image <guid>", timeout.GetProperty("message").GetString());
        Assert.Equal(2, timeout.GetProperty("count").GetInt32());
        Assert.Equal("2026-12-21T16:02:00.000", timeout.GetProperty("last").GetString());
        Assert.Equal(1, timeout.GetProperty("exampleLine").GetInt32());
        Assert.Equal("Certificate <hex> expires", result.GetProperty("topWarnings")[0].GetProperty("message").GetString());

        var bySource = Run(new LivePipeRequest { Command = LiveLogQuery.SummarizeCommand, GroupBySource = true }, entries);
        Assert.Equal(3, bySource.GetProperty("distinctErrorMessages").GetInt32());
    }

    [Fact]
    public void Context_ReturnsTheNeighboursOfAnEntry_OrOfTheSelectedOne_OptionallyOfTheSameSource()
    {
        var entries = Enumerable.Range(1, 7)
            .Select(line => Entry(line, LogType.Info, line % 2 == 0 ? "Y-Achse" : "Z-Achse", "step"))
            .ToArray();
        var request = new LivePipeRequest { Command = LiveLogQuery.ContextCommand, LineNumber = 4, Before = 1, After = 1 };

        Assert.Equal([3, 4, 5], Lines(Run(request, entries)));

        request.SameSource = true;
        Assert.Equal([2, 4, 6], Lines(Run(request, entries)));

        var selected = new LivePipeRequest { Command = LiveLogQuery.ContextCommand, Before = 1, After = 1 };
        Assert.Equal([1, 2, 3], Lines(Run(selected, entries, selectedLine: 2)));
    }

    [Fact]
    public void Query_RejectsAnUnknownLevel_AndATimeWithoutADate()
    {
        var entries = new[] { Entry(1, LogType.Info, "Z-Achse", "ok") };

        Assert.Throws<ArgumentException>(() => Run(new LivePipeRequest { Command = LiveLogQuery.SearchCommand, Levels = ["Fatal"] }, entries));
        Assert.Throws<ArgumentException>(() => Run(new LivePipeRequest { Command = LiveLogQuery.SearchCommand, From = "16:10" }, entries));
    }
}
