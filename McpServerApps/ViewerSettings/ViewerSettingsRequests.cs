using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Checks;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.ViewerSettings;

// A page reading and saving its viewer's own settings, once AppPages has settled who they are and that they
// may open the app. Nothing a page sends says whose they are, and nothing of them is logged.
//
// A check's page (its session's own proof says so, and nothing it sends) is answered as a real one would be,
// from its viewport's own (CheckWrites): nobody's are read or changed.
public sealed class ViewerSettingsRequests(ViewerSettingsStore store, AppsSettings settings, TimeProvider clock)
{
    private const string Nothing = "{}";

    // One broken loop is one app session, whatever it would save.
    private readonly SessionMinutes _saved = new(clock, settings.ViewerSettings.PerSessionPerMinute);

    internal async Task<OriginAnswer> AnswerAsync(
        string operation, HttpRequest request, BuiltApp app, AppSession session, CancellationToken ct)
    {
        if (session is { Proof: ViewerProof.CheckCall, Writes: { } record })
        {
            return session.Refuses(AppErrors.Kinds.Settings)
                ? CheckRefusals.Answer(AppErrors.Kinds.Settings)
                : await MockedAsync(operation, request, record, ct);
        }

        if (session.Proof is not ViewerProof.Assertion)
        {
            return OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity, ToolError.PermissionDenied(
                "Only a signed-in viewer has settings.", "Open the app to use them."));
        }

        if (operation == AppViewerSettings.Operations.Get)
        {
            return await IsNothingAsync(request, ct)
                ? Ok(Value(await store.ReadAsync(app, session.Person, session.Origin.Preview, ct)))
                : TakesNothing(operation);
        }

        var (json, refused) = await ToSaveAsync(request, request.Cookies[AppSessions.CookieName] ?? "", ct);
        return refused
               ?? (await store.SaveAsync(app, session.Person, session.Origin.Preview, json, ct)
                   ? Ok([])
                   : OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity,
                       ToolError.Result(ToolError.Codes.NotFound, "This app was removed.")));
    }

    private async Task<OriginAnswer> MockedAsync(string operation, HttpRequest request, CheckWrites record, CancellationToken ct)
    {
        if (operation == AppViewerSettings.Operations.Get)
        {
            return await IsNothingAsync(request, ct) ? Ok(Mocked(Value(record.Settings))) : TakesNothing(operation);
        }

        // Counted under its viewport, so a page behaves as it would at any one size.
        using var arrival = record.ArriveChange();
        var (json, refused) = await ToSaveAsync(
            request, $"{request.Cookies[AppSessions.CookieName]} viewport {arrival.Viewport}", ct);
        if (refused is null)
        {
            arrival.Settings = json;
        }

        return refused ?? Ok(Mocked([]));
    }

    // What to keep (null forgets them), or why nothing is. A save past the rate is judged no further.
    private async Task<(string? Json, OriginAnswer? Refused)> ToSaveAsync(HttpRequest request, string session, CancellationToken ct)
    {
        if (!_saved.Admitted(session))
        {
            return (null, OriginAnswer.Envelope(StatusCodes.Status429TooManyRequests, AppViewerSettings.TooOften(_saved.Limit)));
        }

        var limit = settings.ViewerSettings.MaxBytes;
        return await AppPages.BodyAsync(request, limit, ct) is { } body && KeptJson.Of(body, limit) is { } json
            ? (Kept(json), null)
            : (null, Malformed(AppViewerSettings.Takes(limit)));
    }

    private static async Task<bool> IsNothingAsync(HttpRequest request, CancellationToken ct) =>
        await AppPages.BodyAsync(request, Nothing.Length, ct) is { } body && Encoding.UTF8.GetString(body) == Nothing;

    private static string? Kept(string json)
    {
        using var value = JsonDocument.Parse(json);
        return value.RootElement.ValueKind == JsonValueKind.Null ? null : json;
    }

    private static JsonObject Value(string? json) =>
        new() { [AppViewerSettings.ValueField] = json is null ? null : JsonNode.Parse(json) };

    private static JsonObject Mocked(JsonObject answer)
    {
        answer[WriteMock.MockedField] = true;
        return answer;
    }

    private static OriginAnswer Ok(JsonObject answer) => OriginAnswer.Json(StatusCodes.Status200OK, answer);

    private static OriginAnswer TakesNothing(string operation) =>
        Malformed(ToolError.Result(ToolError.Codes.InvalidArgument, $"{operation} takes {Nothing}: no person."));

    private static OriginAnswer Malformed(ToolErrorResult error) =>
        OriginAnswer.Envelope(StatusCodes.Status400BadRequest, error);
}