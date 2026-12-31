using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Mail;
using McpServerMail.Settings;

namespace McpServerMail.Outlook;

// One Outlook mailbox over Microsoft Graph, opened with a token the accounts service lends. Every id asked for is the
// immutable one, which a move leaves as it was.
public sealed class OutlookMailbox(
    HttpClient http, LinkedMailbox mailbox, ILinkedMailboxes accounts, OutlookSettings settings, TimeProvider clock) : IMailProvider
{
    // A token this close to its end is replaced before it is sent.
    private static readonly TimeSpan _margin = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _borrowing = new(1, 1);
    private Borrowed? _borrowed;

    public async Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct)
    {
        var folders = new List<MailFolder>();
        // Changes from no cursor are every folder there is, at any depth, where a plain listing holds one level.
        for (var at = "me/mailFolders/delta"; at is not null;)
        {
            var page = await GetAsync<GraphPage<GraphFolder>>(at, isCursor: false, ct);
            folders.AddRange((page.Value ?? []).Where(folder => folder.Removed is null).Select(folder => folder.AsFolder()));
            at = page.NextLink;
        }

        return folders;
    }

    public async Task<MailChanges> ChangesAsync(string folderId, string? cursor, CancellationToken ct)
    {
        var page = await GetAsync<GraphPage<GraphMessage>>(
            cursor ?? $"me/mailFolders/{Uri.EscapeDataString(folderId)}/messages/delta?$select={GraphMessage.Fields}"
            + "&$orderby=receivedDateTime%20desc",
            isCursor: cursor is not null, ct);
        var messages = (page.Value ?? []).ToLookup(message => message.Removed is null);
        return new MailChanges(
            [.. messages[true].Select(message => message.AsEnvelope())],
            [.. messages[false].Select(message => message.Id)],
            page.NextLink ?? page.DeltaLink ?? throw new MailUnavailableException("Outlook answered a page with no way on from it"),
            More: page.NextLink is not null);
    }

    private async Task<T> GetAsync<T>(string at, bool isCursor, CancellationToken ct)
    {
        using var response = await SendAsync(at, ct);
        return response switch
        {
            { IsSuccessStatusCode: true } => await ReadAsync<T>(response, ct),
            { StatusCode: HttpStatusCode.Gone } or { StatusCode: HttpStatusCode.BadRequest } when isCursor =>
                throw new MailCursorLostException(),
            { StatusCode: HttpStatusCode.NotFound } => throw new MailFolderGoneException(),
            _ => throw Unavailable(response)
        };
    }

    // With the token it has, and once more with a fresh one where Outlook refuses that.
    private async Task<HttpResponseMessage> SendAsync(string at, CancellationToken ct)
    {
        var token = await TokenAsync(refused: null, ct);
        var response = await SendAsync(at, token, ct);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        return await SendAsync(at, await TokenAsync(refused: token, ct), ct);
    }

    private async Task<HttpResponseMessage> SendAsync(string at, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Within(at));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("Prefer", $"IdType=\"ImmutableId\", odata.maxpagesize={settings.PageSize}");
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new MailUnavailableException($"Outlook could not be asked: {ex.GetType().Name}", inner: ex);
        }
    }

    // A cursor is a whole address the token goes to: only ever Graph's own.
    private Uri Within(string at)
    {
        var graph = new Uri(settings.GraphUrl);
        var address = new Uri(graph, at);
        return graph.IsBaseOf(address)
            ? address
            : throw new MailUnavailableException("Outlook answered a way on that leads outside Microsoft Graph");
    }

    private async Task<string> TokenAsync(string? refused, CancellationToken ct)
    {
        await _borrowing.WaitAsync(ct);
        try
        {
            if (_borrowed is { } held && held.Token != refused && clock.GetUtcNow() < held.Until - _margin)
            {
                return held.Token;
            }

            var access = await accounts.AccessAsync(
                new MailboxAccessQuery(mailbox.HouseholdId, mailbox.UserId, mailbox.Id,
                    refused is null ? null : MailboxToken.FingerprintOf(refused)), ct);
            var token = access.Token ?? throw new MailUnavailableException("the accounts service lent no token for an Outlook mailbox");
            _borrowed = new Borrowed(token.AccessToken, clock.GetUtcNow() + TimeSpan.FromSeconds(token.ValidForSeconds));
            return token.AccessToken;
        }
        finally
        {
            _borrowing.Release();
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, ct)
                   ?? throw new JsonException("it answered null");
        }
        catch (JsonException ex)
        {
            throw new MailUnavailableException("Outlook's answer could not be read", inner: ex);
        }
    }

    private MailUnavailableException Unavailable(HttpResponseMessage response) =>
        new($"Outlook answered {(int)response.StatusCode}",
            response.Headers.RetryAfter is { } wait ? wait.Delta ?? wait.Date - clock.GetUtcNow() : null);

    private sealed record Borrowed(string Token, DateTimeOffset Until);
}