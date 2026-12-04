using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Internal;
using Microsoft.AspNetCore.SignalR;

namespace McpChannelSignalR.Hubs;

// Files: what the composer may send, the upload, dictation and download tickets, and the file checks
// that refuse a message before anything of it is written.
public sealed partial class ChatHub
{
    // The dictation cap and mis-tap floor ride along so changing either needs no client deploy.
    public AttachmentLimits GetAttachmentLimits() => attachmentService.Limits with
    {
        MaxDictationMs = (int)dictationSettings.MaxLength.TotalMilliseconds,
        MinDictationMs = (int)dictationSettings.MinLength.TotalMilliseconds
    };

    // No topic or session: dictation lands in the composer, possibly before any conversation started.
    public DictationTicket CreateDictationTicket()
    {
        return attachmentService.MintDictation(CurrentSpaceSlug ?? AttachmentService.SpaceDefault, SignedIn.TenantId);
    }

    // Scoped to the topic, so bytes go only against a conversation the connection has a session for.
    public async Task<UploadTicket> CreateUploadTicket(string topicId)
    {
        if (await SessionToContinueAsync(topicId) is not { } session)
        {
            throw new HubException("Session not found. Please start a session first.");
        }

        return attachmentService.MintUpload(
            topicId, session.AgentId, session.Identity, CurrentSpaceSlug ?? AttachmentService.SpaceDefault);
    }

    // Minted per render, never published: one upload store serves every space. The file is held to its
    // topic's rule, under the agent the file names (a household's own agent is not in the registered
    // catalogue); a file that names no agent was the home's, so any of its agents.
    public async Task<AttachmentDownload?> CreateAttachmentDownload(string attachmentId)
    {
        if (attachmentService.ConversationOf(attachmentId) is { } held
            && ConversationIdentity.Parse(held.ConversationId) is { } conversation)
        {
            IEnumerable<string> agents = held.AgentId is { } agentId
                ? [agentId]
                : (catalog.GetAll() ?? []).Select(agent => agent.Id);
            var holders = await Task.WhenAll(agents.Select(agent =>
                threadStore.GetTopicByChatIdAndThreadIdAsync(agent, conversation.ChatId, conversation.ThreadId)));
            holders.ToList().ForEach(RequireSees);
        }

        return attachmentService.MintDownload(attachmentId, CurrentSpaceSlug ?? AttachmentService.SpaceDefault, SignedIn.UserId);
    }

    // Asked before anything of a message is written, queued or emitted.
    private Task<string?> AdmissionRefusalAsync(
        ChannelSession session,
        AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference>? attachments,
        CancellationToken ct) =>
        NamesAnotherConversationsFile(session, attachments)
            ? Task.FromResult<string?>(TopicRefusals.NotYourFiles)
            : CapabilityRefusalAsync(session.AgentId, configPatch, attachments, ct);

    // A page names files by id and the agent fetches whatever is named, so another conversation's file
    // would leak into this line. An unknown id (swept since) passes: the agent gets nothing and says so.
    private bool NamesAnotherConversationsFile(ChannelSession session, IReadOnlyList<AttachmentReference>? attachments) =>
        (attachments ?? []).Any(a => attachmentService.ConversationOf(a.Id) is { } held
                                     && held.ConversationId != session.Identity.ConversationId);

    // The composer already blocks this; the guard is for the model changing between picking a file and
    // sending it, and the agent does not check again. The household's agent, on its model there.
    private async Task<string?> CapabilityRefusalAsync(
        string? agentId,
        AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference>? attachments,
        CancellationToken ct)
    {
        if (attachments is not { Count: > 0 })
        {
            return null;
        }

        var agent = agentId is null
            ? null
            : await HouseholdViewAsync(
                (household, proof, token) => _agents.AgentAsync(household, proof, agentId, token),
                "agents", UnvouchedAgentsError, ct);
        return AttachmentCapability.Refusal(agent, configPatch?.Model, attachments.Select(a => a.MediaType));
    }
}