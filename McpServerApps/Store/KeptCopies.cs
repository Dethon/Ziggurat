using Domain.Apps;
using Domain.Channels;
using Domain.Contracts;

namespace McpServerApps.Store;

// The conversations that have working copies, every household's, for the agent's sweep of those that are gone. What one
// had not published is no conversation's any more, and is kept as a commit of its app's: it is the person's work still.
public sealed class KeptCopies(BuiltAppStore store, WorkingCopies copies) : IKeptConversations
{
    private const string Kept = "Unpublished working files of a conversation that was deleted";

    public async Task<IReadOnlyList<KeptConversation>> ListAsync(CancellationToken ct)
    {
        var households = await Task.WhenAll(store.Households().Select(async household => (Name: household, Copies: await CopiesAsync(household, ct))));
        return
        [
            .. households.SelectMany(household => household.Copies
                .Select(copy => ConversationKey.TryOf(copy.Copy.Conversation)).OfType<ConversationKey>().Distinct()
                .Select(conversation => new KeptConversation(conversation, household.Name)))
        ];
    }

    public async Task DropAsync(ConversationKey conversation, string? household, CancellationToken ct)
    {
        var name = WorkingCopyName.Of(conversation.Conversation);
        foreach (var (app, _) in household is null ? [] : (await CopiesAsync(household, ct)).Where(copy => copy.Copy.Name == name))
        {
            await store.OneAtATimeAsync(app, async now =>
            {
                using var held = await copies.HoldNamedAsync(now, name, ct);
                if (held is { Files: { Repository: var repository, Copy: { } copy } })
                {
                    await repository.KeepAsync(Kept, copy.Base, ct);
                    copies.End(held);
                }

                return true;
            }, () => true, ct);
        }
    }

    private async Task<IReadOnlyList<(BuiltApp App, WorkingCopy Copy)>> CopiesAsync(string household, CancellationToken ct) =>
    [
        .. (await Task.WhenAll((await store.ListAsync(household, ct))
                .Select(async app => (await copies.ListAsync(app, ct)).Select(copy => (app, copy.Copy)))))
            .SelectMany(ofApp => ofApp)
    ];
}