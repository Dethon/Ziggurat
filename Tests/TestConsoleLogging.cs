using System.Runtime.CompilerServices;

namespace Tests;

// The suite starts dozens of servers in process, each with the framework's console logger at
// Information, so every SQL statement EF ran, every host start and stop, and every unencrypted
// data-protection key in a temp folder went to the test process's console: about seventeen thousand
// lines in one run of the Sugary and accounts tests. The console provider alone is lowered to
// warnings, through the environment every host's configuration reads, so a logger a test captures
// to assert on still sees everything. Warnings that say only that this is a test are dropped too, and
// the errors beside them kept: keys a host keeps unencrypted in a temp folder, the wwwroot a server's
// test bin has no copy of, the table rebuilds a new SQLite store is migrated through, the MCP SDK's
// stack trace for every call its caller hung up on (a channel's long poll, whenever its test ends), and
// a server redialling a tunnel the test cut. Nothing else is: a category is quietened for what it says
// when nothing is wrong, never because it is loud.
//
// A variable already set is left alone: `Logging__Console__LogLevel__Default=Information dotnet test`
// puts it all back for a run that needs it.
internal static class TestConsoleLogging
{
    private static readonly (string Category, string Level)[] _console =
    [
        ("Default", "Warning"),
        ("Microsoft.AspNetCore.DataProtection", "Error"),
        ("Microsoft.AspNetCore.StaticFiles", "Error"),
        ("Microsoft.EntityFrameworkCore.Migrations", "Error"),
        ("ModelContextProtocol.Server.McpServer", "Error"),
        ("Mcp.Hosting.Tunnel.TunnelClient", "Error")
    ];

    [ModuleInitializer]
    internal static void LowerTheConsole()
    {
        foreach (var name in _console
                     .Select(rule => (Name: $"Logging__Console__LogLevel__{rule.Category}", rule.Level))
                     .Where(rule => Environment.GetEnvironmentVariable(rule.Name) is null))
        {
            Environment.SetEnvironmentVariable(name.Name, name.Level);
        }
    }
}