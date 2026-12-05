# Publishes LogAlyzer.McpServer to a fixed folder outside the repository, so
# that Claude Code starts the built server instead of building it on every
# start. Run it again after changing the MCP server or the LogAlyzer code it
# uses (parsers, settings, live pipe).
param(
    [string]$OutputDirectory = (Join-Path $env:LOCALAPPDATA 'LogAlyzer.McpServer')
)

$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot '..\LogAlyzer.McpServer\LogAlyzer.McpServer.csproj'
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)

# A running server locks its files, and the publish would fail half way.
$running = @(Get-Process -Name 'LogAlyzer.McpServer' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($OutputDirectory, [System.StringComparison]::OrdinalIgnoreCase) })
if ($running.Count -gt 0) {
    throw "LogAlyzer.McpServer is running from $OutputDirectory (PID $($running.Id -join ', ')). Close the Claude Code sessions that use it, then run this script again."
}

dotnet publish $project -c Release -o $OutputDirectory
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host "Published to $OutputDirectory"
