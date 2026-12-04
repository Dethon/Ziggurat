using System.Net;
using System.Net.Http.Json;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Exceptions;
using Domain.Security;

namespace Infrastructure.Clients.Accounts;

// The accounts service's internal API, asked with the caller's own MCP credential: whose an identity
// is, signed (the assertion a channel carries on the person's turn), the household's guest for a
// satellite, the chat hub's person by the session its connection signed in with, the apps server's app sign-in and its renewals, and for the Telegram
// bot the ways in it redeems. The service spells its requests and answers
// for itself (it references no project here), so the wire shape is the records below and the
// camelCase the web defaults give both ends. A refusal the service means is a status this maps to an
// outcome — a suspended household's, SuspendedHouseholdAnswer, to HouseholdSuspendedException where the
// answer is a person, and a person whose WebChat is off, WebChatOffAnswer, to WebChatOffException on a
// chat's resolution — and any other is a failure, thrown, so a caller never mistakes an outage for a
// stranger.
//
// sessionChannel: the channel a session is asked after on, for a caller that is several at once (a host
// run's one credential) and must not be answered on another's — a person the chat refuses is nobody on
// signalr and somebody on sugary. None is the first of the caller's own.
public sealed class AccountsResolverClient(HttpClient http, string credential, string? sessionChannel = null)
    : IAccountResolver, ITelegramAccounts, ISessionAccounts, IAppSignIns
{
    public const string ClientName = "accounts";

    private const string ResolvePath = "accounts/internal/resolve";
    private const string GuestPath = "accounts/internal/guest";
    private const string SessionPath = "accounts/internal/session";
    private const string TelegramPath = "accounts/internal/telegram/";
    private const string AppSignInPath = "accounts/internal/app-sign-in";

    public async Task<ResolvedAccount?> ResolveAsync(string channel, string identity, CancellationToken ct)
    {
        using var response = await PostAsync(ResolvePath, new Query(channel, identity), ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        ThrowIfSuspended(response);
        if (response.StatusCode == WebChatOffAnswer.Status
            && response.Headers.TryGetValues(WebChatOffAnswer.Header, out var refusal)
            && refusal.Contains(WebChatOffAnswer.Refusal))
        {
            throw new WebChatOffException();
        }

        var answer = await ReadAsync<Answer>(response, ct);
        return new ResolvedAccount(new Account(answer.TenantId, answer.UserId), answer.DisplayName, answer.Assertion);
    }

    public async Task<ResolvedAccount?> SessionAsync(string userId, string sessionId, CancellationToken ct)
    {
        using var response = await PostAsync(SessionPath, new SessionQuery(userId, sessionId, sessionChannel), ct);
        return await PersonOrNobodyAsync(response, ct);
    }

    public async Task<ResolvedAccount?> RedeemAsync(string code, string origin, CancellationToken ct)
    {
        using var response = await PostAsync(AppSignInPath, new AppSignInQuery(code, origin), ct);
        return await PersonOrNobodyAsync(response, ct);
    }

    // Named `apps`, since the credential asking may be several callers' at once (a host run's).
    public Task<ResolvedAccount?> RenewAsync(string userId, string sessionId, CancellationToken ct) =>
        SessionOnAsync(userId, sessionId, AppChannels.Apps, ct);

    // A session's person on another channel the caller may ask about: the chat hub's on persons-apps, for
    // the apps server's listing of their apps (PersonsAppsClient).
    public async Task<ResolvedAccount?> SessionOnAsync(string userId, string sessionId, string channel, CancellationToken ct)
    {
        using var response = await PostAsync(SessionPath, new SessionQuery(userId, sessionId, channel), ct);
        return await PersonOrNobodyAsync(response, ct);
    }

    public async Task<ResolvedGuest> GuestAsync(string channel, CancellationToken ct)
    {
        using var response = await PostAsync(GuestPath, new GuestQuery(channel), ct);
        ThrowIfSuspended(response);
        var guest = await ReadAsync<Guest>(response, ct);
        return new ResolvedGuest(guest.TenantId, guest.Assertion);
    }

    public async Task<TelegramStart> RedeemStartAsync(long telegramId, string code, CancellationToken ct)
    {
        using var response = await PostAsync(TelegramPath + "start", new StartQuery(telegramId, code), ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                return new TelegramStart(TelegramStartOutcome.CodeRefused);
            case HttpStatusCode.Conflict:
                return new TelegramStart(TelegramStartOutcome.TelegramTaken);
            case SuspendedHouseholdAnswer.Status:
                return new TelegramStart(TelegramStartOutcome.Suspended);
        }

        var started = await ReadAsync<Started>(response, ct);
        var outcome = started.Outcome == "invited" ? TelegramStartOutcome.Invited : TelegramStartOutcome.Linked;
        return started is { WebChatOff: false, Assertion: { } assertion }
            ? new TelegramStart(outcome, new ResolvedAccount(new Account(started.TenantId, started.UserId), started.DisplayName, assertion))
            : new TelegramStart(outcome, WebChatOffName: started.DisplayName);
    }

    public async Task<TelegramWebLink> MintWebLinkAsync(long telegramId, CancellationToken ct)
    {
        using var response = await PostAsync(TelegramPath + "web-link", new PersonQuery(telegramId), ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                return new TelegramWebLink(TelegramWebLinkOutcome.NotLinked);
            case HttpStatusCode.Forbidden:
                return new TelegramWebLink(TelegramWebLinkOutcome.Refused);
            case SuspendedHouseholdAnswer.Status:
                return new TelegramWebLink(TelegramWebLinkOutcome.Suspended);
        }

        var link = await ReadAsync<WebLink>(response, ct);
        return new TelegramWebLink(TelegramWebLinkOutcome.Minted, link.Url, link.ExpiresAt);
    }

    public async Task<TelegramBind> BindGroupAsync(long chatId, string code, CancellationToken ct)
    {
        using var response = await PostAsync(TelegramPath + "bind", new BindQuery(chatId, code), ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                return new TelegramBind(TelegramBindOutcome.CodeRefused);
            case HttpStatusCode.Conflict:
                return new TelegramBind(TelegramBindOutcome.BoundElsewhere);
        }

        return new TelegramBind(TelegramBindOutcome.Bound, (await ReadAsync<GroupTenant>(response, ct)).TenantId);
    }

    public async Task<string?> GroupTenantAsync(long chatId, CancellationToken ct)
    {
        using var response = await PostAsync(TelegramPath + "group", new ChatQuery(chatId), ct);
        return response.StatusCode == HttpStatusCode.NotFound
            ? null
            : (await ReadAsync<GroupTenant>(response, ct)).TenantId;
    }

    public async Task<long?> TelegramIdOfAsync(Account account, CancellationToken ct)
    {
        using var response = await PostAsync(TelegramPath + "of-account", new AccountQuery(account.TenantId, account.UserId), ct);
        return response.StatusCode == HttpStatusCode.NotFound
            ? null
            : (await ReadAsync<OfAccount>(response, ct)).TelegramId;
    }

    private static async Task<ResolvedAccount?> PersonOrNobodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var answer = await ReadAsync<Answer>(response, ct);
        return new ResolvedAccount(
            new Account(answer.TenantId, answer.UserId), answer.DisplayName, answer.Assertion, answer.HouseholdSuspended);
    }

    private async Task<HttpResponseMessage> PostAsync<T>(string path, T body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("Authorization", SharedSecret.Header(credential));
        return await http.SendAsync(request, ct);
    }

    // An answer, and not a stranger's: the household is let in nowhere until it is resumed.
    private static void ThrowIfSuspended(HttpResponseMessage response)
    {
        if (response.StatusCode == SuspendedHouseholdAnswer.Status)
        {
            throw new HouseholdSuspendedException();
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct)
               ?? throw new HttpRequestException("The accounts service answered with no body.");
    }

    private sealed record Query(string Channel, string Identity);

    private sealed record SessionQuery(string UserId, string SessionId, string? Channel = null);

    private sealed record AppSignInQuery(string Code, string Origin);

    private sealed record Answer(
        string TenantId, string UserId, string DisplayName, string Assertion, bool HouseholdSuspended = false);

    private sealed record GuestQuery(string Channel);

    private sealed record Guest(string TenantId, string Assertion);

    private sealed record StartQuery(long TelegramId, string Code);

    private sealed record Started(
        string Outcome, string TenantId, string UserId, string DisplayName, string? Assertion, bool WebChatOff = false);

    private sealed record PersonQuery(long TelegramId);

    private sealed record WebLink(Uri Url, DateTimeOffset ExpiresAt);

    private sealed record BindQuery(long ChatId, string Code);

    private sealed record ChatQuery(long ChatId);

    private sealed record GroupTenant(string TenantId);

    private sealed record AccountQuery(string TenantId, string UserId);

    private sealed record OfAccount(long TelegramId);
}