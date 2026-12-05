namespace LogAlyzer.McpServer;

/// <summary>
/// How JSON-RPC messages are separated from each other on standard input and output.
/// </summary>
public enum McpMessageFraming
{
    /// <summary>
    /// One message per line, as the MCP stdio transport specifies.
    /// </summary>
    NewlineDelimited,

    /// <summary>
    /// A Content-Length header and a blank line before each message, as in the Language Server Protocol.
    /// </summary>
    ContentLength
}
