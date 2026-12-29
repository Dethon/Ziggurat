using System.Runtime.CompilerServices;
using Infrastructure.Agents.Mcp;

namespace Tests;

// A server in this process answers its handshake as soon as this process has a thread for it: with two suites at once
// one took longer than the ten seconds a session is given, and an app's read was refused for it.
internal static class PatientHandshakes
{
    [ModuleInitializer]
    internal static void Lengthen() => McpClientManager.InitializationTimeout = TimeSpan.FromSeconds(30);
}