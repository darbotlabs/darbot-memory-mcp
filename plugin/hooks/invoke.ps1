param([switch]$Recall, [switch]$Claude)
$ErrorActionPreference = "Stop"
$application = Join-Path $PSScriptRoot ".." "bin" $(if ($IsWindows) { "DarbotMemoryMcp.exe" } else { "Darbot.Memory.Mcp.Api" })
if (-not (Test-Path -LiteralPath $application -PathType Leaf)) {
    [Console]::Error.WriteLine("Darbot Memory: publish the plugin binary before enabling hooks.")
    exit 0
}
$arguments = @("--memory-hook")
if ($Recall) { $arguments += "--recall" }
if ($Claude) { $arguments += "--claude" }
# Inherit stdin: the native handler enforces its input limit before allocating the payload.
& $application @arguments
exit 0
