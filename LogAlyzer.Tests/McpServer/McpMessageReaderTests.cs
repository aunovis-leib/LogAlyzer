using System.IO;
using System.Text;
using LogAlyzer.McpServer;
using Xunit;

namespace LogAlyzer.Tests.McpServer;

public class McpMessageReaderTests
{
    private static McpMessageReader CreateReader(string input)
        => new(new MemoryStream(new UTF8Encoding(false).GetBytes(input)));

    [Fact]
    public void TryReadMessage_OneMessagePerLine_ReadsEachLine()
    {
        var reader = CreateReader("{\"id\":1}\n{\"id\":2}\r\n");

        Assert.True(reader.TryReadMessage(out var first));
        Assert.Equal("{\"id\":1}", first);
        Assert.Equal(McpMessageFraming.NewlineDelimited, reader.Framing);
        Assert.True(reader.TryReadMessage(out var second));
        Assert.Equal("{\"id\":2}", second);
        Assert.False(reader.TryReadMessage(out _));
    }

    [Fact]
    public void TryReadMessage_LineWithNonAsciiText_DecodesUtf8()
    {
        const string json = "{\"filePath\":\"D:\\\\Logs\\\\Störung.log\"}";
        var reader = CreateReader(json + "\n");

        Assert.True(reader.TryReadMessage(out var payload));
        Assert.Equal(json, payload);
    }

    [Fact]
    public void TryReadMessage_ContentLengthHeader_ReadsBodyOfThatByteCount()
    {
        const string json = "{\"text\":\"Störung\"}";
        var reader = CreateReader($"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}");

        Assert.True(reader.TryReadMessage(out var payload));
        Assert.Equal(json, payload);
        Assert.Equal(McpMessageFraming.ContentLength, reader.Framing);
        Assert.False(reader.TryReadMessage(out _));
    }

    [Fact]
    public void TryReadMessage_FramingChangesBetweenMessages_TellsFramingOfEach()
    {
        const string json = "{\"id\":1}";
        var reader = CreateReader($"Content-Length: {json.Length}\r\n\r\n{json}{{\"id\":2}}\n");

        Assert.True(reader.TryReadMessage(out var first));
        Assert.Equal(json, first);
        Assert.Equal(McpMessageFraming.ContentLength, reader.Framing);
        Assert.True(reader.TryReadMessage(out var second));
        Assert.Equal("{\"id\":2}", second);
        Assert.Equal(McpMessageFraming.NewlineDelimited, reader.Framing);
    }

    [Fact]
    public void TryReadMessage_InputEndsInsideBody_ReturnsFalse()
    {
        var reader = CreateReader("Content-Length: 100\r\n\r\n{\"id\":1}");

        Assert.False(reader.TryReadMessage(out _));
    }
}
