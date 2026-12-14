using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Accounts.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Tests.Integration.Fixtures;

// Sign in with ChatGPT answered in process, never the real one: OpenAI's token exchange, refresh,
// revocation, signing keys and model list, as its documentation says they answer. Approve stands for the
// owner on OpenAI's page. A refresh token is spent by its refresh, and presented twice ends the session.
public sealed class FakeChatGpt : IAsyncDisposable
{
    public const string ClientId = "oaiapp_test";

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "test-key" };
    private readonly ConcurrentDictionary<string, Grant> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _refreshed = new();
    private readonly ConcurrentQueue<string> _revoked = new();
    private WebApplication _app = null!;
    private int _port;
    private int _issued;
    private int _clients;

    public string Root => $"http://127.0.0.1:{_port}/";

    public IReadOnlyList<string> Models { get; set; } = ["gpt-6-luna", "gpt-6-sol"];

    public string Scope { get; set; } = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";

    // What every token and model request is answered instead, until cleared.
    public (HttpStatusCode Status, string Body)? Refusing { get; set; }

    public HttpStatusCode? ModelsRefusing { get; set; }

    public DateTimeOffset IdTokenExpires { get; set; } = AccountsServer.StartedAt.AddYears(1);

    public string Issuer { get; set; } = "https://auth.openai.com";

    public string AccessToken => $"access-{_issued}";

    public string RefreshToken => $"refresh-{_issued}";

    public IReadOnlyList<string> Refreshed => [.. _refreshed];

    public IReadOnlyList<string> Revoked => [.. _revoked];

    public ChatGptPlanSettings Settings => new() { AuthUrl = Root, ApiUrl = $"{Root}v1/" };

    public static async Task<FakeChatGpt> StartAsync()
    {
        var fake = new FakeChatGpt();
        (fake._port, fake._app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            var app = builder.Build();
            app.MapPost("/api/accounts/oauth/token", async (HttpContext http, CancellationToken ct) =>
                fake.Token(await http.Request.ReadFormAsync(ct)));
            app.MapPost("/api/accounts/oauth/revoke", async (HttpContext http, CancellationToken ct) =>
            {
                fake._revoked.Enqueue((await http.Request.ReadFormAsync(ct))["token"].ToString());
                return fake.Refusing is { } refusing ? Answer(refusing) : Results.Ok();
            });
            app.MapGet("/.well-known/jwks.json", (HttpContext _, CancellationToken _) => Results.Json(new
            {
                keys = new[] { Jwk(fake._key) }
            }));
            app.MapGet("/v1/models", (HttpContext http, CancellationToken _) =>
                fake.ModelsRefusing is { } status ? Results.StatusCode((int)status)
                : http.Request.Headers.Authorization != $"Bearer {fake.AccessToken}" ? Results.Unauthorized()
                : Results.Json(new
                {
                    models = fake.Models.Append("hidden-model").Select(slug => new
                    {
                        slug,
                        visibility = slug == "hidden-model" ? "hide" : "list",
                        context_window = 400_000,
                        supported_reasoning_levels = new[] { new { effort = "low" }, new { effort = "high" } }
                    })
                }));
            return app;
        });
        return fake;
    }

    // The owner allowing it on the page they were sent to: the address their browser is sent back to.
    public string Approve(string page, string subject = "user-1", string email = "ana@example.com", string? nonce = null)
    {
        var asked = QueryHelpers.ParseQuery(new Uri(page).Query);
        var registered = asked["client_id"].ToString() == "dynamic_agent_client"
            ? Interlocked.Increment(ref _clients) is 1 and var first ? ClientId : $"{ClientId}_{_clients}"
            : asked["client_id"].ToString();
        var code = $"code-{Guid.NewGuid():N}";
        _codes[code] = new Grant(registered, asked["code_challenge"].ToString(), asked["redirect_uri"].ToString(), subject, email,
            nonce ?? asked["nonce"].ToString());
        return $"{asked["redirect_uri"]}?code={code}&state={asked["state"]}&client_id={registered}";
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        TestPort.Release(_port);
    }

    private IResult Token(IFormCollection form)
    {
        if (Refusing is { } refusing)
        {
            return Answer(refusing);
        }

        if (form["grant_type"] == "refresh_token")
        {
            _refreshed.Enqueue(form["refresh_token"].ToString());
            return form["refresh_token"] == RefreshToken ? Issue(null) : Refused("refresh_token_reused");
        }

        return _codes.TryRemove(form["code"].ToString(), out var grant)
               && form["client_id"] == grant.ClientId
               && form["redirect_uri"] == grant.RedirectUri
               && WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) == grant.Challenge
            ? Issue(grant)
            : Refused("invalid_grant");
    }

    private IResult Issue(Grant? grant)
    {
        Interlocked.Increment(ref _issued);
        return Results.Json(new Dictionary<string, object?>
        {
            ["access_token"] = AccessToken,
            ["refresh_token"] = RefreshToken,
            ["id_token"] = grant is null ? null : IdToken(grant),
            ["token_type"] = "bearer",
            ["expires_in"] = 3600,
            ["scope"] = Scope
        });
    }

    private string IdToken(Grant grant) => new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(
        new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = grant.ClientId,
            Expires = IdTokenExpires.UtcDateTime,
            Claims = new Dictionary<string, object> { ["sub"] = grant.Subject, ["email"] = grant.Email, ["nonce"] = grant.Nonce },
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256)
        });

    private static object Jwk(RsaSecurityKey key)
    {
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(key);
        return new { kty = jwk.Kty, kid = jwk.Kid, use = "sig", alg = "RS256", n = jwk.N, e = jwk.E };
    }

    private static IResult Refused(string code) => Results.Json(new { error = code }, statusCode: StatusCodes.Status400BadRequest);

    private static IResult Answer((HttpStatusCode Status, string Body) answer) =>
        Results.Text(answer.Body, "application/json", Encoding.UTF8, (int)answer.Status);

    private sealed record Grant(string ClientId, string Challenge, string RedirectUri, string Subject, string Email, string Nonce);
}