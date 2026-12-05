using System.Text;

namespace LogAlyzer.McpServer;

/// <summary>
/// Writes JSON-RPC messages to the server's standard output, framed as <see cref="Framing"/>
/// says. Set it to the framing the client sends with, so that the client can read the replies.
/// </summary>
public sealed class McpMessageWriter(Stream output)
{
    private readonly StreamWriter _writer = new(
        output ?? throw new ArgumentNullException(nameof(output)),
        new UTF8Encoding(false));

    public McpMessageFraming Framing { get; set; } = McpMessageFraming.NewlineDelimited;

    public void WriteMessage(string json)
    {
        if (Framing == McpMessageFraming.ContentLength)
        {
            _writer.Write($"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n");
            _writer.Write(json);
        }
        else
        {
            // System.Text.Json escapes line breaks inside strings, so a message written
            // without indentation is a single line.
            _writer.Write(json);
            _writer.Write('\n');
        }

        _writer.Flush();
    }
}
