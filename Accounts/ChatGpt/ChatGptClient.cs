using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Accounts.Settings;
using Domain.DTOs;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Accounts.ChatGpt;

// What OpenAI answered a sign-in or a refresh with. Never printed: it is the household's plan.
public sealed record ChatGptTokens(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("id_token")] string? IdToken,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("scope")] string? Scope)
{
    public override string ToString() => nameof(ChatGptTokens);
}

public sealed record ChatGptIdentity(string Subject, string? Email);

// OpenAI refused, with the code it gave: Ends says the sign-in is over and only a person signing in
// again mends it. An outage is never one of these but an HttpRequestException, so nothing is forgotten
// for a network failure.
public sealed class ChatGptRefusedException(string code, bool ends) : Exception($"OpenAI refused ({code})")
{
    public string Code { get; } = code;
    public bool Ends { get; } = ends;
}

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

    private static readonly HashSet<string> _ended = new(StringComparer.Ordinal)
    {
        "invalid_grant", "invalid_refresh_token", "token_expired", "refresh_token_expired",
        "refresh_token_invalidated", "refresh_token_reused"
    };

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
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
            ["ext_agent_host_id"] = hostId,
            // Named once, when the tool is registered; after that its name is the person's to have changed.
            ["agent_name_hint"] = account is null ? Settings.AppName : null,
            ["login_hint"] = account?.Email
        };
        return QueryHelpers.AddQueryString(Auth("api/accounts/authorize").AbsoluteUri, query.Where(p => p.Value is not null));
    }

    public Task<ChatGptTokens> ExchangeAsync(string clientId, string code, string verifier, CancellationToken ct) =>
        TokensAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = Settings.RedirectUri,
            ["resource"] = Settings.Resource
        }, ct);

    public Task<ChatGptTokens> RefreshAsync(string clientId, string refreshToken, CancellationToken ct) =>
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
        await AnsweredAsync(response, ct);
    }

    // The models OpenAI lists for the plan to choose among, in its order.
    public async Task<IReadOnlyList<ChatGptPlanModel>> ModelsAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(Settings.ApiUrl), "models"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await Client().SendAsync(request, ct);
        var body = await AnsweredAsync(response, ct);
        return body?["models"] is JsonArray models
            ?
            [
                .. models.OfType<JsonObject>()
                    .Where(model => Text(model["visibility"]) is null or "list")
                    .Select(model => Text(model["slug"]) is { Length: > 0 } name
                        ? new ChatGptPlanModel(name, Number(model["context_window"]), Efforts(model["supported_reasoning_levels"]))
                        : null)
                    .OfType<ChatGptPlanModel>()
            ]
            : throw new HttpRequestException("OpenAI's model list is not one");
    }

    // Who signed in, from the ID token alone and only once it verifies: signed by OpenAI, for this
    // client, still valid, and answering this very attempt. Null is a token that does not.
    public async Task<ChatGptIdentity?> IdentityAsync(string? idToken, string clientId, string nonce, CancellationToken ct)
    {
        using var response = await Client().GetAsync(Auth(".well-known/jwks.json"), ct);
        response.EnsureSuccessStatusCode();
        var keys = new JsonWebKeySet(await response.Content.ReadAsStringAsync(ct));
        var validated = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = Settings.Issuer,
            ValidAudience = clientId,
            IssuerSigningKeys = keys.GetSigningKeys(),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            // On this service's clock, which a test moves.
            LifetimeValidator = (_, expires, _, parameters) =>
                expires is { } until && clock.Time.GetUtcNow().UtcDateTime < until + parameters.ClockSkew
        });
        return validated is { IsValid: true, SecurityToken: JsonWebToken token }
               && Claim(token, "nonce") == nonce
               && Claim(token, "sub") is { Length: > 0 } subject
            ? new ChatGptIdentity(subject, Claim(token, "email"))
            : null;
    }

    private async Task<ChatGptTokens> TokensAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var response = await Client().PostAsync(Auth("api/accounts/oauth/token"), new FormUrlEncodedContent(form), ct);
        var body = await AnsweredAsync(response, ct);
        try
        {
            return body.Deserialize<ChatGptTokens>() is { AccessToken.Length: > 0, ExpiresIn: > 0 } tokens
                ? tokens
                : throw new HttpRequestException("OpenAI answered with no access token");
        }
        catch (JsonException)
        {
            throw new HttpRequestException("OpenAI's token answer does not read");
        }
    }

    // The body of an answer that stood. What is said of one that did not is its status and its code,
    // never its words, which could repeat what was sent.
    private static async Task<JsonNode?> AnsweredAsync(HttpResponseMessage response, CancellationToken ct)
    {
        JsonNode? body = null;
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            body = text.Length == 0 ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            // Nothing to read a code from: the status alone says what it was.
        }

        if (response.IsSuccessStatusCode)
        {
            return body;
        }

        var status = (int)response.StatusCode;
        if (status >= 500 || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
        {
            throw new HttpRequestException($"OpenAI could not answer ({status})", null, response.StatusCode);
        }

        var code = body is JsonObject refused
            ? Text(refused["error"]) ?? Text((refused["error"] as JsonObject)?["code"]) ?? Text(refused["code"])
            : null;
        throw new ChatGptRefusedException(code ?? $"{status}", code is not null && _ended.Contains(code));
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static IReadOnlyList<string>? Efforts(JsonNode? node) =>
        node is JsonArray levels
            ? [.. levels.OfType<JsonObject>().Select(level => Text(level["effort"])).OfType<string>()]
            : null;

    private static string? Claim(JsonWebToken token, string name) =>
        token.TryGetPayloadValue<string>(name, out var value) ? value : null;

    private Uri Auth(string path) => new(new Uri(Settings.AuthUrl), path);

    private HttpClient Client()
    {
        var client = http.CreateClient(ClientName);
        client.Timeout = Settings.Timeout;
        return client;
    }
}