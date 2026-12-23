using LogAlyzer.Models;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.IO;
using System.Text;
using System.Threading.Channels;

namespace LogAlyzer.Services.Parsing;

public sealed class LogFileChunkLoader(ILogParser parser)
{
    private const int ReadBufferSize = 64 * 1024;

    // Number of parsed chunks that may be buffered ahead of the consumer.
    private const int MaxPendingChunks = 4;

    private readonly ILogParser _parser = parser ?? throw new ArgumentNullException(nameof(parser));
    private readonly ILogger<LogFileChunkLoader> _logger = AppServices.CreateLogger<LogFileChunkLoader>();

    /// <summary>
    /// Reads and parses the files on a background thread while the caller processes already parsed chunks.
    /// Files are processed sequentially with the same parser instance, so parser state (e.g. context dates) is preserved.
    /// </summary>
    public async IAsyncEnumerable<LogLoadChunk> LoadAsync(
        IReadOnlyList<string> fileNames,
        int chunkSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (fileNames is null)
        {
            throw new ArgumentNullException(nameof(fileNames));
        }

        if (chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (fileNames.Count == 0)
        {
            yield break;
        }

        var channel = Channel.CreateBounded<LogLoadChunk>(new BoundedChannelOptions(MaxPendingChunks)
        {
            SingleReader = true,
            SingleWriter = true
        });

        using var producerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var producer = Task.Run(
            () => ProduceChunksAsync(fileNames, chunkSize, channel.Writer, producerCancellation.Token),
            CancellationToken.None);

        try
        {
            // The producer observes cancellation and completes the channel, so no token is needed here.
            while (await channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out var chunk))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return chunk;
                }
            }

            await producer.ConfigureAwait(false);
        }
        finally
        {
            // Stops the producer if the caller ended the enumeration early.
            producerCancellation.Cancel();
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch
            {
                // Already propagated above or irrelevant because the caller stopped reading.
            }
        }
    }

    private async Task ProduceChunksAsync(
        IReadOnlyList<string> fileNames,
        int chunkSize,
        ChannelWriter<LogLoadChunk> writer,
        CancellationToken cancellationToken)
    {
        try
        {
            for (var fileIndex = 0; fileIndex < fileNames.Count; fileIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ProduceFileChunksAsync(fileNames, fileIndex, chunkSize, writer, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task ProduceFileChunksAsync(
        IReadOnlyList<string> fileNames,
        int fileIndex,
        int chunkSize,
        ChannelWriter<LogLoadChunk> writer,
        CancellationToken cancellationToken)
    {
        var fileName = fileNames[fileIndex];
        var stopwatch = Stopwatch.StartNew();
        var currentChunk = new List<LogFileEntry>(chunkSize);
        long linesRead = 0;
        long parsedLines = 0;
        long detailLines = 0;
        long ignoredLines = 0;
        var chunksReturned = 0;

        _logger.LogInformation(
            "Parsing gestartet: Datei {FileName} ({FileIndex} von {FileCount}), Chunkgröße {ChunkSize}",
            Path.GetFileName(fileName),
            fileIndex + 1,
            fileNames.Count,
            chunkSize);

        // The StreamReader buffers, so the FileStream itself does not need to.
        using var stream = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0, FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: ReadBufferSize);

        LogFileEntry? currentEntry = null;
        List<string>? currentDetail = null;

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            linesRead++;

            if (_parser.TryParse(line, out var entry))
            {
                parsedLines++;
                entry.FileLineNumber = (int)linesRead;
                entry.FileIndex = (ushort)fileIndex;
                if (currentEntry is not null)
                {
                    currentEntry.Detail = currentDetail is { Count: > 0 } ? [.. currentDetail] : [];
                    currentChunk.Add(currentEntry);

                    if (currentChunk.Count >= chunkSize)
                    {
                        await writer.WriteAsync(new LogLoadChunk(currentChunk, fileIndex + 1, fileNames.Count, fileName, linesRead), cancellationToken).ConfigureAwait(false);
                        chunksReturned++;
                        currentChunk = new List<LogFileEntry>(chunkSize);
                    }
                }

                currentEntry = entry;
                currentDetail = null;
            }
            else if (currentEntry is not null)
            {
                detailLines++;
                currentDetail ??= [];
                currentDetail.Add(line);
            }
            else
            {
                ignoredLines++;
            }
        }

        if (currentEntry is not null)
        {
            currentEntry.Detail = currentDetail is { Count: > 0 } ? [.. currentDetail] : [];
            currentChunk.Add(currentEntry);
        }

        if (currentChunk.Count > 0)
        {
            await writer.WriteAsync(new LogLoadChunk(currentChunk, fileIndex + 1, fileNames.Count, fileName, linesRead), cancellationToken).ConfigureAwait(false);
            chunksReturned++;
        }

        stopwatch.Stop();
        _logger.LogInformation(
            "Parsing abgeschlossen: Datei {FileName}, Zeilen {LinesRead}, erkannte Zeilen {ParsedLines}, Detailzeilen {DetailLines}, ignorierte Zeilen {IgnoredLines}, Chunks {ChunksReturned}, Dauer {ElapsedMilliseconds} ms",
            Path.GetFileName(fileName),
            linesRead,
            parsedLines,
            detailLines,
            ignoredLines,
            chunksReturned,
            stopwatch.ElapsedMilliseconds);
    }
}
