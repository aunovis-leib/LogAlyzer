using System.IO;
using System.Text;
using LogAlyzer.McpServer;
using Xunit;

namespace LogAlyzer.Tests.McpServer;

public class McpMessageWriterTests
{
    [Fact]
    public void WriteMessage_NewlineDelimited_WritesOneLineWithoutBom()
    {
        var output = new MemoryStream();
        var writer = new McpMessageWriter(output);

        writer.WriteMessage("{\"id\":1}");

        Assert.Equal("{\"id\":1}\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public void WriteMessage_ContentLength_WritesHeaderWithUtf8ByteCount()
    {
        var output = new MemoryStream();
        var writer = new McpMessageWriter(output) { Framing = McpMessageFraming.ContentLength };
        const string json = "{\"text\":\"Störung\"}";

        writer.WriteMessage(json);

        Assert.Equal(
            $"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}",
            Encoding.UTF8.GetString(output.ToArray()));
    }
}
