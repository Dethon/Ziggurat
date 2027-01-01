using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    })
    { IsOwn = WellKnownName is not null };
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

internal sealed record GraphText(string? InternetMessageId, GraphBody? Body, IReadOnlyList<GraphAttachment>? Attachments)
{
    public const string Asked = $"$select=internetMessageId,body&$expand=attachments($select={GraphAttachment.Fields})";

    public MailBody AsBody(string id) => new(
        id, Body?.Content ?? "", IsHtml: "html".Equals(Body?.ContentType, StringComparison.OrdinalIgnoreCase), InternetMessageId ?? "")
    {
        Attachments = [.. (Attachments ?? []).Select(attachment => attachment.AsAttachment())]
    };
}

internal sealed record GraphDraft(
    string? ParentFolderId, IReadOnlyList<GraphRecipient>? BccRecipients, [property: JsonPropertyName("@odata.etag")] string? Version)
{
    public const string Asked = $"$select={GraphMessage.Fields},bccRecipients,parentFolderId,body";

    public static MailDraft From(GraphAnswer answer)
    {
        var draft = answer.As<GraphDraft>();
        return new MailDraft(answer.As<GraphMessage>().AsEnvelope(), draft.Version ?? "", draft.ParentFolderId ?? "")
        {
            Bcc = [.. (draft.BccRecipients ?? []).Select(recipient => recipient.AsAddress())], Html = answer.As<GraphText>().Body?.Content ?? ""
        };
    }

    public static JsonObject Written(DraftParts parts)
    {
        var written = new JsonObject();
        foreach (var (name, people) in new[] { ("toRecipients", parts.To), ("ccRecipients", parts.Cc), ("bccRecipients", parts.Bcc) })
        {
            if (people is not null)
            {
                written[name] = new JsonArray([.. people.Select(one => new JsonObject
                {
                    ["emailAddress"] = one.Name.Length == 0
                        ? new JsonObject { ["address"] = one.Address }
                        : new JsonObject { ["address"] = one.Address, ["name"] = one.Name }
                })]);
            }
        }

        if (parts.Subject is { } subject)
        {
            written["subject"] = subject;
        }

        if (parts.Html is { } html)
        {
            written["body"] = new JsonObject { ["contentType"] = "html", ["content"] = html };
        }

        return written;
    }
}

// Where a file is sent in parts, and what of it is still to come: `0-2097151` or `2097152-`.
internal sealed record GraphUpload(string? UploadUrl, IReadOnlyList<string>? NextExpectedRanges)
{
    public int? ExpectedFrom =>
        int.TryParse(NextExpectedRanges?.FirstOrDefault()?.Split('-')[0], CultureInfo.InvariantCulture, out var from) ? from : null;
}

internal sealed record GraphAttachment(
    string Id, string? Name, string? ContentType, long Size, bool IsInline, [property: JsonPropertyName("@odata.type")] string? Type)
{
    public const string Fields = "id,name,contentType,size,isInline";

    public MailAttachment AsAttachment() => new(Id, Name ?? "", ContentType ?? "", Size, IsInline, Type switch
    {
        "#microsoft.graph.itemAttachment" => MailAttachmentKind.Message,
        "#microsoft.graph.referenceAttachment" => MailAttachmentKind.Link,
        _ => MailAttachmentKind.File
    });
}

// A message inside a message, or an event or a contact, which have a subject and a text at most.
internal sealed record GraphAttachedItem(JsonElement Item)
{
    public AttachmentContent.Message AsMessage(MailAttachment attachment)
    {
        var item = new GraphAnswer((int)HttpStatusCode.OK, Item);
        return new AttachmentContent.Message(item.As<GraphMessage>().AsEnvelope(), item.As<GraphText>().AsBody(attachment.Id));
    }
}