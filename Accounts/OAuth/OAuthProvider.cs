using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Accounts.OAuth;

// What this service's sign-ins at a provider have in common, whoever it is: `name` is what it is called where it
// refuses, and `ended` the codes by which it says a sign-in is over.
public sealed class OAuthProvider(string name, IReadOnlySet<string> ended)
{
    // Could not be reached or could not answer. A client's own timeout arrives as a cancellation, so nothing asked
    // of a provider here is asked on a caller's.
    public static bool Unreachable(Exception ex) => ex is HttpRequestException or SocketException or TaskCanceledException;

    // What proves an answer is to the attempt that asked: a state, a nonce, a code verifier.
    public static string Secret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    // The S256 code challenge of a verifier.
    public static string ChallengeOf(string verifier) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public async Task<OAuthTokens> TokensAsync(HttpClient client, Uri address, Dictionary<string, string> form, CancellationToken ct)
    {
        using var response = await client.PostAsync(address, new FormUrlEncodedContent(form), ct);
        var body = await AnsweredAsync(response, ct);
        try
        {
            return body.Deserialize<OAuthTokens>() is { AccessToken.Length: > 0, ExpiresIn: > 0 } tokens
                ? tokens
                : throw new HttpRequestException($"{name} answered with no access token");
        }
        catch (JsonException)
        {
            throw new HttpRequestException($"{name}'s token answer does not read");
        }
    }

    // The body of an answer that stood. What is said of one that did not is its status and its code,
    // never its words, which could repeat what was sent.
    public async Task<JsonNode?> AnsweredAsync(HttpResponseMessage response, CancellationToken ct)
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
            throw new HttpRequestException($"{name} could not answer ({status})", null, response.StatusCode);
        }

        var code = body is JsonObject refused
            ? Text(refused["error"]) ?? Text((refused["error"] as JsonObject)?["code"]) ?? Text(refused["code"])
            : null;
        throw new OAuthRefusedException(name, code ?? $"{status}", code is not null && ended.Contains(code));
    }

    // Who signed in, from the ID token alone and only once it verifies: signed by the provider, for this
    // client, still valid, and answering this very attempt. Null is a token that does not.
    public static async Task<JsonWebToken?> IdentityAsync(
        HttpClient client, Uri keys, string issuer, string clientId, string nonce, string? idToken, DateTimeOffset now, CancellationToken ct)
    {
        using var response = await client.GetAsync(keys, ct);
        response.EnsureSuccessStatusCode();
        var published = new JsonWebKeySet(await response.Content.ReadAsStringAsync(ct));
        var validated = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = issuer,
            ValidAudience = clientId,
            IssuerSigningKeys = published.GetSigningKeys(),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            // On this service's clock, which a test moves.
            LifetimeValidator = (_, expires, _, parameters) =>
                expires is { } until && now.UtcDateTime < until + parameters.ClockSkew
        });
        return validated is { IsValid: true, SecurityToken: JsonWebToken token }
               && Claim(token, "nonce") == nonce
               && token.Subject is { Length: > 0 }
            ? token
            : null;
    }

    public static string? Claim(JsonWebToken token, string name) =>
        token.TryGetPayloadValue<string>(name, out var value) ? value : null;

    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}