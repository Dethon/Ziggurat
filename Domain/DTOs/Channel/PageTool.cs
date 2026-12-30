using System.Text.Json;
using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// A tool a built app's page offers the model of one ask, and carries out itself: its handler is the page's own
// code, run in the viewer's browser, and only what the model is told of it travels (AppTurn.Tools).
[PublicAPI]
public sealed record PageTool
{
    // What the model calls it by, so no name a page picks is one of the agent's own tools' or a server's.
    public const string Prefix = "app__";

    // The providers' bound on a function's name, less the prefix.
    public const int MaxNameLength = 64 - 5;

    // The page's own name for it, which is what comes back to the page.
    public required string Name { get; init; }

    public required string Description { get; init; }

    // Its arguments' JSON schema, sent to the model as the page wrote it.
    public required JsonElement Parameters { get; init; }

    public static string Callable(string name) => Prefix + name;
}

// call_page_tool as it crosses to the apps server: the turn whose page is to carry the call out, by the key the
// turn was sent under, the page's name for the tool and the arguments the model wrote. Answered, once the page has
// answered, with the text the model reads.
[PublicAPI]
public sealed record CallPageToolParams
{
    public required string TurnKey { get; init; }

    public required string Tool { get; init; }

    public required JsonElement Arguments { get; init; }
}