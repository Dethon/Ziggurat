using System.Net;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Mail;
using McpServerMail.Settings;

namespace McpServerMail.Outlook;

// One Outlook mailbox over Microsoft Graph.
public sealed class OutlookMailbox(GraphCalls graph, OutlookSettings settings) : IMailProvider
{
    // The most messages a page holds where several folders are asked in one batch, which answers once all of them have.
    private const int PageInABatch = 100;

    // It takes a larger file when asked to, and refuses it once 37.5 MB of it are sent (2026-12-31).
    private const long MostOfAFile = 36 * 1024 * 1024;

    // One of more is sent in parts.
    private const int MostInOneCall = 3 * 1024 * 1024 - 1;

    private const string ToFolderNotFound = "ErrorToFolderNotFound";

    // What Graph takes for the folder that holds those in no other.
    private const string TheTop = "msgfolderroot";

    // A search of a personal mailbox answers this many, the newest, and says nothing of there being more (2026-12-31: of
    // 4,000 that held the word, in one folder and in all of them).
    private const int MostFound = 275;

    public IMailRules Rules { get; } = new OutlookRules(graph);

    public IMailContacts Contacts { get; } = new OutlookContacts(graph);

    public async Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct)
    {
        var folders = new List<MailFolder>();
        // Changes from no cursor are every folder there is, at any depth, where a plain listing holds one level.
        for (var at = "me/mailFolders/delta"; at is not null;)
        {
            var answer = (await graph.AskAsync([new GraphCall(at) { PageSize = settings.PageSize }], ct))[0];
            var page = answer switch
            {
                { IsSuccess: true } => answer.As<GraphPage<GraphFolder>>(),
                { Status: (int)HttpStatusCode.NotFound } => throw new NoMailboxException(),
                _ => throw Unavailable(answer)
            };
            folders.AddRange((page.Value ?? []).Where(folder => folder.Removed is null).Select(folder => folder.AsFolder()));
            at = page.NextLink;
        }

        // A mailbox has at least its inbox, and none at all would be kept as every folder of it removed.
        return folders.Count > 0 ? folders : throw new MailUnavailableException("Outlook answered no folder at all");
    }

    public async Task<IReadOnlyList<FolderAnswer>> ChangesAsync(IReadOnlyList<FolderCursor> asked, CancellationToken ct)
    {
        var size = asked.Count == 1 ? settings.PageSize : Math.Min(settings.PageSize, PageInABatch);
        var answers = await graph.AskAsync(
            [.. asked.Select(folder => new GraphCall(folder.Cursor ?? FromTheStart(folder.FolderId)) { PageSize = size })], ct);
        return [.. asked.Zip(answers, AnswerFor)];
    }

    public async Task<IReadOnlyList<MailBody?>> BodiesAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var answers = await graph.AskAsync(
            [.. ids.Select(id => new GraphCall($"{MessageAt(id)}?{GraphText.Asked}"))], ct);
        return
        [
            .. ids.Zip(answers, (id, answer) => answer switch
            {
                { IsSuccess: true } => answer.As<GraphText>().AsBody(id),
                { Status: (int)HttpStatusCode.NotFound } => null,
                _ => throw Unavailable(answer)
            })
        ];
    }

    public async Task<IReadOnlyList<MailAttachment>?> AttachmentsAsync(string id, CancellationToken ct)
    {
        var answer = await AskAsync($"{MessageAt(id)}/attachments?$select={GraphAttachment.Fields}", ct);
        return answer.IsSuccess ? [.. (answer.As<GraphPage<GraphAttachment>>().Value ?? []).Select(a => a.AsAttachment())]
            : answer.Status == (int)HttpStatusCode.NotFound ? null
            : throw Unavailable(answer);
    }

    public async Task<AttachmentContent?> OpenAsync(string id, MailAttachment attachment, CancellationToken ct)
    {
        var at = $"{MessageAt(id)}/attachments/{Uri.EscapeDataString(attachment.Id)}";
        var answer = attachment.Kind switch
        {
            MailAttachmentKind.File => (await graph.AskAsync([new GraphCall($"{at}/$value") { IsRaw = true }], ct))[0],
            MailAttachmentKind.Message => await AskAsync($"{at}?$expand=microsoft.graph.itemAttachment/item", ct),
            _ => null
        };
        return answer switch
        {
            null or { Status: (int)HttpStatusCode.NotFound } => null,
            { IsSuccess: false } => throw Unavailable(answer),
            { Bytes: { } bytes } => new AttachmentContent.File(bytes),
            _ => answer.As<GraphAttachedItem>().AsMessage(attachment)
        };
    }

    public async Task<MailFound> SearchAsync(IReadOnlyList<string> words, IReadOnlyList<string> folders, CancellationToken ct)
    {
        var asked = Uri.EscapeDataString($"\"{string.Join(' ', words.Select(AsKeyword))}\"");
        var answers = await graph.AskAsync(
            [
                .. folders.Select(folder => $"me/mailFolders/{Uri.EscapeDataString(folder)}/messages")
                    .DefaultIfEmpty("me/messages")
                    .Select(at => new GraphCall($"{at}?$search={asked}&$select=id&$top={MostFound}"))
            ], ct);
        var found = answers
            .Select(answer => answer.IsSuccess ? answer.As<GraphPage<GraphMessage>>() : throw Unavailable(answer))
            .Select(page => page.Value ?? [])
            .ToList();
        return new MailFound(
            [.. found.SelectMany(page => page.Select(message => message.Id)).Distinct()], IsCut: found.Any(page => page.Count >= MostFound));
    }

    public async Task<IReadOnlyList<MailChanged>> ChangeAsync(IReadOnlyList<MailChange> changes, CancellationToken ct) =>
        [.. changes.Zip(await graph.AskAsync([.. changes.Select(AsCall)], ct), WhatCameOf)];

    public async Task<MailFolder?> MakeFolderAsync(string? parentId, string name, CancellationToken ct)
    {
        var answer = (await graph.AskAsync(
            [
                new GraphCall(parentId is null ? "me/mailFolders" : $"{FolderAt(parentId)}/childFolders")
                {
                    Method = HttpMethod.Post, Body = new JsonObject { ["displayName"] = name }, Makes = true
                }
            ], ct))[0];
        return answer switch
        {
            { IsSuccess: true } => answer.As<GraphFolder>().AsFolder(),
            { IsPutOff: true } or { Status: >= 500 } => throw Unavailable(answer),
            _ => null
        };
    }

    public long MostFileBytes => MostOfAFile;

    public async Task<DraftAnswer> MakeDraftAsync(DraftParts parts, CancellationToken ct) =>
        AsDraft(await MakeAsync("me/messages", GraphDraft.Written(parts), ct));

    public async Task<DraftAnswer> AnswerAsync(string id, bool toAll, CancellationToken ct) =>
        AsDraft(await MakeAsync($"{MessageAt(id)}/{(toAll ? "createReplyAll" : "createReply")}", [], ct));

    public async Task<DraftAnswer> DraftAsync(string id, CancellationToken ct) =>
        AsDraft(await AskAsync($"{MessageAt(id)}?{GraphDraft.Asked}", ct));

    public async Task<DraftAnswer> ChangeDraftAsync(string id, string version, DraftParts parts, CancellationToken ct) =>
        AsDraft((await graph.AskAsync(
            [
                new GraphCall(MessageAt(id))
                {
                    Method = HttpMethod.Patch, Body = GraphDraft.Written(parts), Makes = true, IfStill = version
                }
            ], ct))[0]);

    public async Task<ChangeEnd> AttachAsync(string id, DraftAttachment file, CancellationToken ct)
    {
        var at = $"{MessageAt(id)}/attachments";
        if (file.Bytes.Length <= MostInOneCall)
        {
            return EndOf(await MakeAsync(at, new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.fileAttachment",
                ["name"] = file.Name,
                ["contentType"] = file.MediaType,
                ["contentBytes"] = Convert.ToBase64String(file.Bytes)
            }, ct));
        }

        var begun = await MakeAsync($"{at}/createUploadSession", new JsonObject
        {
            ["AttachmentItem"] = new JsonObject
            {
                ["attachmentType"] = "file", ["name"] = file.Name, ["contentType"] = file.MediaType, ["size"] = file.Bytes.Length
            }
        }, ct);
        return !begun.IsSuccess ? EndOf(begun)
            : begun.As<GraphUpload>().UploadUrl is { Length: > 0 } where ? EndOf(await graph.UploadAsync(where, file.Bytes, ct))
            : throw new MailUnavailableException("Outlook did not say where to send a file");
    }

    public async Task<ChangeEnd> DetachAsync(string id, string attachmentId, CancellationToken ct) =>
        EndOf((await graph.AskAsync(
            [new GraphCall($"{MessageAt(id)}/attachments/{Uri.EscapeDataString(attachmentId)}") { Method = HttpMethod.Delete }], ct))[0]);

    public async Task<DraftSending> SendAsync(string id, CancellationToken ct)
    {
        var answer = (await graph.AskAsync([new GraphCall($"{MessageAt(id)}/send") { Method = HttpMethod.Post, Once = true }], ct))[0];
        return answer.WasTurnedAway ? new DraftSending(ChangeEnd.NotNow) : new DraftSending(EndOf(answer), answer.Code);
    }

    private async Task<GraphAnswer> MakeAsync(string at, JsonObject body, CancellationToken ct) =>
        (await graph.AskAsync([new GraphCall(at) { Method = HttpMethod.Post, Body = body, Makes = true }], ct))[0];

    // One sent meanwhile is a message still, and no draft.
    private static DraftAnswer AsDraft(GraphAnswer answer) => EndOf(answer) switch
    {
        ChangeEnd.Done when GraphDraft.From(answer) is { Envelope.IsDraft: not false } draft => new DraftAnswer(ChangeEnd.Done, draft),
        ChangeEnd.Done => new DraftAnswer(ChangeEnd.Gone),
        var end => new DraftAnswer(end)
    };

    internal static ChangeEnd EndOf(GraphAnswer answer) => answer switch
    {
        { IsSuccess: true } => ChangeEnd.Done,
        { Status: (int)HttpStatusCode.NotFound } => ChangeEnd.Gone,
        { Status: (int)HttpStatusCode.PreconditionFailed or (int)HttpStatusCode.Conflict } => ChangeEnd.Changed,
        { IsPutOff: true } or { Status: >= 500 } => throw Unavailable(answer),
        _ => ChangeEnd.Refused
    };

    private static GraphCall AsCall(MailChange change) => change switch
    {
        MailChange.Move move => new GraphCall($"{MessageAt(move.Id)}/move")
        {
            Method = HttpMethod.Post, Body = new JsonObject { ["destinationId"] = move.FolderId }
        },
        MailChange.MoveFolder move => new GraphCall($"{FolderAt(move.Id)}/move")
        {
            Method = HttpMethod.Post, Body = new JsonObject { ["destinationId"] = move.ParentId ?? TheTop }
        },
        MailChange.RenameFolder rename => new GraphCall(FolderAt(rename.Id))
        {
            Method = HttpMethod.Patch, Body = new JsonObject { ["displayName"] = rename.Name }
        },
        MailChange.Mark mark => new GraphCall(MessageAt(mark.Id))
        {
            Method = HttpMethod.Patch,
            Body = new JsonObject(new KeyValuePair<string, JsonNode?>?[]
            {
                mark.IsRead is { } read ? new("isRead", read) : null,
                mark.IsFlagged is { } flagged ? new("flag", new JsonObject { ["flagStatus"] = flagged ? "flagged" : "notFlagged" }) : null
            }.OfType<KeyValuePair<string, JsonNode?>>())
        },
        _ => throw new ArgumentOutOfRangeException(nameof(change), change.GetType().Name, "Unknown change")
    };

    private static MailChanged WhatCameOf(MailChange change, GraphAnswer answer) => answer switch
    {
        // How it says that a name is taken where a folder is to go, or that the folder is Outlook's own.
        { Code: "ErrorMoveCopyFailed" or "ErrorMoveDistinguishedFolder" } when change is MailChange.MoveFolder => MailChanged.Refused,
        { IsSuccess: true } => MailChanged.Done,
        { IsPutOff: true } or { WasNotRun: true } => MailChanged.NotYet,
        { Status: (int)HttpStatusCode.NotFound, Code: ToFolderNotFound } => MailChanged.FolderGone,
        { Status: (int)HttpStatusCode.NotFound } => MailChanged.Gone,
        { Status: >= 500 } => MailChanged.Unsure,
        _ => MailChanged.Refused
    };

    // A word finds the ones it begins, and is only that: quoted, or in small letters, nothing in it is an operator or names
    // a property.
    private static string AsKeyword(string word) =>
        word.All(char.IsLetterOrDigit) ? word.ToLowerInvariant() : $"\\\"{word.Replace("\"", "").Replace("\\", "")}\\\"";

    private static string FolderAt(string id) => $"me/mailFolders/{Uri.EscapeDataString(id)}";

    private static string MessageAt(string id) => $"me/messages/{Uri.EscapeDataString(id)}";

    private async Task<GraphAnswer> AskAsync(string address, CancellationToken ct) =>
        (await graph.AskAsync([new GraphCall(address)], ct))[0];

    private static string FromTheStart(string folderId) =>
        $"me/mailFolders/{Uri.EscapeDataString(folderId)}/messages/delta?$select={GraphMessage.Fields}&$orderby=receivedDateTime%20desc";

    private static FolderAnswer AnswerFor(FolderCursor asked, GraphAnswer answer) => answer.Status switch
    {
        _ when answer.IsSuccess => new FolderAnswer.Changed(ChangesIn(answer.As<GraphPage<GraphMessage>>())),
        (int)HttpStatusCode.Gone or (int)HttpStatusCode.BadRequest when asked.Cursor is not null => new FolderAnswer.CursorLost(),
        (int)HttpStatusCode.NotFound => new FolderAnswer.Gone(),
        _ => throw Unavailable(answer)
    };

    private static MailChanges ChangesIn(GraphPage<GraphMessage> page)
    {
        var messages = (page.Value ?? []).ToLookup(message => message.Removed is null);
        return new MailChanges(
            [.. messages[true].Select(message => message.AsEnvelope())],
            [.. messages[false].Select(message => message.Id)],
            page.NextLink ?? page.DeltaLink ?? throw new MailUnavailableException("Outlook answered a page with no way on from it"),
            More: page.NextLink is not null);
    }

    internal static MailUnavailableException Unavailable(GraphAnswer answer) => new($"Outlook answered {answer.Status}");
}