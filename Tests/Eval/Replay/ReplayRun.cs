using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tests.Eval.Replay;

// A wording measured on one step: a request a run sent, sent again as it was and once per wording changed in it, as
// many times each, and what the model did next. Nothing the model asks for is run, so a step costs one model call
// and needs no stack, where a scenario's whole turn costs a dozen of each.
public static class ReplayRun
{
    public const string Variable = "ZIGGURAT_EVAL_REPLAY";
    public const string AsSent = "as sent";

    // Enough to end within a minute or two, few enough that a provider does not answer 429.
    private const int AtOnce = 6;

    private static readonly TimeSpan _answerWithin = TimeSpan.FromMinutes(3);

    public static string? WhyNot(bool armed, string? key, string? spec) =>
        !armed ? EvalGate.Reason
        : string.IsNullOrWhiteSpace(spec) ? $"A replay sends one request again: set {Variable}=<spec.json> (ReplaySpec)."
        : key is null ? "openRouter:apiKey is not set in user secrets"
        : null;

    public static async Task<ReplayResult> RunAsync(ReplaySpec spec, string apiUrl, string key, CancellationToken ct)
    {
        var sent = spec.Sent();
        var wanted = spec.Wanted is { } pattern ? new Regex(pattern, RegexOptions.Multiline) : null;
        var bodies = spec.Variants
            .Select(variant => (variant.Name, Body: Changed(sent, variant).ToJsonString()))
            .Prepend((Name: AsSent, Body: sent))
            .ToList();
        using var http = new HttpClient { BaseAddress = new Uri(apiUrl), Timeout = _answerWithin };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        // Every wording's first run, then every one's second: a provider that slows or changes does it to all alike.
        var asked = Enumerable.Range(0, spec.Runs).SelectMany(_ => Enumerable.Range(0, bodies.Count)).ToList();
        var runs = new ReplayStep[asked.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, asked.Count),
            new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = ct },
            async (index, token) => runs[index] = await StepAsync(http, bodies[asked[index]].Body, token));

        return new ReplayResult(wanted is not null,
        [
            .. bodies.Select((body, variant) => new ReplayedVariant(
                body.Name,
                [.. runs.Where((_, index) => asked[index] == variant)],
                wanted))
        ]);
    }

    // Changed in every text the request holds, a tool's description and a result included; each wording it changes
    // must be there.
    public static JsonNode Changed(string sent, ReplayVariant variant) =>
        variant.Replace.Aggregate(JsonNode.Parse(sent)!, (request, change) =>
        {
            var places = 0;
            var changed = rewritten(request);
            return places > 0
                ? changed!
                : throw new InvalidOperationException($"'{variant.Name}' changes \"{change.Old}\", which is nowhere in the request.");

            JsonNode? rewritten(JsonNode? node)
            {
                switch (node)
                {
                    case JsonObject members:
                        return new JsonObject(members.Select(member => KeyValuePair.Create(member.Key, rewritten(member.Value))));
                    case JsonArray items:
                        return new JsonArray([.. items.Select(rewritten)]);
                    case JsonValue value when value.TryGetValue<string>(out var text) && text.Contains(change.Old, StringComparison.Ordinal):
                        places++;
                        return JsonValue.Create(text.Replace(change.Old, change.New, StringComparison.Ordinal));
                    default:
                        return node?.DeepClone();
                }
            }
        });

    // How likely a difference at least so large is where the wording makes none: Fisher's exact test, both ways.
    public static double Chance(int before, int runsBefore, int after, int runsAfter)
    {
        var all = before + after;
        double likelihood(int first) => first < 0 || first > runsBefore || all - first < 0 || all - first > runsAfter
            ? 0
            : Math.Exp(Ways(runsBefore, first) + Ways(runsAfter, all - first) - Ways(runsBefore + runsAfter, all));
        var seen = likelihood(before);
        return Math.Min(1, Enumerable.Range(0, all + 1).Select(likelihood).Where(other => other <= seen * (1 + 1e-9)).Sum());
    }

    private static double Ways(int of, int choose) =>
        Enumerable.Range(1, choose).Sum(n => Math.Log(of - choose + n) - Math.Log(n));

    private static async Task<ReplayStep> StepAsync(HttpClient http, string body, CancellationToken ct)
    {
        try
        {
            using var response = await http.PostAsync("responses", new StringContent(body, Encoding.UTF8, "application/json"), ct);
            var answer = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return ReplayStep.Failed($"{(int)response.StatusCode}: {answer.ReplaceLineEndings(" ").Trim()}");
            }

            return Completed(answer) is { } completed
                ? ReplayStep.Of(completed)
                : ReplayStep.Failed("the answer ended before it was complete");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return ReplayStep.Failed(ex.Message);
        }
    }

    // The whole response, from the stream the request asked for or as it is.
    private static JsonObject? Completed(string answer) =>
        answer.TrimStart().StartsWith('{')
            ? JsonNode.Parse(answer) as JsonObject
            : answer.Split('\n')
                .Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
                .Select(line => JsonNode.Parse(line["data: ".Length..]))
                .FirstOrDefault(e => e?["type"]?.GetValue<string>() == "response.completed")?["response"] as JsonObject;
}

// What a model did next: a line per call, `<tool> <arguments>`, then what it said.
public sealed record ReplayStep(string Kind, string Text, string? Problem, decimal Cost, string? Model)
{
    public static ReplayStep Failed(string problem) => new("", "", problem, 0, null);

    public static ReplayStep Of(JsonObject response)
    {
        var output = (response["output"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var calls = output.Where(item => item["type"]?.GetValue<string>() == "function_call")
            .Select(call => (Tool: call["name"]!.GetValue<string>().Split("__")[^1], Arguments: call["arguments"]?.GetValue<string>()))
            .ToList();
        var said = string.Concat(output.SelectMany(item => (item["content"] as JsonArray ?? []).Select(part => part?["text"]?.GetValue<string>())));
        return new ReplayStep(
            calls.Count == 0 ? "reply" : string.Join(" + ", calls.Select(call => call.Tool)),
            string.Join('\n', calls.Select(call => $"{call.Tool} {call.Arguments}").Append(said).Where(line => line.Length > 0)),
            null,
            response["usage"]?["cost"]?.GetValue<decimal>() ?? 0,
            response["model"]?.GetValue<string>());
    }
}

public sealed record ReplayedVariant(string Name, IReadOnlyList<ReplayStep> Runs, Regex? Looked)
{
    private IEnumerable<ReplayStep> Steps => Runs.Where(run => run.Problem is null);

    public int Answered => Steps.Count();
    public int Wanted => Looked is null ? 0 : Steps.Count(step => Looked.IsMatch(step.Text));

    public IReadOnlyList<(string Kind, int Count)> NextSteps =>
        [.. Steps.CountBy(step => step.Kind).OrderByDescending(kind => kind.Value).ThenBy(kind => kind.Key).Select(kind => (kind.Key, kind.Value))];
}

public sealed record ReplayResult(bool Looked, IReadOnlyList<ReplayedVariant> Variants)
{
    // A table of the wordings, each against the request as sent, then every step in full.
    public string Report()
    {
        var baseline = Variants[0];
        var every = Variants.SelectMany(variant => variant.Runs).ToList();
        var report = new StringBuilder()
            .AppendLine($"Served by {string.Join(", ", every.Select(run => run.Model).OfType<string>().Distinct())}; "
                        + string.Create(CultureInfo.InvariantCulture, $"cost ${every.Sum(run => run.Cost):0.####}"))
            .AppendLine()
            .AppendLine("| Wording | Answered | Wanted | Chance alone | Next step |")
            .AppendLine("| --- | --- | --- | --- | --- |");
        Variants.Select(variant => $"| {variant.Name} | {variant.Answered} of {variant.Runs.Count} | "
                                   + (!Looked || variant.Answered == 0 ? "–" : $"{variant.Wanted} ({100 * variant.Wanted / variant.Answered}%)") + " | "
                                   + (!Looked || variant == baseline || variant.Answered == 0 || baseline.Answered == 0
                                       ? "–"
                                       : ReplayRun.Chance(baseline.Wanted, baseline.Answered, variant.Wanted, variant.Answered)
                                           .ToString("0.###", CultureInfo.InvariantCulture)) + " | "
                                   + $"{string.Join(", ", variant.NextSteps.Select(step => $"{step.Kind} ×{step.Count}"))} |")
            .ToList().ForEach(row => report.AppendLine(row));
        foreach (var variant in Variants)
        {
            report.AppendLine().AppendLine($"## {variant.Name}");
            variant.Runs.Select((run, index) => $"\n### Run {index + 1}\n\n```\n{run.Problem ?? run.Text}\n```").ToList()
                .ForEach(run => report.AppendLine(run));
        }

        return report.ToString();
    }
}