using LogAlyzer.Models;
using LogAlyzer.Services.Parsing;
using Xunit;

namespace LogAlyzer.Tests.Parsing;

public class LogFileChunkLoaderTests
{
    [Fact]
    public async Task LoadAsync_SplitsIntoChunks_AndKeepsDetailLines()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(tempFile,
            [
                "01.01.2025 10:00:00.000|Info|Start",
                "detail-1",
                "01.01.2025 10:01:00.000|Error|Boom",
                "detail-2",
                "detail-3",
                "01.01.2025 10:02:00.000|Debug|Done"
            ], TestContext.Current.CancellationToken);

            var loader = new LogFileChunkLoader(new LegacyLogParser());
            var chunks = new List<LogLoadChunk>();

            await foreach (var chunk in loader.LoadAsync([tempFile], 2, TestContext.Current.CancellationToken))
            {
                chunks.Add(chunk);
            }

            Assert.Equal(2, chunks.Count);
            Assert.Equal(2, chunks[0].Entries.Count);
            Assert.Single(chunks[1].Entries);

            var first = chunks[0].Entries[0];
            Assert.Equal(LogType.Info, first.Type);
            Assert.Single(first.Detail);
            Assert.Equal("detail-1", first.Detail[0]);

            var second = chunks[0].Entries[1];
            Assert.Equal(LogType.Error, second.Type);
            Assert.Equal(2, second.Detail.Length);

            var third = chunks[1].Entries[0];
            Assert.Equal(LogType.Debug, third.Type);
            Assert.Empty(third.Detail);

            // The line in the file, past the detail lines.
            Assert.Equal([1, 3, 6], new[] { first, second, third }.Select(entry => entry.FileLineNumber));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task LoadAsync_ThrowsOnCancellation()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var lines = Enumerable.Range(0, 5000)
                .Select(i => $"01.01.2025 10:00:{i % 60:00}.000|Info|Row-{i}")
                .ToArray();
            await File.WriteAllLinesAsync(tempFile, lines, TestContext.Current.CancellationToken);

            var loader = new LogFileChunkLoader(new LegacyLogParser());
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in loader.LoadAsync([tempFile], 256, cts.Token))
                {
                }
            });
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task LoadAsync_StopsReadingAndReleasesFile_WhenEnumerationEndsEarly()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var lines = Enumerable.Range(0, 20000)
                .Select(i => $"01.01.2025 10:00:{i % 60:00}.000|Info|Row-{i}")
                .ToArray();
            await File.WriteAllLinesAsync(tempFile, lines, TestContext.Current.CancellationToken);

            var loader = new LogFileChunkLoader(new LegacyLogParser());
            await foreach (var chunk in loader.LoadAsync([tempFile], 10, TestContext.Current.CancellationToken))
            {
                Assert.Equal(10, chunk.Entries.Count);
                break;
            }

            // Fails with a sharing violation if the background reader still holds the file open.
            File.Delete(tempFile);
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task LoadAsync_PropagatesReadErrors()
    {
        var missingFile = Path.Combine(Path.GetTempPath(), "LogAlyzer-missing-" + Guid.NewGuid() + ".log");
        var loader = new LogFileChunkLoader(new LegacyLogParser());

        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
        {
            await foreach (var _ in loader.LoadAsync([missingFile], 10, TestContext.Current.CancellationToken))
            {
            }
        });
    }

    [Fact]
    public async Task LoadAsync_TwoFilesWithDifferentDates_AllEntriesKeepCorrectDate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "LogAlyzerTests", "TwoFilesDifferentDates_" + Guid.NewGuid());
        Directory.CreateDirectory(tempDir);

        var file1 = Path.Combine(tempDir, "first.log");
        var file2 = Path.Combine(tempDir, "second.log");

        try
        {
            await File.WriteAllLinesAsync(file1,
            [
                "22.04.2026 10:00:00.000|Info|first-1",
                "22.04.2026 10:01:00.000|Warning|first-2"
            ], TestContext.Current.CancellationToken);

            await File.WriteAllLinesAsync(file2,
            [
                "23.04.2026 11:00:00.000|Error|second-1",
                "23.04.2026 11:01:00.000|Debug|second-2"
            ], TestContext.Current.CancellationToken);

            var loader = new LogFileChunkLoader(new LegacyLogParser());
            var entries = new List<LogFileEntry>();

            await foreach (var chunk in loader.LoadAsync([file1, file2], 10, TestContext.Current.CancellationToken))
            {
                entries.AddRange(chunk.Entries);
            }

            Assert.Equal(4, entries.Count);

            Assert.Equal(new DateTime(2026, 4, 22, 10, 0, 0, 0), entries[0].Date);
            Assert.Equal(new DateTime(2026, 4, 22, 10, 1, 0, 0), entries[1].Date);
            Assert.Equal(new DateTime(2026, 4, 23, 11, 0, 0, 0), entries[2].Date);
            Assert.Equal(new DateTime(2026, 4, 23, 11, 1, 0, 0), entries[3].Date);

            Assert.All(entries.Take(2), e => Assert.Equal(new DateTime(2026, 4, 22), e.Date.Date));
            Assert.All(entries.Skip(2), e => Assert.Equal(new DateTime(2026, 4, 23), e.Date.Date));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }
}
