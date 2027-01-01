using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// One of a mailbox's own rules, which its provider runs on each message as it arrives in the inbox, in their Order. What it
// looks at and does is told in the terms of RuleTerms, whoever the provider is.
[PublicAPI]
public sealed record MailRule(string Id, string Name, int Order, bool IsOn)
{
    // All of these have to hold, and none of those.
    public IReadOnlyList<RuleTerm> When { get; init; } = [];
    public IReadOnlyList<RuleTerm> Unless { get; init; } = [];

    public IReadOnlyList<RuleTerm> Do { get; init; } = [];

    // What it looks at or does that has no term here, by its provider's own name for it.
    public IReadOnlyList<string> Unknown { get; init; } = [];

    // Its provider does not run it as it is, and will not have it changed.
    public bool IsInError { get; init; }
    public bool IsReadOnly { get; init; }

    public override string ToString() => $"{nameof(MailRule)} {{ Order = {Order}, IsOn = {IsOn} }}";
}

// Of a condition's values any one is enough; an action is done with each. A folder is told by its provider's id.
[PublicAPI]
public sealed record RuleTerm(string Name, IReadOnlyList<string> Values)
{
    public override string ToString() => $"{nameof(RuleTerm)} {{ Name = {Name} }}";
}

// Rule: as its provider has it now, where it was done. Code: what it calls a refusal, where it says.
[PublicAPI]
public sealed record RuleAnswer(ChangeEnd End, MailRule? Rule = null, string? Code = null);