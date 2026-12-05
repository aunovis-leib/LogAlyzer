# LogAlyzer MCP Server (Starter)

This project provides a minimal MCP server over `stdio` for local AI-agent integration.

## Implemented MCP methods

- `initialize`
- `tools/list`
- `tools/call`
- `ping`

## Tools

The server does **not** analyze logs on its own. It delegates parsing to the existing
`LogAlyzer` parser tooling and exposes the already parsed log lines.

### `list_parser_profiles`

- Input: `{}`
- Output: the parser profiles configured in the LogAlyzer tool
  (name, dateFormat, splitter, contextDate settings, time offset).

### `get_parsed_log_lines`

- Input:
  - `filePath` (string, required) – absolute path to the log file
  - `profileName` (string, optional) – parser profile to use; omitted = legacy parser
  - `maxEntries` (integer, optional) – limit for returned entries (default `1000`)
- Output: JSON with
  - `filePath`, `profile`, `returnedEntryCount`, `truncated`
  - `entries[]` with `date`, `isTimeOnlyTimestamp`, `type`, `text`, `detail`, `rawLine`

Dates come from the parsed log **line content** (via the existing parsers), not from the file name.

### `get_live_loaded_log_lines`

- Input:
  - `maxEntriesPerList` (integer, optional) – default `500`
  - `maxTotalEntries` (integer, optional) – default `5000`
  - `pipeName` (string, optional) – default `LogAlyzer.LiveTools`
- Output:
  - Snapshot of currently loaded parsed entries from the **running LogAlyzer app**.
  - Includes `generatedAtUtc`, `listCount`, `returnedEntryCount`, `truncated`, and `lists[]`.

This is the preferred tool when an agent should use the live program state instead of parsing files itself.

### `get_live_open_files`

- Input:
  - `pipeName` (string, optional) – default `LogAlyzer.LiveTools`
- Output:
  - Per-list open/loaded files and a de-duplicated `distinctFiles` list.

### `get_live_selected_entry`

- Input:
  - `pipeName` (string, optional) – default `LogAlyzer.LiveTools`
- Output:
  - Current selection snapshot (`hasSelection`, `listIndex`, `lineNumber`, entry payload).

### `select_live_entry` (action)

- Input:
  - `listIndex` (integer, required)
  - `lineNumber` (integer, required)
  - `pipeName` (string, optional) – default `LogAlyzer.LiveTools`
- Output:
  - Action result (`success`, `listIndex`, `lineNumber`).

### `load_live_files` (action)

- Input:
  - `listIndex` (integer, required)
  - `filePaths` (string array, required)
  - `pipeName` (string, optional) – default `LogAlyzer.LiveTools`
- Output:
  - Action result from running app (`success`, `listIndex`, `requestedFileCount`, `error`).

### `set_live_filter_text` (action)

- Input:
  - `listIndex` (integer, required)
  - `filterText` (string, required) – empty string clears the filter
  - `pipeName` (string, optional) – default `LogAlyzer.LiveTools`
- Output:
  - Action result from running app (`success`, `listIndex`, `filterText`, `error`).

### `set_live_time_filter` (action)

- Input:
  - `listIndex` (integer, required)
  - `fromDate` / `toDate` (string, optional) – inclusive date bounds, e.g. `2026-08-03`; omit/null clears the bound
  - `fromTime` / `toTime` (string, optional) – inclusive time-of-day bounds, e.g. `05:40:00`; omit/null clears the bound
  - `pipeName` (string, optional) – default `LogAlyzer.LiveTools`
- Output:
  - Action result from running app (`success`, `listIndex`, `fromDate`, `toDate`, `fromTime`, `toTime`, `error`).
- Note: `get_live_loaded_log_lines` returns entries from the **filtered/visible** view of each list,
  so combining `set_live_time_filter` (and/or `set_live_filter_text`) with `get_live_loaded_log_lines`
  is the preferred way to inspect a specific time range or gap without pulling all loaded entries.

## Run locally

```powershell
dotnet run --project LogAlyzer.McpServer/LogAlyzer.McpServer.csproj
```

The process is intended to be launched by an MCP client, not manually typed against.
It reads one JSON-RPC message per line, as the MCP `stdio` transport specifies, and replies
the same way. A message with a `Content-Length` header in front is still read, and its reply
gets such a header too.

## Live integration note

For all `get_live_*` and `select_live_entry` tools, the desktop app `LogAlyzer` must be running.
The app hosts a local named pipe endpoint (`LogAlyzer.LiveTools`) and returns
already parsed entries currently loaded in its UI lists.

## Example MCP client registration

Publish the server to a folder outside the repository (default
`%LOCALAPPDATA%\LogAlyzer.McpServer`):

```powershell
./scripts/publish-mcp-server.ps1
```

Then use your client’s MCP config format and point it to:

- command: `%LOCALAPPDATA%\LogAlyzer.McpServer\LogAlyzer.McpServer.exe` (write the full path)
- args: none

Run the script again after changing the server or the `LogAlyzer` code it uses. It refuses
while the server still runs from that folder, so close the clients that use it first.

Launching the server with `dotnet run --project ...` works too, but then every client start
builds `LogAlyzer`, into the same output folders that the app and the tests use.

## Next extension ideas

- Add path allow-list validation for `get_parsed_log_lines`.
- Add filtering by log type or time range on top of the parsed entries.
- Add structured tool outputs instead of text-wrapped JSON for richer clients.
