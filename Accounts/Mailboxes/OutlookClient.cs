using Accounts.OAuth;
using Accounts.Settings;
using Microsoft.AspNetCore.WebUtilities;

namespace Accounts.Mailboxes;

public sealed record OutlookIdentity(string Subject, string Address);

// Sign in with a personal Microsoft account: the page a person's browser is sent to, and the calls this service
// makes with what came back. It holds nothing. Microsoft has no address to end a sign-in at, so unlinking forgets
// it here, and only the person can take the app off their account there.
public sealed class OutlookClient(IHttpClientFactory http, AccountsSettings settings, AccountsClock clock)
{
    // Its own client, with the request loggers taken off, as the ChatGPT one's are.
    public const string ClientName = "outlook";

    // Where the person takes the app off their Microsoft account.
    public const string AppsPage = "https://account.live.com/consent/Manage";

    private static readonly string[] _mail =
        ["Mail.ReadWrite", "Mail.Send", "MailboxSettings.ReadWrite", "Contacts.ReadWrite"];

    private static readonly string _scopes = string.Join(' ', _mail.Prepend("offline_access openid profile email"));

    private static readonly OAuthProvider _microsoft = new("Microsoft", new HashSet<string>(StringComparer.Ordinal)
    {
        "invalid_grant", "interaction_required", "login_required", "consent_required"
    });

    private OutlookSettings Settings => settings.Outlook;

    public static bool MayWorkMail(OAuthTokens tokens) => tokens.Allows(_mail);

    // The account is asked for each time: a browser signed in to somebody's would otherwise link that one unasked.
    public string AuthorizeUrl(string redirectUri, string state, string nonce, string verifier) =>
        QueryHelpers.AddQueryString(Auth("oauth2/v2.0/authorize").AbsoluteUri, new Dictionary<string, string?>
        {
            ["client_id"] = Settings.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["scope"] = _scopes,
            ["state"] = state,
            ["nonce"] = nonce,
            ["prompt"] = "select_account",
            ["code_challenge"] = OAuthProvider.ChallengeOf(verifier),
            ["code_challenge_method"] = "S256"
        });

    public Task<OAuthTokens> ExchangeAsync(string redirectUri, string code, string verifier) => TokensAsync(new()
    {
        ["grant_type"] = "authorization_code",
        ["code"] = code,
        ["code_verifier"] = verifier,
        ["redirect_uri"] = redirectUri
    });

    public Task<OAuthTokens> RefreshAsync(string refreshToken) => TokensAsync(new()
    {
        ["grant_type"] = "refresh_token",
        ["refresh_token"] = refreshToken,
        ["scope"] = _scopes
    });

    // Null is an ID token that does not say, to this attempt, whose mailbox it is.
    public async Task<OutlookIdentity?> IdentityAsync(string? idToken, string nonce) =>
        await OAuthProvider.IdentityAsync(
            Client(), Auth("discovery/v2.0/keys"), Settings.Issuer, Settings.ClientId, nonce, idToken, clock.Time.GetUtcNow(),
            CancellationToken.None) is { } token
        && (OAuthProvider.Claim(token, "email") ?? OAuthProvider.Claim(token, "preferred_username")) is { Length: > 0 } address
            ? new OutlookIdentity(token.Subject, address)
            : null;

    private Task<OAuthTokens> TokensAsync(Dictionary<string, string> form)
    {
        form["client_id"] = Settings.ClientId;
        form["client_secret"] = Settings.ClientSecret;
        return _microsoft.TokensAsync(Client(), Auth("oauth2/v2.0/token"), form, CancellationToken.None);
    }

    private Uri Auth(string path) => new(new Uri(Settings.AuthUrl), path);

    private HttpClient Client()
    {
        var client = http.CreateClient(ClientName);
        client.Timeout = Settings.Timeout;
        return client;
    }
}