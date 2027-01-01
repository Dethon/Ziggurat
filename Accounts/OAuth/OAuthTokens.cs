using System.Text.Json.Serialization;

namespace Accounts.OAuth;

// What a provider answered a sign-in or a refresh with. Never printed: it is somebody's account there.
public sealed record OAuthTokens(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("id_token")] string? IdToken,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("scope")] string? Scope)
{
    public bool Allows(params IEnumerable<string> scopes) =>
        scopes.All((Scope ?? "").Split(' ').Contains);

    public override string ToString() => nameof(OAuthTokens);
}

// The provider refused, with the code it gave: Ends says the sign-in is over and only a person signing in
// again mends it. An outage is never one of these but an HttpRequestException, so nothing is forgotten
// for a network failure.
public sealed class OAuthRefusedException(string provider, string code, bool ends) : Exception($"{provider} refused ({code})")
{
    public string Code { get; } = code;
    public bool Ends { get; } = ends;
}