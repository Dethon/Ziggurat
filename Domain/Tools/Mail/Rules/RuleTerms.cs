namespace Domain.Tools.Mail.Rules;

public enum RuleValue
{
    Words,
    People,

    // Looked for in the address alone, whoever it is said to be.
    PartsOfAddresses,

    // There or not: only true is said, since a rule is held to what is there.
    Flag,
    OneOf,
    Folder,
    Number
}

// Says: how it is told in words, with its values in place of `{0}`.
public sealed record RuleTermKind(string Name, RuleValue Takes, string Says)
{
    public IReadOnlyList<string> Choices { get; init; } = [];

    // Shown of a rule its person made, and never written here.
    public bool IsRefused { get; init; }
}

// What a rule may look at and do, by the names its file has for them: what is read, written and told of a rule in words
// is read off here, and a provider says which of its own each one is.
public static class RuleTerms
{
    public const string MinSize = "min_size_kb";
    public const string MaxSize = "max_size_kb";

    private static readonly IReadOnlyList<string> _importance = ["low", "normal", "high"];

    public static IReadOnlyList<RuleTermKind> Conditions { get; } =
    [
        new("from", RuleValue.People, "it is from {0}"),
        new("to", RuleValue.People, "it is to {0}"),
        new("from_contains", RuleValue.PartsOfAddresses, "its sender's address has {0}"),
        new("to_contains", RuleValue.PartsOfAddresses, "an address it is to has {0}"),
        new("subject_contains", RuleValue.Words, "its subject has {0}"),
        new("body_contains", RuleValue.Words, "its text has {0}"),
        new("subject_or_body_contains", RuleValue.Words, "its subject or its text has {0}"),
        new("header_contains", RuleValue.Words, "its headers have {0}"),
        new("categories", RuleValue.Words, "it is in the category {0}"),
        new("has_attachments", RuleValue.Flag, "it has attachments"),
        new("importance", RuleValue.OneOf, "it is marked of {0} importance") { Choices = _importance },
        new("sensitivity", RuleValue.OneOf, "it is marked {0}") { Choices = ["normal", "personal", "private", "confidential"] },
        new("flagged_for", RuleValue.OneOf, "it is flagged for {0}")
        {
            Choices =
            [
                "any", "call", "doNotForward", "followUp", "fyi", "forward", "noResponseNecessary", "read", "reply", "replyToAll", "review"
            ]
        },
        new("to_me", RuleValue.Flag, "it is to this address"),
        new("only_to_me", RuleValue.Flag, "it is to this address alone"),
        new("cc_me", RuleValue.Flag, "it is copied to this address"),
        new("to_or_cc_me", RuleValue.Flag, "it is to this address, or copied to it"),
        new("not_to_me", RuleValue.Flag, "it is not to this address"),
        new(MinSize, RuleValue.Number, "it is of {0} KB or more"),
        new(MaxSize, RuleValue.Number, "it is of {0} KB or less"),
        new("is_automatic_reply", RuleValue.Flag, "it is an automatic reply"),
        new("is_automatic_forward", RuleValue.Flag, "it was forwarded automatically"),
        new("is_meeting_request", RuleValue.Flag, "it is an invitation"),
        new("is_meeting_response", RuleValue.Flag, "it answers an invitation"),
        new("is_delivery_failure", RuleValue.Flag, "it says that a message was not delivered"),
        new("is_read_receipt", RuleValue.Flag, "it is a read receipt"),
        new("is_signed", RuleValue.Flag, "it is signed"),
        new("is_encrypted", RuleValue.Flag, "it is encrypted"),
        new("is_voicemail", RuleValue.Flag, "it is a voice message"),
        new("is_approval_request", RuleValue.Flag, "it asks for an approval"),
        new("is_restricted", RuleValue.Flag, "what may be done with it is restricted")
    ];

    public static IReadOnlyList<RuleTermKind> Actions { get; } =
    [
        new("move_to", RuleValue.Folder, "moves it to {0}"),
        new("copy_to", RuleValue.Folder, "puts a copy of it in {0}"),
        new("delete", RuleValue.Flag, "throws it away, among the deleted items"),
        new("mark_read", RuleValue.Flag, "marks it read"),
        new("importance", RuleValue.OneOf, "marks it of {0} importance") { Choices = _importance },
        new("categories", RuleValue.Words, "puts it in the category {0}"),
        new("stop", RuleValue.Flag, "lets no later rule run on it"),
        new("forward_to", RuleValue.People, "forwards it to {0}") { IsRefused = true },
        new("forward_as_attachment_to", RuleValue.People, "forwards it as an attachment to {0}") { IsRefused = true },
        new("redirect_to", RuleValue.People, "redirects it to {0}") { IsRefused = true },
        new("delete_for_good", RuleValue.Flag, "deletes it for good") { IsRefused = true }
    ];
}