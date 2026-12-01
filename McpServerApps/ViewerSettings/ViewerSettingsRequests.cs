using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.ViewerSettings;

// A page reading and saving its viewer's own settings, once AppPages has settled who they are and that they
// may open the app. Nothing a page sends says whose they are, and nothing of them is logged.
public sealed class ViewerSettingsRequests(ViewerSettingsStore store, AppsSettings settings, TimeProvider clock)
{
    private const string Nothing = "{}";

    // One broken loop is one app session, whatever it would save.
    private readonly SessionMinutes _saved = new(clock, settings.ViewerSettings.PerSessionPerMinute);

    internal async Task<OriginAnswer> AnswerAsync(
        string operation, HttpRequest request, BuiltApp app, AppSession session, CancellationToken ct)
    {
        if (session.Proof is not ViewerProof.Assertion)
        {
            return OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity, ToolError.PermissionDenied(
                "Only a signed-in viewer has settings.", "Open the app to use them."));
        }

        if (operation == AppViewerSettings.Operations.Get)
        {
            return await IsNothingAsync(request, ct)
                ? Value(await store.ReadAsync(app, session.Person, session.Origin.Preview, ct))
                : Malformed(ToolError.Result(ToolError.Codes.InvalidArgument, $"{operation} takes {Nothing}: no person."));
        }

        if (!_saved.Admitted(request.Cookies[AppSessions.CookieName] ?? ""))
        {
            return OriginAnswer.Envelope(StatusCodes.Status429TooManyRequests, AppViewerSettings.TooOften(_saved.Limit));
        }

        if (await ValueOfAsync(request, ct) is not { } json)
        {
            return Malformed(AppViewerSettings.Takes(settings.ViewerSettings.MaxBytes));
        }

        return await store.SaveAsync(app, session.Person, session.Origin.Preview, Kept(json), ct)
            ? OriginAnswer.Json(StatusCodes.Status200OK, new JsonObject())
            : OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity,
                ToolError.Result(ToolError.Codes.NotFound, "This app was removed."));
    }

    private static async Task<bool> IsNothingAsync(HttpRequest request, CancellationToken ct) =>
        await AppPages.BodyAsync(request, Nothing.Length, ct) is { } body && Encoding.UTF8.GetString(body) == Nothing;

    private async Task<string?> ValueOfAsync(HttpRequest request, CancellationToken ct)
    {
        var limit = settings.ViewerSettings.MaxBytes;
        if (await AppPages.BodyAsync(request, limit, ct) is not { } body)
        {
            return null;
        }

        try
        {
            var json = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(body);
            return KeptJson.IsOne(json, limit) ? json : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string? Kept(string json)
    {
        using var value = JsonDocument.Parse(json);
        return value.RootElement.ValueKind == JsonValueKind.Null ? null : json;
    }

    private static OriginAnswer Value(string? json) => OriginAnswer.Json(StatusCodes.Status200OK,
        new JsonObject { [AppViewerSettings.ValueField] = json is null ? null : JsonNode.Parse(json) });

    private static OriginAnswer Malformed(ToolErrorResult error) =>
        OriginAnswer.Envelope(StatusCodes.Status400BadRequest, error);
}