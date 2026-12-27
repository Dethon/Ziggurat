using System.Text.Json;
using Accounts.Pages;
using Accounts.Sessions;
using Accounts.Settings;
using Fido2NetLib;

namespace Accounts.Passkeys;

// The calls the enrollment, sign-in and account pages' script makes: each ceremony's options, then
// the authenticator's answer. A finished enrollment or sign-in sets the session cookie, and each
// says where to go next.
public static class PasskeyEndpoints
{
    public const string RefusedLink = "This link can no longer be used.";

    // An invite to a household the operator suspended (OpenLink.Waits).
    public const string WaitingLink =
        "This household is suspended, so nobody can join it yet. Keep this link: once whoever runs this deployment resumes the household, this link opens again, if its week is not up.";
    public const string UnknownPasskey =
        "That passkey is not recognised here: it may have been revoked. Ask an owner of your household for a recovery link.";

    public const string DisabledAccount =
        "Your account is disabled, so it cannot sign in. Ask an owner of your household to re-enable it.";

    public sealed record EnrollmentOptionsRequest(string Token);

    public sealed record EnrollmentRequest(string Ceremony, AuthenticatorAttestationRawResponse Credential);

    public sealed record AdditionRequest(string Ceremony, AuthenticatorAttestationRawResponse Credential);

    public sealed record SignInRequest(string Ceremony, AuthenticatorAssertionRawResponse Credential, string? ReturnUrl);

    public static void Map(IEndpointRouteBuilder accounts)
    {
        var api = accounts.MapGroup("/api");

        api.MapPost("/enroll/options", async (EnrollmentOptionsRequest request, PasskeyCeremonies ceremonies, CancellationToken ct) =>
            await ceremonies.BeginEnrollmentAsync(request.Token, ct) switch
            {
                EnrollmentStart.Begun { Ceremony: var begun } => Begun(begun),
                EnrollmentStart.Waits => Refused(StatusCodes.Status403Forbidden, WaitingLink),
                _ => Refused(StatusCodes.Status410Gone, RefusedLink)
            });

        api.MapPost("/enroll", async (
            EnrollmentRequest request, HttpContext http, PasskeyCeremonies ceremonies, AccountsSettings settings,
            CancellationToken ct) =>
        {
            var session = await ceremonies.FinishEnrollmentAsync(
                request.Ceremony, request.Credential, http.Request.Headers.UserAgent.ToString(), ct);
            if (session is null)
            {
                return Refused(StatusCodes.Status400BadRequest, "The passkey was not added. Open the link again to retry.");
            }

            SessionCookie.Write(http.Response, settings, session.Token);
            return Results.Json(new { redirect = ReturnUrls.Resolve(settings, null) });
        });

        // Adding a passkey from the account page: the signed-in person's, never one the request names.
        api.MapPost("/passkeys/options", async (HttpContext http, PageGuard guard, PasskeyCeremonies ceremonies, CancellationToken ct) =>
        {
            var (viewer, refusal) = await guard.CheckAsync(http, AccountPage.Url, ownersOnly: false, ct);
            if (viewer is null)
            {
                return refusal!;
            }

            return await ceremonies.BeginAdditionAsync(viewer.UserId, ct) is { } begun ? Begun(begun) : Results.Unauthorized();
        });

        api.MapPost("/passkeys", async (
            AdditionRequest request, HttpContext http, PageGuard guard, PasskeyCeremonies ceremonies, CancellationToken ct) =>
        {
            var (viewer, refusal) = await guard.CheckAsync(http, AccountPage.Url, ownersOnly: false, ct);
            if (viewer is null)
            {
                return refusal!;
            }

            return await ceremonies.FinishAdditionAsync(viewer.UserId, request.Ceremony, request.Credential, ct)
                ? Results.Json(new { redirect = AccountPage.Url })
                : Refused(StatusCodes.Status400BadRequest, "The passkey was not added. Try again.");
        });

        api.MapPost("/sign-in/options", (PasskeyCeremonies ceremonies) => Begun(ceremonies.BeginSignIn()));

        api.MapPost("/sign-in", async (
            SignInRequest request, HttpContext http, PasskeyCeremonies ceremonies, AccountsSettings settings,
            CancellationToken ct) =>
        {
            switch (await ceremonies.FinishSignInAsync(
                        request.Ceremony, request.Credential, http.Request.Headers.UserAgent.ToString(), ct))
            {
                case SignInOutcome.SignedIn(var session):
                    SessionCookie.Write(http.Response, settings, session.Token);
                    return Results.Json(new { redirect = ReturnUrls.Resolve(settings, request.ReturnUrl) });
                case SignInOutcome.Disabled:
                    return Refused(StatusCodes.Status403Forbidden, DisabledAccount);
                default:
                    return Refused(StatusCodes.Status401Unauthorized, UnknownPasskey);
            }
        });
    }

    // The options go out as Fido2's own JSON, which is WebAuthn's encoding of them.
    private static IResult Begun(BegunCeremony begun) =>
        Results.Content(
            $$"""{"ceremony":{{JsonSerializer.Serialize(begun.Id)}},"options":{{begun.OptionsJson}}}""",
            "application/json");

    private static IResult Refused(int status, string error) => Results.Json(new { error }, statusCode: status);
}