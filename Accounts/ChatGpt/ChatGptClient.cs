using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Accounts.OAuth;
using Accounts.Settings;
using Domain.DTOs;
using Microsoft.AspNetCore.WebUtilities;

namespace Accounts.ChatGpt;

public sealed record ChatGptIdentity(string Subject, string? Email);

// Sign in with ChatGPT, as OpenAI documents it for a tool its user hosts: the addresses a person's
// browser is sent to, and the calls this service makes with what came back. It holds nothing.
public sealed class ChatGptClient(IHttpClientFactory http, AccountsSettings settings, AccountsClock clock)
{
    // Its own client, with the request loggers taken off, as the key probes' is.
    public const string ClientName = "chatgpt";

    public const string PlanScope = "chatgpt.tokens.use.direct";

    private const string Scopes = $"openid profile email offline_access resource.invoke {PlanScope}";

    // The client id of a tool OpenAI has not registered yet: the callback carries the one it issues.
    private const string UnregisteredClient = "dynamic_agent_client";

    private static readonly OAuthProvider _openAi = new("OpenAI", new HashSet<string>(StringComparer.Ordinal)
    {
        "invalid_grant", "invalid_refresh_token", "token_expired", "refresh_token_expired",
        "refresh_token_invalidated", "refresh_token_reused"
    });

    private ChatGptPlanSettings Settings => settings.ChatGptPlan;

    public string AuthorizeUrl(string hostId, ChatGptAccount? account, string state, string nonce, string verifier)
    {
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = account?.ClientId ?? UnregisteredClient,
            ["redirect_uri"] = Settings.RedirectUri,
            ["scope"] = Scopes,
            ["resource"] = Settings.Resource,
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge"] = OAuthProvider.ChallengeOf(verifier),
            ["code_challenge_method"] = "S256",
            ["ext_agent_host_id"] = hostId,
            // Named once, when the tool is registered; after that its name is the person's to have changed.
            ["agent_name_hint"] = account is null ? Settings.AppName : null,
            ["login_hint"] = account?.Email
        };
        return QueryHelpers.AddQueryString(Auth("api/accounts/authorize").AbsoluteUri, query.Where(p => p.Value is not null));
    }

    public Task<OAuthTokens> ExchangeAsync(string clientId, string code, string verifier, CancellationToken ct) =>
        TokensAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = Settings.RedirectUri,
            ["resource"] = Settings.Resource
        }, ct);

    public Task<OAuthTokens> RefreshAsync(string clientId, string refreshToken, CancellationToken ct) =>
        TokensAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = clientId,
            ["refresh_token"] = refreshToken,
            ["resource"] = Settings.Resource
        }, ct);

    public async Task RevokeAsync(string clientId, string refreshToken, CancellationToken ct)
    {
        using var response = await Client().PostAsync(Auth("api/accounts/oauth/revoke"), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = refreshToken,
            ["token_type_hint"] = "refresh_token",
            ["client_id"] = clientId
        }), ct);
        await _openAi.AnsweredAsync(response, ct);
    }

    // The models OpenAI lists for the plan to choose among, in its order.
    public async Task<IReadOnlyList<ChatGptPlanModel>> ModelsAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(Settings.ApiUrl), "models"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await Client().SendAsync(request, ct);
        var body = await _openAi.AnsweredAsync(response, ct);
        return body?["models"] is JsonArray models
            ?
            [
                .. models.OfType<JsonObject>()
                    .Where(model => OAuthProvider.Text(model["visibility"]) is null or "list")
                    .Select(model => OAuthProvider.Text(model["slug"]) is { Length: > 0 } name
                        ? new ChatGptPlanModel(name, Number(model["context_window"]), Efforts(model["supported_reasoning_levels"]))
                        : null)
                    .OfType<ChatGptPlanModel>()
            ]
            : throw new HttpRequestException("OpenAI's model list is not one");
    }

    // Null is an ID token that does not say, to this attempt, who signed in.
    public async Task<ChatGptIdentity?> IdentityAsync(string? idToken, string clientId, string nonce, CancellationToken ct) =>
        await OAuthProvider.IdentityAsync(
            Client(), Auth(".well-known/jwks.json"), Settings.Issuer, clientId, nonce, idToken, clock.Time.GetUtcNow(), ct) is { } token
            ? new ChatGptIdentity(token.Subject, OAuthProvider.Claim(token, "email"))
            : null;

    private Task<OAuthTokens> TokensAsync(Dictionary<string, string> form, CancellationToken ct) =>
        _openAi.TokensAsync(Client(), Auth("api/accounts/oauth/token"), form, ct);

    private static int? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static IReadOnlyList<string>? Efforts(JsonNode? node) =>
        node is JsonArray levels
            ? [.. levels.OfType<JsonObject>().Select(level => OAuthProvider.Text(level["effort"])).OfType<string>()]
            : null;

    private Uri Auth(string path) => new(new Uri(Settings.AuthUrl), path);

    private HttpClient Client()
    {
        var client = http.CreateClient(ClientName);
        client.Timeout = Settings.Timeout;
        return client;
    }
}