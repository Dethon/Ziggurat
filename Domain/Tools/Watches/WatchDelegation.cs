using Domain.DTOs.Channel;
using Domain.Security;

namespace Domain.Tools.Watches;

// What a watch does as far as the agent is concerned, and as a delegation describes it, from either end:
// the server that keeps it reads it off what it holds, the agent off the watch.json a turn writes.
//
// A home watch and a glucose watch are one kind and one shape to the agent: what it checks of a watch's
// fire — its id, the agent that runs it, that the words asked are one of its prompts as written, and where
// the answer goes — is all either one's prompt does, and either fire's origin is a watch. The triggers are
// the keeper's and act for nobody. A delegation lives with the server that stored it and names its object by
// id, so one kept by the home is never Sugary's to present, and a token lifted between two watches of one id
// would ask the same words of the same agent delivered to the same place — the fire the person signed for.
public static class WatchDelegation
{
    // What writing `spec` makes the watch do: the one place both mounts and the agent signing the write settle
    // what the file leaves out, or a delegation would describe a watch other than the one kept.
    //
    // "Warn me" is answered where it was asked. The model is never told which channel a turn came from — only
    // voice decorates the turn with its room — so a file naming no delivery takes the writer's own origin: the
    // speaking satellite on voice, Telegram on Telegram, the chat on the chat. Naming one is how the user sends
    // the answer elsewhere. A write over a watch that names none keeps the watch's own (`kept`): "below 65,
    // not 70" said on Telegram must not move a warning that was asked for on voice. A call no turn makes (a
    // built app's page) answers nowhere, so its watch names none and its fire takes the delivery default.
    //
    // The watch stays on the agent that created it (`createdBy`, null for a new one), whoever rewrites it. Null
    // when no agent created it and none is writing: nobody would run its prompts.
    public static DelegatedWatch? Resolve(
        WatchSpec spec, IReadOnlyList<string>? kept, string? createdBy, ConversationContext? writer) =>
        (createdBy ?? writer?.AgentId) is { } agentId
            ? new DelegatedWatch(agentId, spec.Prompts, spec.DeliverTo ?? kept ?? OriginOf(writer?.AnswersAt))
            : null;

    // What writing this text at this path makes the watch do, as the agent signs it. `existing` is the
    // watch.json it read before an edit or a replace, which says no agent: a rewrite by another agent's turn is
    // signed as that agent's, is not what the keeper will run, and its fires act for nobody. Null when the path
    // names no watch or the text is not one, which the mount refuses to write anyway.
    public static DelegatedObject? OfWrite(
        Func<string, WatchSpec> parse, string path, string text, string? existing, ConversationContext writer)
    {
        var node = WatchPath.Parse(path);
        return node.Kind == WatchNodeKind.WatchFile && WatchPath.IsValidId(node.Id)
               && WatchSpec.OrNone(parse, text) is { } spec
               && Resolve(spec, existing is null ? null : WatchSpec.OrNone(parse, existing)?.DeliverTo, createdBy: null, writer) is { } watch
            ? Of(node.Id!, watch)
            : null;
    }

    public static DelegatedObject Of(IKeptWatch<WatchSpec> watch) =>
        Of(watch.Id, new DelegatedWatch(watch.AgentId, watch.Spec.Prompts, watch.DeliverTo));

    public static DelegatedObject Of(string id, DelegatedWatch watch) =>
        DelegatedObject.Of(DelegatedObject.Watch, id, watch with { DeliverTo = watch.DeliverTo is { Count: > 0 } named ? named : null });

    private static IReadOnlyList<string>? OriginOf(ReplyTarget? origin) =>
        origin is null ? null : [origin.Address is null ? origin.ChannelId : $"{origin.ChannelId}:{origin.Address}"];
}