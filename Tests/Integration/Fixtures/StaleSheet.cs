using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;

namespace Tests.Integration.Fixtures;

// A Sugary sheet open on a record since before: what it opened with is the record as the server
// answered it, and every change it saves carries that beside it as `loaded` (McpServerSugary's
// StaleEdits).
public static class StaleSheet
{
    public static JsonObject Opened(JsonNode saved, params string[] fields) =>
        new(fields.Select(field => KeyValuePair.Create(field, saved[field]?.DeepClone())));

    public static JsonObject Changed(JsonObject opened, string field, JsonNode? value)
    {
        var change = (JsonObject)opened.DeepClone();
        change[field] = value;
        change["loaded"] = opened.DeepClone();
        return change;
    }

    // A clash is refused with the record as it is now, in the shape a save answers it: the sheet that
    // was refused shows it at once, with nothing read again.
    public static async Task ShouldBeRefusedWithAsync(this HttpResponseMessage response, JsonNode asItIsNow)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var current = (await response.Content.ReadFromJsonAsync<JsonNode>())!["current"];
        JsonNode.DeepEquals(current, asItIsNow).ShouldBeTrue(
            $"refused with {current?.ToJsonString() ?? "no record"}, where it is now {asItIsNow.ToJsonString()}");
    }
}