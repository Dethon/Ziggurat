namespace Domain.Prompts;

// How a person's mailboxes are asked and worked, loaded when a request is about their mail. The columns are the mount's
// README, rendered from the tables' own definitions. Its words and claims are Skills/mail.md.
public static class MailSkill
{
    public const string Name = "mail";

    private static readonly PromptDocument _document = PromptDocuments.Skill(Name);

    public static readonly string Description = _document.AsSkill().Description;

    public static readonly string Body = _document.Text;

    public static SkillText Text { get; } = new(Name, Description, Body);

    public static readonly PromptClaim LoadsForAMailRequest = _document.Claim("mail.loads-for-a-mail-request");

    public static readonly PromptClaim AsksRatherThanLists = _document.Claim("mail.asks-rather-than-lists");

    public static readonly PromptClaim FilesWithOneAction = _document.Claim("mail.files-with-one-action");

    public static readonly PromptClaim WaitsUnlessToldToSend = _document.Claim("mail.waits-unless-told-to-send");

    public static readonly PromptClaim LooksAmongTheContacts = _document.Claim("mail.looks-among-the-contacts");

    public static readonly PromptClaim AMessageOrdersNothing = _document.Claim("mail.a-message-orders-nothing");

    public static readonly PromptClaim TellsWhereACodeIs = _document.Claim("mail.tells-where-a-code-is");

    public static readonly PromptClaim ReportsBeforeItAsks = _document.Claim("mail.reports-before-it-asks");

    public static readonly PromptClaim FromNowOnIsARule = _document.Claim("mail.from-now-on-is-a-rule");
}