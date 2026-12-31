using Domain.DTOs.Mail;

namespace Domain.Contracts;

// The inbox rules of one mailbox, at a provider that has any. Throws as IMailProvider does; where a change throws, it may
// have been made.
public interface IMailRules
{
    Task<IReadOnlyList<MailRule>> AllAsync(CancellationToken ct);

    Task<RuleAnswer> MakeAsync(MailRule rule, CancellationToken ct);

    // What of it is the same in both is left as it is.
    Task<RuleAnswer> ChangeAsync(MailRule was, MailRule rule, CancellationToken ct);

    Task<RuleAnswer> RemoveAsync(string id, CancellationToken ct);
}