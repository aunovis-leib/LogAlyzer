using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO.Pipes;
using System.Globalization;
using System.Text.Encodings.Web;
using LogAlyzer.McpServer;
using LogAlyzer.Models;
using LogAlyzer.Services;
using LogAlyzer.Services.Parsing;

var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,

    // The default escapes every quote of the JSON text inside the result as \u0022.
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

var reader = new McpMessageReader(Console.OpenStandardInput());
var writer = new McpMessageWriter(Console.OpenStandardOutput());

while (reader.TryReadMessage(out var payload))
{
    writer.Framing = reader.Framing;

    JsonNode? message;
    try
    {
        message = JsonNode.Parse(payload);
    }
    catch
    {
        continue;
    }

    if (message is not JsonObject jsonMessage)
    {
        continue;
    }

    var method = jsonMessage["method"]?.GetValue<string>();
    var id = jsonMessage["id"];

    if (string.IsNullOrWhiteSpace(method) || id is null)
    {
        continue;
    }

    switch (method)
    {
        case "initialize":
            WriteResult(writer, id, new
            {
                protocolVersion = "2024-11-05",
                capabilities = new
                {
                    tools = new
                    {
                        listChanged = false
                    }
                },
                serverInfo = new
                {
                    name = "logalyzer-mcp-server",
                    version = "0.3.0"
                }
            }, jsonOptions);
            break;

        case "tools/list":
            WriteResult(writer, id, new
            {
                tools = new object[]
                {
                    new
                    {
                        name = "list_parser_profiles",
                        description = "Lists the parser profiles configured in the LogAlyzer tool.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new { },
                            required = Array.Empty<string>()
                        }
                    },
                    new
                    {
                        name = "get_parsed_log_lines",
                        description = "Parses a log file using the LogAlyzer parser tooling and returns the already parsed log lines.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                filePath = new
                                {
                                    type = "string",
                                    description = "Absolute path to the log file to parse."
                                },
                                profileName = new
                                {
                                    type = "string",
                                    description = "Optional parser profile name. If omitted, the legacy parser is used."
                                },
                                maxEntries = new
                                {
                                    type = "integer",
                                    description = "Optional maximum number of parsed entries to return (default 1000)."
                                }
                            },
                            required = new[] { "filePath" }
                        }
                    },
                    new
                    {
                        name = "get_live_loaded_log_lines",
                        description = "Reads currently loaded parsed log lines from the running LogAlyzer app via named pipe, whole entries in the order the list shows them, without paging. For large logs use search_live_entries.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                maxEntriesPerList = new
                                {
                                    type = "integer",
                                    description = "Optional maximum entries returned per list (default 500)."
                                },
                                maxTotalEntries = new
                                {
                                    type = "integer",
                                    description = "Optional maximum total entries returned (default 5000)."
                                },
                                pipeName = new
                                {
                                    type = "string",
                                    description = "Optional pipe name. Default is 'LogAlyzer.LiveTools'."
                                }
                            },
                            required = Array.Empty<string>()
                        }
                    },
                    new
                    {
                        name = "get_live_open_files",
                        description = "Reads currently open/loaded log files from the running LogAlyzer app via named pipe.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                pipeName = new
                                {
                                    type = "string",
                                    description = "Optional pipe name. Default is 'LogAlyzer.LiveTools'."
                                }
                            },
                            required = Array.Empty<string>()
                        }
                    },
                    new
                    {
                        name = "get_live_selected_entry",
                        description = "Reads the currently selected log entry from the running LogAlyzer app via named pipe. 'selections' lists the entries selected in each list (multi-selection, at most 100 per list).",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                pipeName = new
                                {
                                    type = "string",
                                    description = "Optional pipe name. Default is 'LogAlyzer.LiveTools'."
                                }
                            },
                            required = Array.Empty<string>()
                        }
                    },
                    new
                    {
                        name = "select_live_entry",
                        description = "Prepares action support by selecting an entry in the running LogAlyzer app (listIndex + lineNumber).",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                listIndex = new
                                {
                                    type = "integer",
                                    description = "Zero-based list index."
                                },
                                lineNumber = new
                                {
                                    type = "integer",
                                    description = "Line number of the loaded entry in that list."
                                },
                                pipeName = new
                                {
                                    type = "string",
                                    description = "Optional pipe name. Default is 'LogAlyzer.LiveTools'."
                                }
                            },
                            required = new[] { "listIndex", "lineNumber" }
                        }
                    },
                    new
                    {
                        name = "load_live_files",
                        description = "Loads one or more files into a target list in the running LogAlyzer app. Several files, e.g. the rotated archives 'Service.log-YYYYMMDD-HHMMSS.log' of a time range in chronological order, are loaded into the list together; the field 'file' of the search results then tells them apart.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                listIndex = new
                                {
                                    type = "integer",
                                    description = "Zero-based list index to load files into."
                                },
                                filePaths = new
                                {
                                    type = "array",
                                    description = "Absolute log file paths to load.",
                                    items = new
                                    {
                                        type = "string"
                                    }
                                },
                                pipeName = new
                                {
                                    type = "string",
                                    description = "Optional pipe name. Default is 'LogAlyzer.LiveTools'."
                                }
                            },
                            required = new[] { "listIndex", "filePaths" }
                        }
                    },
                    new
                    {
                        name = "set_live_filter_text",
                        description = "Sets the filter text of a log list in the running LogAlyzer app.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                listIndex = new
                                {
                                    type = "integer",
                                    description = "Zero-based list index whose filter text should be set."
                                },
                                filterText = new
                                {
                                    type = "string",
                                    description = "Filter text to apply. Empty string clears the filter."
                                },
                                pipeName = new
                                {
                                    type = "string",
                                    description = "Optional pipe name. Default is 'LogAlyzer.LiveTools'."
                                }
                            },
                            required = new[] { "listIndex", "filterText" }
                        }
                    },
                    new
                    {
                        name = "set_live_time_filter",
                        description = "Sets the date/time range filter of a log list in the running LogAlyzer app. Combined with get_live_loaded_log_lines, this returns only entries within the given range instead of all loaded entries.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = new
                            {
                                listIndex = new
                                {
                                    type = "integer",
                                    description = "Zero-based list index whose time filter should be set."
                                },
                                fromDate = new
                                {
                                    type = "string",
                                    description = "Optional inclusive start date, e.g. '2026-08-03'. Omit or null to clear."
                                },
                                toDate = new
                                {
                                    type = "string",
                                    description = "Optional inclusive end date, e.g. '2026-08-03'. Omit or null to clear."
                                },
                                fromTime = new
                                {
                                    type = "string",
                                    description = "Optional inclusive start time of day, e.g. '05:40:00'. Omit or null to clear."
                                },
                                toTime = new
                                {
                                    type = "string",
                                    description = "Optional inclusive end time of day, e.g. '10:35:00'. Omit or null to clear."
                                },
                                pipeName = new
                                {
                                    type = "string",
                                    description = "Optional pipe name. Default is 'LogAlyzer.LiveTools'."
                                }
                            },
                            required = new[] { "listIndex" }
                        }
                    },
                    new
                    {
                        name = "search_live_entries",
                        description = "Searches the entries loaded in a list of the running LogAlyzer app and returns only the matches, in load order (file order), one page below ~20 KB at a time. Pass 'nextCursor' as 'cursor' for the next page; 'matchCount' counts the matches from the cursor on. 'line' is the entry number in LogAlyzer (for select_live_entry and get_live_entry_context), 'fileLine' the line in the file. Without filters it pages through all entries. Example: all errors of source 'Z-Achse' between 16:10 and 16:25: levels ['Error'], source 'Z-Achse', from '2026-12-21T16:10:00', to '2026-12-21T16:25:59.999'.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = LiveQueryProperties(new()
                            {
                                ["cursor"] = new { type = "integer", description = "The 'nextCursor' of the previous page. Omit for the first page." },
                                ["limit"] = new { type = "integer", description = "Maximum entries per page (default 50, at most 500); the size limit may return fewer." },
                                ["fields"] = LiveFieldsProperty()
                            }),
                            required = Array.Empty<string>()
                        }
                    },
                    new
                    {
                        name = "summarize_live_entries",
                        description = "Summarizes the entries of a list of the running LogAlyzer app: time range, count per level, and the most frequent error and warning messages, with numbers, GUIDs and certificate thumbprints replaced by <n>, <guid> and <hex>, each with count, first and last time and the line of its first occurrence. The filters of search_live_entries apply, e.g. 'exclude' for known noise.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = LiveQueryProperties(new()
                            {
                                ["top"] = new { type = "integer", description = "Messages per level (default 15, at most 50)." },
                                ["groupBySource"] = new { type = "boolean", description = "Count the messages of each source separately." }
                            }),
                            required = Array.Empty<string>()
                        }
                    },
                    new
                    {
                        name = "get_live_entry_context",
                        description = "Returns an entry of a list of the running LogAlyzer app with the entries before and after it, in load order. Default: the selected entry. The filters of search_live_entries apply to the neighbours, e.g. 'exclude' for known noise.",
                        inputSchema = new
                        {
                            type = "object",
                            properties = LiveQueryProperties(new()
                            {
                                ["lineNumber"] = new { type = "integer", description = "The 'line' of the entry. Default: the selected entry." },
                                ["before"] = new { type = "integer", description = "Entries before it (default 10, at most 200)." },
                                ["after"] = new { type = "integer", description = "Entries after it (default 10, at most 200)." },
                                ["sameSource"] = new { type = "boolean", description = "Only neighbours with the same source as the entry." },
                                ["fields"] = LiveFieldsProperty()
                            }),
                            required = Array.Empty<string>()
                        }
                    }
                }
            }, jsonOptions);
            break;

        case "tools/call":
            await HandleToolCallAsync(writer, jsonMessage, id, jsonOptions);
            break;

        case "ping":
            WriteResult(writer, id, new { }, jsonOptions);
            break;

        default:
            WriteError(writer, id, -32601, $"Method '{method}' not found.", jsonOptions);
            break;
    }
}

return;

static async Task HandleToolCallAsync(McpMessageWriter writer, JsonObject message, JsonNode id, JsonSerializerOptions jsonOptions)
{
    var paramsObject = message["params"] as JsonObject;
    var toolName = paramsObject?["name"]?.GetValue<string>();
    var arguments = paramsObject?["arguments"] as JsonObject;

    switch (toolName)
    {
        case "list_parser_profiles":
            WriteToolResult(writer, id, ListParserProfiles(), jsonOptions);
            break;

        case "get_parsed_log_lines":
            await GetParsedLogLinesAsync(writer, id, arguments, jsonOptions);
            break;

        case "get_live_loaded_log_lines":
            await GetLiveLoadedLogLinesAsync(writer, id, arguments, jsonOptions);
            break;

        case "get_live_open_files":
            await GetLiveOpenFilesAsync(writer, id, arguments, jsonOptions);
            break;

        case "get_live_selected_entry":
            await GetLiveSelectedEntryAsync(writer, id, arguments, jsonOptions);
            break;

        case "select_live_entry":
            await SelectLiveEntryAsync(writer, id, arguments, jsonOptions);
            break;

        case "load_live_files":
            await LoadLiveFilesAsync(writer, id, arguments, jsonOptions);
            break;

        case "set_live_filter_text":
            await SetLiveFilterTextAsync(writer, id, arguments, jsonOptions);
            break;

        case "set_live_time_filter":
            await SetLiveTimeFilterAsync(writer, id, arguments, jsonOptions);
            break;

        case "search_live_entries":
            await ForwardLiveQueryAsync(writer, id, "search_entries", arguments, jsonOptions);
            break;

        case "summarize_live_entries":
            await ForwardLiveQueryAsync(writer, id, "summarize_entries", arguments, jsonOptions);
            break;

        case "get_live_entry_context":
            await ForwardLiveQueryAsync(writer, id, "get_entry_context", arguments, jsonOptions);
            break;

        default:
            WriteError(writer, id, -32602, "Unknown tool name.", jsonOptions);
            break;
    }
}

static object ListParserProfiles()
{
    var profiles = AppSettingsManager.Instance.ParserProfiles;

    return new
    {
        profiles = profiles.Select(profile => new
        {
            name = profile.Name,
            dateFormat = profile.DateFormat,
            splitter = profile.Splitter,
            contextDatePrefix = profile.ContextDatePrefix,
            contextDateFormat = profile.ContextDateFormat,
            timeOffsetHours = profile.TimeOffsetHours,
            timeOffsetMinutes = profile.TimeOffsetMinutes
        }).ToArray()
    };
}

static async Task GetParsedLogLinesAsync(McpMessageWriter writer, JsonNode id, JsonObject? arguments, JsonSerializerOptions jsonOptions)
{
    var filePath = arguments?["filePath"]?.GetValue<string>();
    if (string.IsNullOrWhiteSpace(filePath))
    {
        WriteError(writer, id, -32602, "Tool argument 'filePath' is required.", jsonOptions);
        return;
    }

    if (!File.Exists(filePath))
    {
        WriteError(writer, id, -32602, $"File not found: {filePath}", jsonOptions);
        return;
    }

    var profileName = arguments?["profileName"]?.GetValue<string>();
    var maxEntries = 1000;
    if (arguments?["maxEntries"] is JsonNode maxNode && int.TryParse(maxNode.ToString(), out var requestedMax) && requestedMax > 0)
    {
        maxEntries = requestedMax;
    }

    ILogParser parser;
    if (!string.IsNullOrWhiteSpace(profileName))
    {
        var profile = AppSettingsManager.Instance.ParserProfiles
            .FirstOrDefault(p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase));

        if (profile is null)
        {
            WriteError(writer, id, -32602, $"Parser profile not found: {profileName}", jsonOptions);
            return;
        }

        parser = new ProfileLogParser(profile);
    }
    else
    {
        parser = new LegacyLogParser();
    }

    var loader = new LogFileChunkLoader(parser);
    var entries = new List<object>(Math.Min(maxEntries, 4096));
    var truncated = false;

    await foreach (var chunk in loader.LoadAsync([filePath], chunkSize: 512))
    {
        foreach (var entry in chunk.Entries)
        {
            if (entries.Count >= maxEntries)
            {
                truncated = true;
                break;
            }

            entries.Add(new
            {
                date = entry.Date,
                isTimeOnlyTimestamp = entry.IsTimeOnlyTimestamp,
                fileLine = entry.FileLineNumber,
                type = entry.Type.ToString(),
                text = entry.Text,
                detail = entry.Detail,
                rawLine = entry.RawLine
            });
        }

        if (truncated)
        {
            break;
        }
    }

    var result = new
    {
        filePath,
        profile = string.IsNullOrWhiteSpace(profileName) ? "Legacy" : profileName,
        returnedEntryCount = entries.Count,
        truncated,
        entries
    };

    WriteToolResult(writer, id, result, jsonOptions);
}

static void WriteToolResult(McpMessageWriter writer, JsonNode id, object result, JsonSerializerOptions jsonOptions)
{
    WriteResult(writer, id, new
    {
        content = new[]
        {
            new
            {
                type = "text",
                text = JsonSerializer.Serialize(result, jsonOptions)
            }
        },
        isError = false
    }, jsonOptions);
}

static async Task GetLiveLoadedLogLinesAsync(McpMessageWriter writer, JsonNode id, JsonObject? arguments, JsonSerializerOptions jsonOptions)
{
    var maxEntriesPerList = 500;
    var maxTotalEntries = 5000;
    var pipeName = "LogAlyzer.LiveTools";

    if (arguments?["maxEntriesPerList"] is JsonNode perListNode
        && int.TryParse(perListNode.ToString(), out var requestedPerList)
        && requestedPerList > 0)
    {
        maxEntriesPerList = requestedPerList;
    }

    if (arguments?["maxTotalEntries"] is JsonNode totalNode
        && int.TryParse(totalNode.ToString(), out var requestedTotal)
        && requestedTotal > 0)
    {
        maxTotalEntries = requestedTotal;
    }

    if (arguments?["pipeName"] is JsonNode pipeNameNode)
    {
        var requestedPipeName = pipeNameNode.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(requestedPipeName))
        {
            pipeName = requestedPipeName;
        }
    }

    var response = await SendLivePipeRequestAsync(new
    {
        command = "get_loaded_entries",
        maxEntriesPerList,
        maxTotalEntries
    }, pipeName, jsonOptions);

    HandleLivePipeResponse(writer, id, response, jsonOptions);
}

static async Task LoadLiveFilesAsync(McpMessageWriter writer, JsonNode id, JsonObject? arguments, JsonSerializerOptions jsonOptions)
{
    if (arguments?["listIndex"] is not JsonNode listIndexNode || !int.TryParse(listIndexNode.ToString(), out var listIndex))
    {
        WriteError(writer, id, -32602, "Tool argument 'listIndex' is required.", jsonOptions);
        return;
    }

    var filePaths = arguments?["filePaths"] as JsonArray;
    if (filePaths is null)
    {
        WriteError(writer, id, -32602, "Tool argument 'filePaths' is required.", jsonOptions);
        return;
    }

    var normalizedPaths = filePaths
        .Select(node => node?.GetValue<string>())
        .Where(path => !string.IsNullOrWhiteSpace(path))
        .ToArray();

    if (normalizedPaths.Length == 0)
    {
        WriteError(writer, id, -32602, "Tool argument 'filePaths' must contain at least one path.", jsonOptions);
        return;
    }

    var pipeName = GetPipeName(arguments);
    var response = await SendLivePipeRequestAsync(new
    {
        command = "load_files",
        listIndex,
        filePaths = normalizedPaths
    }, pipeName, jsonOptions);

    HandleLivePipeResponse(writer, id, response, jsonOptions);
}

static async Task GetLiveOpenFilesAsync(McpMessageWriter writer, JsonNode id, JsonObject? arguments, JsonSerializerOptions jsonOptions)
{
    var pipeName = GetPipeName(arguments);
    var response = await SendLivePipeRequestAsync(new
    {
        command = "get_open_files"
    }, pipeName, jsonOptions);

    HandleLivePipeResponse(writer, id, response, jsonOptions);
}

static async Task GetLiveSelectedEntryAsync(McpMessageWriter writer, JsonNode id, JsonObject? arguments, JsonSerializerOptions jsonOptions)
{
    var pipeName = GetPipeName(arguments);
    var response = await SendLivePipeRequestAsync(new
    {
        command = "get_selected_entry"
    }, pipeName, jsonOptions);

    HandleLivePipeResponse(writer, id, response, jsonOptions);
}

static async Task SelectLiveEntryAsync(McpMessageWriter writer, JsonNode id, JsonObject? arguments, JsonSerializerOptions jsonOptions)
{
    if (arguments?["listIndex"] is not JsonNode listIndexNode || !int.TryParse(listIndexNode.ToString(), out var listIndex))
    {
        WriteError(writer, id, -32602, "Tool argument 'listIndex' is required.", jsonOptions);
        return;
    }

    if (arguments?["lineNumber"] is not JsonNode lineNumberNode || !int.TryParse(lineNumberNode.ToString(), out var lineNumber))
    {
        WriteError(writer, id, -32602, "Tool argument 'lineNumber' is required.", jsonOptions);
        return;
    }

    var pipeName = GetPipeName(arguments);
    var response = await SendLivePipeRequestAsync(new
    {
        command = "select_entry",
        listIndex,
        lineNumber
    }, pipeName, jsonOptions);

    HandleLivePipeResponse(writer, id, response, jsonOptions);
}

static async Task SetLiveFilterTextAsync(McpMessageWriter writer, JsonNode id, JsonObject? arguments, JsonSerializerOptions jsonOptions)
{
    if (arguments?["listIndex"] is not JsonNode listIndexNode || !int.TryParse(listIndexNode.ToString(), out var listIndex))
    {
        WriteError(writer, id, -32602, "Tool argument 'listIndex' is required.", jsonOptions);
        return;
    }

    if (arguments?["filterText"] is not JsonNode filterTextNode)
    {
        WriteError(writer, id, -32602, "Tool argument 'filterText' is required.", jsonOptions);
        return;
    }

    var filterText = filterTextNode.GetValue<string>();

    var pipeName = GetPipeName(arguments);
    var response = await SendLivePipeRequestAsync(new
    {
        command = "set_filter_text",
        listIndex,
        filterText
    }, pipeName, jsonOptions);

    HandleLivePipeResponse(writer, id, response, jsonOptions);
}

static async Task SetLiveTimeFilterAsync(McpMessageWriter writer, JsonNode id, JsonObject? arguments, JsonSerializerOptions jsonOptions)
{
    if (arguments?["listIndex"] is not JsonNode listIndexNode || !int.TryParse(listIndexNode.ToString(), out var listIndex))
    {
        WriteError(writer, id, -32602, "Tool argument 'listIndex' is required.", jsonOptions);
        return;
    }

    if (!TryParseOptionalDate(arguments, "fromDate", out var fromDate, out var fromDateError))
    {
        WriteError(writer, id, -32602, fromDateError!, jsonOptions);
        return;
    }

    if (!TryParseOptionalDate(arguments, "toDate", out var toDate, out var toDateError))
    {
        WriteError(writer, id, -32602, toDateError!, jsonOptions);
        return;
    }

    if (!TryParseOptionalTime(arguments, "fromTime", out var fromTime, out var fromTimeError))
    {
        WriteError(writer, id, -32602, fromTimeError!, jsonOptions);
        return;
    }

    if (!TryParseOptionalTime(arguments, "toTime", out var toTime, out var toTimeError))
    {
        WriteError(writer, id, -32602, toTimeError!, jsonOptions);
        return;
    }

    var pipeName = GetPipeName(arguments);
    var response = await SendLivePipeRequestAsync(new
    {
        command = "set_time_filter",
        listIndex,
        fromDate,
        toDate,
        fromTime,
        toTime
    }, pipeName, jsonOptions);

    HandleLivePipeResponse(writer, id, response, jsonOptions);
}

static bool TryParseOptionalDate(JsonObject? arguments, string propertyName, out DateTime? value, out string? error)
{
    value = null;
    error = null;

    if (arguments?[propertyName] is not JsonNode node || node.GetValueKind() == JsonValueKind.Null)
    {
        return true;
    }

    var text = node.GetValue<string>();
    if (string.IsNullOrWhiteSpace(text))
    {
        return true;
    }

    if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
    {
        error = $"Tool argument '{propertyName}' is not a valid date.";
        return false;
    }

    value = parsed;
    return true;
}

static bool TryParseOptionalTime(JsonObject? arguments, string propertyName, out TimeOnly? value, out string? error)
{
    value = null;
    error = null;

    if (arguments?[propertyName] is not JsonNode node || node.GetValueKind() == JsonValueKind.Null)
    {
        return true;
    }

    var text = node.GetValue<string>();
    if (string.IsNullOrWhiteSpace(text))
    {
        return true;
    }

    if (!TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
    {
        error = $"Tool argument '{propertyName}' is not a valid time.";
        return false;
    }

    value = parsed;
    return true;
}

static async Task<JsonObject?> SendLivePipeRequestAsync(object request, string pipeName, JsonSerializerOptions jsonOptions)
{
    try
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(1500);

        using var requestWriter = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true
        };
        using var responseReader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);

        await requestWriter.WriteLineAsync(JsonSerializer.Serialize(request, jsonOptions));

        var responseLine = await responseReader.ReadLineAsync();
        if (string.IsNullOrWhiteSpace(responseLine))
        {
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = "No response from running LogAlyzer app."
            };
        }

        return JsonNode.Parse(responseLine) as JsonObject;
    }
    catch (TimeoutException)
    {
        return new JsonObject
        {
            ["success"] = false,
            ["error"] = "Could not connect to running LogAlyzer app (named pipe timeout)."
        };
    }
    catch (IOException ex)
    {
        return new JsonObject
        {
            ["success"] = false,
            ["error"] = $"Live IPC I/O error: {ex.Message}"
        };
    }
}

static void HandleLivePipeResponse(McpMessageWriter writer, JsonNode id, JsonObject? responseObject, JsonSerializerOptions jsonOptions)
{
    if (responseObject is null)
    {
        WriteError(writer, id, -32000, "Invalid response from running LogAlyzer app.", jsonOptions);
        return;
    }

    var success = responseObject["success"]?.GetValue<bool>() == true;
    if (!success)
    {
        var errorMessage = responseObject["error"]?.GetValue<string>() ?? "Unknown live IPC error.";
        WriteError(writer, id, -32001, errorMessage, jsonOptions);
        return;
    }

    WriteToolResult(writer, id, responseObject["data"] ?? new JsonObject(), jsonOptions);
}

// The app checks the arguments of the query tools, so they go to it as they are.
static async Task ForwardLiveQueryAsync(McpMessageWriter writer, JsonNode id, string command, JsonObject? arguments, JsonSerializerOptions jsonOptions)
{
    var request = arguments?.DeepClone() as JsonObject ?? new JsonObject();
    request["command"] = command;
    var response = await SendLivePipeRequestAsync(request, GetPipeName(arguments), jsonOptions);
    HandleLivePipeResponse(writer, id, response, jsonOptions);
}

// The filters that search_live_entries, summarize_live_entries and get_live_entry_context share.
static Dictionary<string, object> LiveQueryProperties(Dictionary<string, object> toolProperties)
{
    var properties = new Dictionary<string, object>
    {
        ["listIndex"] = new { type = "integer", description = "Zero-based list index. Default: the list with the selected entry, else 0." },
        ["query"] = new { type = "string", description = "Text the entry or one of its detail lines (stack trace) must contain, case-insensitive. Also finds IDs, e.g. a record ID or an image GUID." },
        ["regex"] = new { type = "boolean", description = "Treat 'query' as a .NET regular expression." },
        ["levels"] = new { type = "array", items = new { type = "string", @enum = new[] { "Error", "Warning", "Info", "Debug" } }, description = "Only entries of these levels." },
        ["source"] = new { type = "string", description = "Text the source must contain, e.g. 'Z-Achse'. The parser profile's source pattern splits a text like '18,5 Zoll<TL.Api.Qds.QdsClient20>' => message into source '18,5 Zoll', logger and message." },
        ["logger"] = new { type = "string", description = "Text the logger must contain, e.g. 'QdsClient20'." },
        ["from"] = new { type = "string", description = "Inclusive start with date and time, e.g. '2026-12-21T16:10:00'." },
        ["to"] = new { type = "string", description = "Inclusive end with date and time, e.g. '2026-12-21T16:25:59.999'." },
        ["exclude"] = new { type = "array", items = new { type = "string" }, description = "Regular expressions for known noise: entries whose text matches one are left out, e.g. 'AutofacPluginLoader.*No trusted key found'." },
        ["pipeName"] = new { type = "string", description = "Optional pipe name. Default is 'LogAlyzer.LiveTools'." }
    };

    foreach (var (name, schema) in toolProperties)
    {
        properties[name] = schema;
    }

    return properties;
}

static object LiveFieldsProperty() => new
{
    type = "array",
    items = new
    {
        type = "string",
        @enum = new[] { "line", "fileLine", "file", "time", "level", "source", "logger", "message", "text", "detail", "detailLines", "rawLine" }
    },
    description = "Fields per entry. Default: line, fileLine, file (only with several files), time, level, source, logger, message, detailLines. 'detail' gives the stack trace (first 30 lines), 'text' the whole text, 'rawLine' the line as in the file."
};

static string GetPipeName(JsonObject? arguments)
{
    var pipeName = "LogAlyzer.LiveTools";
    if (arguments?["pipeName"] is JsonNode pipeNameNode)
    {
        var requestedPipeName = pipeNameNode.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(requestedPipeName))
        {
            pipeName = requestedPipeName;
        }
    }

    return pipeName;
}

static void WriteResult(McpMessageWriter writer, JsonNode id, object result, JsonSerializerOptions jsonOptions)
{
    var response = new
    {
        jsonrpc = "2.0",
        id,
        result
    };

    writer.WriteMessage(JsonSerializer.Serialize(response, jsonOptions));
}

static void WriteError(McpMessageWriter writer, JsonNode id, int code, string message, JsonSerializerOptions jsonOptions)
{
    var response = new
    {
        jsonrpc = "2.0",
        id,
        error = new
        {
            code,
            message
        }
    };

    writer.WriteMessage(JsonSerializer.Serialize(response, jsonOptions));
}
