using System.Net;
using Domain.Contracts;
using Domain.DTOs.Mail;
using McpServerMail.Settings;

namespace McpServerMail.Outlook;

// One Outlook mailbox over Microsoft Graph.
public sealed class OutlookMailbox(GraphCalls graph, OutlookSettings settings) : IMailProvider
{
    // The most messages a page holds where several folders are asked in one batch, which answers once all of them have.
    private const int PageInABatch = 100;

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
            [.. ids.Select(id => new GraphCall($"me/messages/{Uri.EscapeDataString(id)}?$select={GraphText.Fields}"))], ct);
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

    private static MailUnavailableException Unavailable(GraphAnswer answer) => new($"Outlook answered {answer.Status}");
}