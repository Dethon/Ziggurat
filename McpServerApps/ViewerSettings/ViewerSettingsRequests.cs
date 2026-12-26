using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Calls;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.ViewerSettings;

// A page reading and saving its viewer's own settings (POST /_settings/<operation>). Nothing a page sends says whose
// they are, and nothing of them is logged. A check's page is answered as a real one would be, from its viewport's own
// (CheckRecord): nobody's are read or changed.
public sealed class ViewerSettingsRequests(ViewerSettingsStore store, AppsSettings settings, TimeProvider clock) : IPageCallKind
{
    private const string Nothing = "{}";

    // One broken loop is one app session, whatever it would save.
    private readonly SessionMinutes _saved = new(clock, settings.ViewerSettings.PerSessionPerMinute, OriginAnswer.Envelope(
        StatusCodes.Status429TooManyRequests, AppViewerSettings.TooOften(settings.ViewerSettings.PerSessionPerMinute)));

    // A check lists neither (what a page saved, it reads back), so one refused is a failed request of its report.
    IReadOnlyList<PageCall> IPageCallKind.Calls =>
    [
        new()
        {
            Path = $"{AppViewerSettings.OriginPath}/{AppViewerSettings.Operations.Get}",
            Kind = AppErrors.Kinds.Settings,
            MaxBytes = Nothing.Length,
            Shape = body => Encoding.UTF8.GetString(body) == Nothing ? Nothing : null,
            Malformed = Malformed(ToolError.Result(
                ToolError.Codes.InvalidArgument, $"{AppViewerSettings.Operations.Get} takes {Nothing}: no person.")),
            Unchecked = PageCall.Alike("nothing was done", "Try again in a moment."),
            Answer = async (asked, ct) =>
                Ok(Value(await store.ReadAsync(asked.App, asked.Session.Person, asked.Session.Origin.Preview, ct))),
            Mocked = (_, viewport) => Ok(Mocked(Value(viewport.Settings)))
        },
        new()
        {
            Path = $"{AppViewerSettings.OriginPath}/{AppViewerSettings.Operations.Set}",
            Kind = AppErrors.Kinds.Settings,
            MaxBytes = settings.ViewerSettings.MaxBytes,
            Shape = body => KeptJson.Of(body, settings.ViewerSettings.MaxBytes),
            Malformed = Malformed(AppViewerSettings.Takes(settings.ViewerSettings.MaxBytes)),
            Unchecked = PageCall.Alike("nothing was done", "Try again in a moment."),
            Rate = _saved,
            Answer = SaveAsync,
            Mocked = (asked, viewport) =>
            {
                viewport.Settings = Kept(asked);
                return Ok(Mocked([]));
            }
        }
    ];

    private async Task<OriginAnswer> SaveAsync(PageRequest asked, CancellationToken ct) =>
        await store.SaveAsync(asked.App, asked.Session.Person, asked.Session.Origin.Preview, Kept(asked), ct)
            ? Ok([])
            : OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity,
                ToolError.Result(ToolError.Codes.NotFound, "This app was removed."));

    // What to keep: null forgets them.
    private static string? Kept(PageRequest asked)
    {
        var json = (string)asked.Said!;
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

    private static OriginAnswer Malformed(ToolErrorResult error) =>
        OriginAnswer.Envelope(StatusCodes.Status400BadRequest, error);
}