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

// Outlook answered in process, never the real one: Microsoft's sign-in for personal accounts, its token exchange,
// refresh and signing keys, as they were seen to answer on 2026-12-31. Approve and Decline stand
// for the person on Microsoft's page, and Revoke for one removing the app from their account there, which
// Microsoft tells nobody: the next refresh is refused.
public sealed class FakeOutlook : IAsyncDisposable
{
    public const string ClientId = "11111111-2222-3333-4444-555555555555";
    public const string ClientSecret = "outlook-client-secret";
    private const string Granted = "openid profile email Mail.ReadWrite Mail.Send MailboxSettings.ReadWrite Contacts.ReadWrite";

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "test-key" };
    private readonly ConcurrentDictionary<string, Grant> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _refreshTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _refreshed = new();
    private WebApplication _app = null!;
    private int _port;
    private int _issued;

    public string Root => $"http://127.0.0.1:{_port}/";

    public string Scope { get; set; } = Granted;

    // What every token request is answered instead, until cleared.
    public (HttpStatusCode Status, string Body)? Refusing { get; set; }

    public string Issuer { get; set; } = new OutlookSettings().Issuer;

    // The refresh tokens presented, in order.
    public IReadOnlyList<string> Refreshed => [.. _refreshed];

    public IReadOnlyList<string> Issued =>
        [.. Enumerable.Range(1, _issued).SelectMany(n => new[] { $"outlook-access-{n}", $"outlook-refresh-{n}" })];

    public OutlookSettings Settings => new() { ClientId = ClientId, ClientSecret = ClientSecret, AuthUrl = Root };

    public static async Task<FakeOutlook> StartAsync()
    {
        var fake = new FakeOutlook();
        (fake._port, fake._app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            var app = builder.Build();
            app.MapPost("/oauth2/v2.0/token", async (HttpContext http, CancellationToken ct) =>
                fake.Token(await http.Request.ReadFormAsync(ct)));
            app.MapGet("/discovery/v2.0/keys", (HttpContext _, CancellationToken _) => Results.Json(new
            {
                keys = new[] { Jwk(fake._key) }
            }));
            return app;
        });
        return fake;
    }

    // The address the person's browser is sent back to once they allow it.
    public string Approve(string page, string account = "ana@outlook.example", string? nonce = null)
    {
        var asked = QueryHelpers.ParseQuery(new Uri(page).Query);
        var code = $"code-{Guid.NewGuid():N}";
        _codes[code] = new Grant(
            asked["client_id"].ToString(), asked["code_challenge"].ToString(), asked["redirect_uri"].ToString(), account,
            nonce ?? asked["nonce"].ToString());
        return $"{asked["redirect_uri"]}?code={code}&state={asked["state"]}";
    }

    public static string Decline(string page)
    {
        var asked = QueryHelpers.ParseQuery(new Uri(page).Query);
        return $"{asked["redirect_uri"]}?error=access_denied&error_description=declined&state={asked["state"]}";
    }

    public void Revoke(string account = "ana@outlook.example")
    {
        foreach (var token in _refreshTokens.Where(t => t.Value == account).Select(t => t.Key).ToList())
        {
            _refreshTokens.TryRemove(token, out _);
        }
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
            return Results.Text(refusing.Body, "application/json", Encoding.UTF8, (int)refusing.Status);
        }

        if (form["client_id"] != ClientId || form["client_secret"] != ClientSecret)
        {
            return Results.Json(new { error = "invalid_client" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (form["grant_type"] == "refresh_token")
        {
            var presented = form["refresh_token"].ToString();
            _refreshed.Enqueue(presented);
            return _refreshTokens.TryRemove(presented, out var account) ? Issue(account, null) : InvalidGrant();
        }

        return _codes.TryRemove(form["code"].ToString(), out var grant)
               && form["client_id"] == grant.ClientId
               && form["redirect_uri"] == grant.RedirectUri
               && WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) == grant.Challenge
            ? Issue(grant.Account, grant)
            : InvalidGrant();
    }

    private IResult Issue(string account, Grant? grant)
    {
        var number = Interlocked.Increment(ref _issued);
        _refreshTokens[$"outlook-refresh-{number}"] = account;
        return Results.Json(new Dictionary<string, object?>
        {
            ["access_token"] = $"outlook-access-{number}",
            ["refresh_token"] = $"outlook-refresh-{number}",
            ["id_token"] = grant is null ? null : IdToken(grant),
            ["token_type"] = "Bearer",
            ["expires_in"] = 3599,
            ["scope"] = Scope
        });
    }

    private string IdToken(Grant grant) => new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(
        new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = grant.ClientId,
            Expires = AccountsServer.StartedAt.AddYears(1).UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = $"subject of {grant.Account}", ["preferred_username"] = grant.Account, ["email"] = grant.Account,
                ["nonce"] = grant.Nonce
            },
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256)
        });

    private static object Jwk(RsaSecurityKey key)
    {
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(key);
        return new { kty = jwk.Kty, kid = jwk.Kid, use = "sig", n = jwk.N, e = jwk.E };
    }

    private static IResult InvalidGrant() =>
        Results.Json(new { error = "invalid_grant", error_codes = new[] { 70000 } }, statusCode: StatusCodes.Status400BadRequest);

    private sealed record Grant(string ClientId, string Challenge, string RedirectUri, string Account, string Nonce);
}