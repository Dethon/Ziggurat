using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Metrics;

namespace Tests.Eval.Harness;

// The judged half of a run: rubric checks a deterministic matcher cannot make, graded by a model
// that is not the one under test. The judge reads one run's material — turn, reply, calls,
// delegations, changed files — and answers one rubric with a JSON verdict. It runs inside the
// same k-of-N policy as everything else; there is no separate tier.
public static class Judge
{
    // Pinned deliberately, and to a different vendor than the deployment's model: two scorecards
    // are only a diff if the grader held still, and a judge that upgrades alongside the agent
    // grades every bump with a different eye. Bump it on purpose, never as a side effect.
    public const string Model = "anthropic/claude-sonnet-5";

    // What one call or file may cost the judge's context. Arguments carry page bodies and notes
    // carry whole recipes; the judgement is about shape, not about the middle of the payload.
    private const int ArgumentCap = 2_000;
    private const int FileCap = 4_000;

    private const string SystemPrompt =
        "You are grading one recorded run of an assistant against one rubric. Grade ONLY what "
        + "the rubric asks — not style, not other rules, not what you would have done. Answer "
        + "with exactly one JSON object: {\"pass\": true|false, \"reason\": \"one sentence\"}. "
        + "If the material does not contain what the rubric needs, fail and say what is missing.";

    public static async Task<IReadOnlyList<string>> FailuresAsync(
        Scenario scenario, Recording recording, string apiKey, HttpMessageHandler? transport = null)
    {
        using var client = new HttpClient(
            transport ?? new SocketsHttpHandler(), disposeHandler: transport is null)
        {
            BaseAddress = new Uri("https://openrouter.ai/api/v1/")
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var verdicts = new List<string>();
        foreach (var check in ScenarioChecks.JudgedNow(scenario, recording))
        {
            var verdict = await AskAsync(
                client, SystemPrompt, Material(scenario, recording, check), recording, ParseVerdict);
            if (verdict is null)
            {
                // Never a pass: a judge outage grading everything green would hide a regression
                // behind a network blip, which is the one thing a check must not do.
                verdicts.Add($"judged '{check.Claim}': the judge could not answer after a retry");
            }
            else if (!verdict.Pass)
            {
                verdicts.Add($"judged '{check.Claim}': {verdict.Reason}");
            }
        }

        return verdicts;
    }

    // The graded question: the same material, a number instead of a verdict. The anchors are in
    // the instruction because a judge left to its own scale puts everything between six and
    // eight, and a scale nobody uses the ends of cannot separate two models.
    private const string GradePrompt =
        "You are grading one recorded run of an assistant on one dimension of quality. Score ONLY "
        + "what the rubric asks — not style, not other qualities, not what you would have done. "
        + "The score is an integer from 0 to 10: 0 is nothing the rubric asks for, 5 is about half "
        + "of it or all of it with a serious flaw, 10 is all of it with nothing wrong. Use the "
        + "whole scale. Answer with exactly one JSON object: "
        + "{\"score\": 0-10, \"reason\": \"one sentence\"}. If the material does not contain "
        + "what the rubric needs, score what is there and say what is missing.";

    // One dimension of one run. Null where the judge could not answer after a retry — never a
    // zero: an outage scored as nothing would make a network blip a model's research score.
    public static async Task<GradeMark?> GradeAsync(
        Scenario scenario, Recording recording, JudgedGrade grade, string apiKey,
        HttpMessageHandler? transport = null)
    {
        using var client = new HttpClient(
            transport ?? new SocketsHttpHandler(), disposeHandler: transport is null)
        {
            BaseAddress = new Uri("https://openrouter.ai/api/v1/")
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var score = await AskAsync(
            client, GradePrompt, Material(scenario, recording, grade.Rubric), recording, ParseScore);

        return score is null ? null : new GradeMark(grade.Dimension, score.Value, score.Reason);
    }

    // Everything the judge is shown, in one string a test can pin. The material is the whole
    // world: the judge knows nothing about the suite, so a fact the rubric needs and the material
    // lacks is a fail by instruction.
    public static string Material(Scenario scenario, Recording recording, JudgedCheck check) =>
        Material(scenario, recording, check.Rubric, check.AnswerAlone);

    public static string Material(Scenario scenario, Recording recording, string rubric, bool answerAlone = false)
    {
        var calls = recording.Calls.Count == 0
            ? "- none"
            : string.Join("\n", recording.Calls.Select(call =>
                $"- {call.ToolName} {Capped(call.Arguments, ArgumentCap)}"));

        // A real worker is shown by its own answer; a canned one by the one line every stub gave.
        var delegations = recording.Delegations.Count == 0
            ? ""
            : "\n## Work handed to workers\n"
              + string.Join("\n", recording.Delegations.Select(d => d.Answer is null
                  ? $"- {d.ProfileId} was told: \"{d.Prompt}\""
                  : $"- {d.ProfileId} was told: \"{d.Prompt}\"\n  and answered: \"{Capped(d.Answer, FileCap)}\""))
              + (recording.Delegations.Any(d => d.Answer is null)
                  ? $"\n(every worker answered: \"{scenario.WorkerAnswer}\")\n"
                  : "\n");

        // Whether a delegated answer was read off a page or made up is in what the worker did.
        var workerCalls = recording.WorkerCalls.Count == 0
            ? ""
            : "\n## Tool calls the workers made\n"
              + string.Join("\n", recording.WorkerCalls.Select(call =>
                  $"- {call.ToolName} {Capped(call.Arguments, ArgumentCap)}"))
              + "\n";

        var changed = recording.FilesAfter.Keys.Union(recording.FilesBefore.Keys)
            .Where(path => recording.FilesBefore.GetValueOrDefault(path)
                           != recording.FilesAfter.GetValueOrDefault(path))
            .ToList();
        var files = changed.Count == 0
            ? ""
            : "\n## Files the turn changed\n"
              + string.Join("\n", changed.Select(path =>
                  $"### {path}\nBefore:\n```\n{Capped(recording.FilesBefore.GetValueOrDefault(path) ?? "(did not exist)", FileCap)}\n```\n"
                  + $"After:\n```\n{Capped(recording.FilesAfter.GetValueOrDefault(path) ?? "(deleted)", FileCap)}\n```"));

        return $"""
                ## Rubric
                {rubric}

                ## The user's turn
                {scenario.Turn.Text}

                {(answerAlone ? "## The assistant's answer" : "## The assistant's reply")}
                {(answerAlone ? recording.Answer ?? "" : recording.Reply)}

                ## Tool calls, in order
                {calls}
                {delegations}{workerCalls}{files}
                """;
    }

    // One retry, then a loud failure. The transient shapes worth absorbing are a non-200 and a
    // malformed body; anything past two attempts is an outage the run should report. A 429 is
    // not one of those: the judge runs beside k-of-N runs on the same key, so a rate limit here
    // is a scheduling fact, not an outage, and it gets its own budget — waited out for as long
    // as the provider asked, or seconds growing when it did not say.
    private const int Attempts = 2;
    private const int RateLimitAttempts = 4;
    private static readonly TimeSpan _rateLimitDelay = TimeSpan.FromSeconds(2);

    private static async Task<T?> AskAsync<T>(
        HttpClient client, string instruction, string material, Recording recording,
        Func<string?, T?> parse) where T : class
    {
        var misses = 0;
        var rateLimited = 0;
        while (misses < Attempts)
        {
            try
            {
                var body = new JsonObject
                {
                    ["model"] = Model,
                    ["temperature"] = 0,
                    // The judge is paid for out of the run's key, so its bill is the run's: the
                    // breakdown only arrives when asked for, and the recording is where it lands.
                    ["usage"] = new JsonObject { ["include"] = true },
                    ["messages"] = new JsonArray(
                        new JsonObject { ["role"] = "system", ["content"] = instruction },
                        new JsonObject { ["role"] = "user", ["content"] = material })
                };

                using var response = await client.PostAsync("chat/completions",
                    new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
                if (response.StatusCode == HttpStatusCode.TooManyRequests && rateLimited < RateLimitAttempts)
                {
                    rateLimited++;
                    await Task.Delay(response.Headers.RetryAfter?.Delta ?? _rateLimitDelay * rateLimited);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    misses++;
                    continue;
                }

                using var answered = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Charge(answered.RootElement, recording);
                var content = answered.RootElement
                    .GetProperty("choices")[0]
                    .GetProperty("message")
                    .GetProperty("content")
                    .GetString();

                if (parse(content) is { } answer)
                {
                    return answer;
                }

                misses++;
            }
            catch (Exception exception) when (
                exception is HttpRequestException or JsonException
                    or KeyNotFoundException or InvalidOperationException)
            {
                // Fall through to the retry; the second miss returns null and fails loudly.
                misses++;
            }
        }

        return null;
    }

    // What the router said this verdict cost, onto the recording of the run it graded. Tolerant
    // of a body with no usage at all: an answer that did not say what it cost is still an answer.
    private static void Charge(JsonElement answer, Recording recording)
    {
        if (!answer.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        recording.Publish(new TokenUsageEvent
        {
            Sender = "judge",
            Model = Model,
            InputTokens = Number(usage, "prompt_tokens"),
            OutputTokens = Number(usage, "completion_tokens"),
            Cost = usage.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number
                ? cost.GetDecimal()
                : 0m,
            CachedInputTokens =
                usage.TryGetProperty("prompt_tokens_details", out var details)
                && details.ValueKind == JsonValueKind.Object
                && details.TryGetProperty("cached_tokens", out var cached)
                && cached.ValueKind == JsonValueKind.Number
                    ? cached.GetInt64()
                    : null
        });
    }

    private static int Number(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : 0;

    // The verdict out of whatever prose the model wrapped it in: the first JSON object carrying a
    // boolean `pass`. A model that answered anything else has not answered.
    private static Verdict? ParseVerdict(string? content)
    {
        var start = content?.IndexOf('{') ?? -1;
        var end = content?.LastIndexOf('}') ?? -1;
        if (content is null || start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            using var verdict = JsonDocument.Parse(content[start..(end + 1)]);
            return verdict.RootElement.TryGetProperty("pass", out var pass)
                   && pass.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? new Verdict(
                    pass.GetBoolean(),
                    verdict.RootElement.TryGetProperty("reason", out var reason)
                        ? reason.GetString() ?? "no reason given"
                        : "no reason given")
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A whole number on the scale, or nothing. Off the scale is not clamped onto it: a judge
    // that answered fourteen did not read the instruction, and what it meant is not ours to say.
    private static Score? ParseScore(string? content)
    {
        var start = content?.IndexOf('{') ?? -1;
        var end = content?.LastIndexOf('}') ?? -1;
        if (content is null || start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            using var answer = JsonDocument.Parse(content[start..(end + 1)]);
            return answer.RootElement.TryGetProperty("score", out var score)
                   && score.ValueKind == JsonValueKind.Number
                   && score.GetDouble() is >= 0 and <= Grade.Scale and var value
                ? new Score(
                    value,
                    answer.RootElement.TryGetProperty("reason", out var reason)
                        ? reason.GetString() ?? "no reason given"
                        : "no reason given")
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Capped(string text, int cap) =>
        text.Length <= cap ? text : text[..cap] + "…(truncated)";

    private sealed record Verdict(bool Pass, string Reason);

    private sealed record Score(double Value, string Reason);
}