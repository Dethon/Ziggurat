using Domain.DTOs.Mail;
using Domain.Tools.Mail.Reading;

namespace Domain.Tools.Mail.Rules;

// A rule in words, for its person before it is made and for a statement over them all. `folderOf`: the path of a folder by
// its provider's id.
public sealed record RuleWords(string When, string? Unless, string Does)
{
    public const string Always = "always: every message that arrives";

    public static RuleWords Of(MailRule rule, Func<string, string> folderOf) => new(
        rule.When.Count == 0 ? Always : string.Join(", and ", Told(rule.When, RuleTerms.Conditions, " or ", folderOf)),
        rule.Unless.Count == 0 ? null : string.Join(", or ", Told(rule.Unless, RuleTerms.Conditions, " or ", folderOf)),
        string.Join(", ", Told(rule.Do, RuleTerms.Actions, " and ", folderOf)
            .Concat(rule.Unknown.Count > 0 ? [$"and has what only Outlook tells: {string.Join(", ", rule.Unknown)}"] : [])));

    // Whole, in one line.
    public string Sentence => $"{When}{(Unless is null ? "" : $"; unless {Unless}")}; then: {Does}";

    public override string ToString() => nameof(RuleWords);

    private static IEnumerable<string> Told(
        IReadOnlyList<RuleTerm> terms, IReadOnlyList<RuleTermKind> kinds, string between, Func<string, string> folderOf) =>
        from kind in kinds
        from term in terms
        where term.Name == kind.Name
        select kind.Says.Replace("{0}", string.Join(between, term.Values.Select(value => kind.Takes switch
        {
            RuleValue.Folder => folderOf(value),
            RuleValue.Words or RuleValue.PartsOfAddresses => $"\"{MessageText.OneLine(value)}\"",
            _ => MessageText.OneLine(value)
        })), StringComparison.Ordinal);
}