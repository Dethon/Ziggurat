using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.DTOs.Mail;

namespace McpServerMail.Outlook;

// Microsoft Graph's own words, as far as they are read here. A property it left out is null.
internal sealed record GraphPage<T>(
    [property: JsonPropertyName("value")] IReadOnlyList<T>? Value,
    [property: JsonPropertyName("@odata.nextLink")] string? NextLink,
    [property: JsonPropertyName("@odata.deltaLink")] string? DeltaLink);

internal sealed record GraphBatch(IReadOnlyList<GraphPart>? Responses);

internal sealed record GraphPart(string Id, int Status, IReadOnlyDictionary<string, string>? Headers, JsonElement Body);

internal sealed record GraphRemoved(string? Reason);

internal sealed record GraphFolder(
    string Id, string? DisplayName, string? ParentFolderId, string? WellKnownName,
    [property: JsonPropertyName("@removed")] GraphRemoved? Removed)
{
    public MailFolder AsFolder() => new(Id, ParentFolderId, DisplayName ?? "", WellKnownName?.ToLowerInvariant() switch
    {
        "inbox" => MailFolderRole.Inbox,
        "drafts" => MailFolderRole.Drafts,
        "sentitems" => MailFolderRole.Sent,
        "archive" => MailFolderRole.Archive,
        "junkemail" => MailFolderRole.Junk,
        "deleteditems" => MailFolderRole.Deleted,
        "outbox" => MailFolderRole.Outbox,
        _ => null
    });
}

internal sealed record GraphAddress(string? Name, string? Address);

internal sealed record GraphRecipient(GraphAddress? EmailAddress)
{
    public MailAddress AsAddress() => new(EmailAddress?.Name ?? "", EmailAddress?.Address ?? "");
}

internal sealed record GraphFlag(string? FlagStatus);

internal sealed record GraphMessage(
    string Id, string? ConversationId, DateTimeOffset? ReceivedDateTime, GraphRecipient? From,
    IReadOnlyList<GraphRecipient>? ToRecipients, IReadOnlyList<GraphRecipient>? CcRecipients, string? Subject, bool? IsRead,
    GraphFlag? Flag, bool? IsDraft, bool? HasAttachments, string? Importance, IReadOnlyList<string>? Categories, string? BodyPreview,
    [property: JsonPropertyName("@removed")] GraphRemoved? Removed)
{
    public const string Fields =
        "conversationId,receivedDateTime,from,toRecipients,ccRecipients,subject,isRead,flag,isDraft,hasAttachments,importance,categories,bodyPreview";

    // A new message comes whole and a changed one as what changed. What a whole one leaves out it does not have.
    public MailEnvelope AsEnvelope()
    {
        var whole = ReceivedDateTime is not null;
        return new MailEnvelope(Id)
        {
            ThreadId = ConversationId ?? (whole ? "" : null),
            ReceivedAt = ReceivedDateTime,
            From = From?.AsAddress() ?? (whole ? MailAddress.Nobody : null),
            To = AsAddresses(ToRecipients, whole),
            Cc = AsAddresses(CcRecipients, whole),
            Subject = Subject ?? (whole ? "" : null),
            IsRead = IsRead,
            IsFlagged = Flag is null ? null : Flag.FlagStatus == "flagged",
            IsDraft = IsDraft,
            HasAttachments = HasAttachments,
            Importance = Enum.TryParse<MailImportance>(Importance, ignoreCase: true, out var importance) ? importance : null,
            Categories = Categories ?? (whole ? [] : null),
            Preview = BodyPreview ?? (whole ? "" : null)
        };
    }

    private static IReadOnlyList<MailAddress>? AsAddresses(IReadOnlyList<GraphRecipient>? recipients, bool whole) =>
        recipients is null ? whole ? [] : null : [.. recipients.Select(recipient => recipient.AsAddress())];
}

internal sealed record GraphBody(string? ContentType, string? Content);

internal sealed record GraphText(string? InternetMessageId, GraphBody? Body)
{
    public const string Fields = "internetMessageId,body";

    public MailBody AsBody(string id) => new(
        id, Body?.Content ?? "", IsHtml: "html".Equals(Body?.ContentType, StringComparison.OrdinalIgnoreCase), InternetMessageId ?? "");
}