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
}