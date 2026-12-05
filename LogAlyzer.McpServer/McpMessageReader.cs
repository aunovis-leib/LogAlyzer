using System.Text;

namespace LogAlyzer.McpServer;

/// <summary>
/// Reads JSON-RPC messages from the server's standard input. MCP clients send one message per
/// line. Messages with a Content-Length header in front, which this server used to expect, are
/// still read. <see cref="Framing"/> tells which of the two the last message used.
/// </summary>
public sealed class McpMessageReader(Stream input)
{
    private const string ContentLengthHeader = "Content-Length:";

    private readonly Stream _input = input ?? throw new ArgumentNullException(nameof(input));

    public McpMessageFraming Framing { get; private set; } = McpMessageFraming.NewlineDelimited;

    /// <summary>
    /// Reads the next message. Returns false at the end of the input or when a Content-Length
    /// header is invalid.
    /// </summary>
    public bool TryReadMessage(out string payload)
    {
        payload = string.Empty;

        string? line;
        do
        {
            line = ReadLine();
            if (line is null)
            {
                return false;
            }
        }
        while (line.Length == 0);

        // A header never starts like a JSON object or array.
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            Framing = McpMessageFraming.NewlineDelimited;
            payload = line;
            return true;
        }

        var contentLength = 0;
        while (line.Length > 0)
        {
            if (line.StartsWith(ContentLengthHeader, StringComparison.OrdinalIgnoreCase))
            {
                var value = line[ContentLengthHeader.Length..].Trim();
                if (!int.TryParse(value, out contentLength) || contentLength <= 0)
                {
                    return false;
                }
            }

            line = ReadLine();
            if (line is null)
            {
                return false;
            }
        }

        if (contentLength <= 0)
        {
            return false;
        }

        var buffer = new byte[contentLength];
        var totalRead = 0;
        while (totalRead < contentLength)
        {
            var read = _input.Read(buffer, totalRead, contentLength - totalRead);
            if (read == 0)
            {
                return false;
            }

            totalRead += read;
        }

        Framing = McpMessageFraming.ContentLength;
        payload = Encoding.UTF8.GetString(buffer);
        return true;
    }

    private string? ReadLine()
    {
        var bytes = new List<byte>();

        while (true)
        {
            var value = _input.ReadByte();
            if (value < 0)
            {
                return bytes.Count == 0 ? null : Decode(bytes);
            }

            if (value == '\n')
            {
                return Decode(bytes);
            }

            bytes.Add((byte)value);
        }
    }

    private static string Decode(List<byte> bytes)
        => Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\r');
}
