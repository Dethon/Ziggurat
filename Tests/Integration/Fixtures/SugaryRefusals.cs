using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Integration.Fixtures;

// Why the Sugary server refused, as the wire says it. Every code is in Sugary.Client/src/cases/refusals.json with
// the facts it comes with, and the app's sentences are tested against that file (errors.test.ts), so each refusal
// is read here against it too: a sentence never waits for a fact the server does not send.
public static class SugaryRefusals
{
    private static readonly string[] _everyProblems = ["type", "title", "status", "detail", "traceId", "code"];

    public static JsonObject Cases() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            McpServerRegistrations.RepoRoot, "Sugary.Client", "src", "cases", "refusals.json")))!.AsObject();

    public static async Task<JsonNode> ShouldBeRefusedAsync(
        this HttpResponseMessage response, string code, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        response.StatusCode.ShouldBe(status);
        var problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        ((string?)problem["code"]).ShouldBe(code);
        problem["detail"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        problem.Select(field => field.Key).Except(_everyProblems)
            .ShouldBe(Cases()[code]!.AsObject().Select(fact => fact.Key), ignoreOrder: true);
        return problem;
    }

    public static async Task ShouldBeRefusedAsync(this HttpResponseMessage response, string code, string detail) =>
        (await response.ShouldBeRefusedAsync(code))["detail"]!.GetValue<string>().ShouldBe(detail);
}