using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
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

        return await WithoutPicturesAsync(
            result, context?.ConversationId, FunctionInvokingChatClient.CurrentContext?.CallContent.CallId, cancellationToken);
    }

    // Bytes must not survive past here: everything downstream serializes a turn into the history, where a
    // picture would cost its full weight as base64 on every later turn, for one the model can no longer see.
    // The server learns nothing of Redis, conversations or calls, and any server that answers with a picture
    // has it put back on every send without opting in.
    //
    // Three ways this host cannot key bytes: no store at all, a run carrying no conversation context, a call
    // made outside a tool call. Each passes the pictures through rather than storing them where no send looks.
    private async Task<object?> WithoutPicturesAsync(object? answer, string? conversationId, string? callId, CancellationToken ct)
    {
        if (readImageStore is null || string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(callId))
        {
            return ToolResult.Joined(answer);
        }

        var (words, pictures) = ToolResult.WithoutPictures(callId, answer);
        foreach (var (key, picture) in pictures)
        {
            await readImageStore.PutAsync(conversationId, key, picture, ct);
        }

        return words;
    }
}