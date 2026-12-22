using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Tools;
using Domain.Tools.Web;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;

namespace Infrastructure.Agents.Mcp;

// The store is constructor-injected and nullable: a host without one passes an image result
// through exactly as before rather than failing, the same bargain IAttachmentSource makes.
//
// `link` is the way to the server as its session reached it (ServerLink), which says what became of a
// call its tunnel closed under; none for a server not on a tunnel.
internal sealed class QualifiedMcpTool(
    string serverName,
    McpClientTool innerTool,
    IReadImageStore? readImageStore = null,
    ServerLink? link = null) : AIFunction
{
    private readonly ServerLink _link = link ?? new ServerLink();

    private const string McpPrefix = "mcp";
    private const string Separator = "__";

    public override string Name { get; } = $"{McpPrefix}{Separator}{serverName}{Separator}{innerTool.Name}";

    // What the server said a call to this tool touches, for whoever orders the calls of one
    // message; null where it said nothing.
    private readonly FootprintDeclaration? _footprint = McpFootprint.Of(serverName, innerTool.ProtocolTool);

    // Where a call to this tool names files, and the server's own mount they have to be on, for whoever
    // brings them there (BroughtFiles); null where the server said nothing.
    private readonly FileArguments? _files = FileArguments.Parse(innerTool.ProtocolTool.Meta?[FileArguments.MetaKey]);

    public override string Description => innerTool.Description;
    public override JsonElement JsonSchema => innerTool.JsonSchema;

    // web_login and web_handoff leave a handoff whose wake is a later turn of the person, by their names, as the
    // signing transport delegates it.
    private readonly StartsLaterTurns? _laterTurns = LoginDelegation.IsLeftBy(innerTool.Name) ? StartsLaterTurns.Always : null;

    public override object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? base.GetService(serviceType, serviceKey)
        : serviceType == typeof(FootprintDeclaration) ? _footprint
        : serviceType == typeof(FileArguments) ? _files
        : serviceType == typeof(StartsLaterTurns) ? _laterTurns
        : base.GetService(serviceType, serviceKey);

    public QualifiedMcpTool WithProgress(IProgress<ProgressNotificationValue> progress)
    {
        return new QualifiedMcpTool(serverName, innerTool.WithProgress(progress), readImageStore, _link);
    }

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var context = ConversationContextMeta.TryRead(FunctionInvokingChatClient.CurrentContext?.Options);
        var meta = ConversationContextMeta.TryBuild(FunctionInvokingChatClient.CurrentContext?.Options);
        var tool = meta is null ? innerTool : innerTool.WithMeta(meta);
        var (result, away) = await _link.SendAsync(
            serverName, changes: false, ct => tool.InvokeAsync(arguments, ct).AsTask(), cancellationToken);
        if (away is not null)
        {
            return away.ToNode();
        }

        // Lifted here rather than inside Flatten: this is where the conversation is already
        // resolved, and Flatten is a pure shape rule with no access to ids or storage. Bytes must
        // not survive past this line -- everything downstream serializes a turn into the history.
        var lifted = await McpImageLift.ApplyAsync(
            result,
            readImageStore,
            context?.ConversationId,
            FunctionInvokingChatClient.CurrentContext?.CallContent.CallId,
            cancellationToken);

        return Flatten(lifted);
    }

    // Multi-block tool results from MCP arrive here as AIContent[]. The downstream
    // OpenAI bridge (Microsoft.Extensions.AI.OpenAI) JSON-serializes any non-string
    // FunctionResultContent.Result into the tool message, which re-escapes every
    // body character. Flattening to a single string short-circuits that path.
    internal static object? Flatten(object? result)
    {
        if (result is not IList<AIContent> contents || contents.Count <= 1)
        {
            return result;
        }

        if (!contents.All(c => c is TextContent))
        {
            return result;
        }

        return string.Join("\n\n", contents.OfType<TextContent>().Select(c => c.Text));
    }
}