using Domain.Security;
using ModelContextProtocol.Client;

namespace Infrastructure.Agents.Mcp;

// A server a session build reached, and everything the build knows about it: whatever reads one of
// these facts reads it here, so none is asked for twice or matched to a client by its place in a list.
//
// Tools is the server's one listing. The agent's tools and the operations of the server's mounts both
// come from it, so they cannot disagree.
//
// IsMachine is whether the endpoint is a machine's (an outpost's tunnel). Discovery reads it: what such
// a server says about itself is its own word, and which endpoints are machines is the agent's own
// knowledge.
//
// Link is how it stands from here on (ServerLink): what every call to it goes through.
internal sealed record DialledServer(
    McpClient Client,
    ServerAddress Server,
    IReadOnlyList<McpClientTool> Tools,
    bool IsMachine,
    ServerLink Link);