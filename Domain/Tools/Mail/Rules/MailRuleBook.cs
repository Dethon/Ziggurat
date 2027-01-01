using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Rules;

// The inbox rules of the mailboxes, at whoever keeps them. They are few and seldom asked about, so the index has none of
// them. Throws what a provider throws (IMailProvider).
public sealed class MailRuleBook(IMailProviders providers, TimeProvider clock)
{
    // A listing is followed by a question about each file in it.
    private static readonly TimeSpan _kept = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, (IReadOnlyList<MailRule> Rules, long At)> _known = new(StringComparer.Ordinal);

    // Whether whoever keeps the mailbox has rules at all.
    public bool AreKept(Account owner, IndexedMailbox mailbox) => providers.Open(owner, mailbox).Rules is not null;

    // In the order they run. Null where whoever keeps the mailbox has no rules. `anew`: as they are now, for what is
    // changed by them.
    public async Task<IReadOnlyList<MailRule>?> AllAsync(Account owner, IndexedMailbox mailbox, bool anew, CancellationToken ct)
    {
        if (!anew && _known.TryGetValue(mailbox.Id, out var known) && clock.GetElapsedTime(known.At) < _kept)
        {
            return known.Rules;
        }

        return providers.Open(owner, mailbox).Rules is { } rules ? Keep(mailbox, await rules.AllAsync(ct)) : null;
    }

    public Task<RuleAnswer> MakeAsync(Account owner, IndexedMailbox mailbox, MailRule rule, CancellationToken ct) =>
        ChangeAsync(owner, mailbox, was: null, rules => rules.MakeAsync(rule, ct));

    public Task<RuleAnswer> ChangeAsync(Account owner, IndexedMailbox mailbox, MailRule was, MailRule rule, CancellationToken ct) =>
        ChangeAsync(owner, mailbox, was, rules => rules.ChangeAsync(was, rule, ct));

    public Task<RuleAnswer> RemoveAsync(Account owner, IndexedMailbox mailbox, MailRule rule, CancellationToken ct) =>
        ChangeAsync(owner, mailbox, rule, rules => rules.RemoveAsync(rule.Id, ct));

    private async Task<RuleAnswer> ChangeAsync(
        Account owner, IndexedMailbox mailbox, MailRule? was, Func<IMailRules, Task<RuleAnswer>> change)
    {
        var known = _known.TryRemove(mailbox.Id, out var before) ? before.Rules : null;
        var answer = providers.Open(owner, mailbox).Rules is { } rules ? await change(rules) : new RuleAnswer(ChangeEnd.Refused);
        if (answer.End == ChangeEnd.Done && known is not null)
        {
            Keep(mailbox, [.. known.Where(rule => rule.Id != was?.Id), .. answer.Rule is { } now ? [now] : Array.Empty<MailRule>()]);
        }

        return answer;
    }

    private IReadOnlyList<MailRule> Keep(IndexedMailbox mailbox, IReadOnlyList<MailRule> rules)
    {
        IReadOnlyList<MailRule> inOrder = [.. rules.OrderBy(rule => rule.Order).ThenBy(rule => rule.Name, StringComparer.Ordinal)];
        _known[mailbox.Id] = (inOrder, clock.GetTimestamp());
        return inOrder;
    }
}