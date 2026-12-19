using System.Collections.Concurrent;
using Domain.Tools.Sugary.Estimation;
using Infrastructure.Agents.ChatClients;
using McpServerSugary.Channel;
using Tests.Eval.Fixtures;
using Tests.Eval.Harness;

namespace Tests.Eval.Sugary;

// The benchmark meals as turns of the shipped sugary agent. Each meal is one turn on a stack of
// its own, sent the way the Sugary channel sends an estimate — the standalone app's words for the
// meal, the meal_estimate format, the photos as attachments the channel holds — and read the way
// the channel reads the answer. Nothing about the agent is assembled here: the model, the
// reasoning effort, the prompt and the routing are the deployment's, with the model swapped for the
// one the pass names.
public static class SugaryBenchmark
{
    // The agent the Sugary channel's turns are routed to (agentDefaults.byChannel.sugary).
    public const string Agent = "sugary";

    // How many of a meal's photos to send. One unless asked: the standalone figures this tier is
    // compared with (about 13–14 g from a photo) were measured on one photo per meal, and four
    // angles of an `nvr` plate is a different measurement.
    public const string PhotosVariable = "ZIGGURAT_EVAL_SUGARY_PHOTOS";

    public static int PhotosPerCase(string? variable) =>
        int.TryParse(variable, out var photos) && photos > 0 ? photos : 1;

    // Whether each meal goes with its hint as the person's description: the few words she would type
    // beside the photo, which no public case carries as a description of its own. Off unless asked,
    // since the standalone figures were measured on the photo alone; a described pass is filed apart.
    public const string DescribedVariable = "ZIGGURAT_EVAL_SUGARY_DESCRIBED";

    public static bool Described(string? variable) =>
        variable?.Trim() is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    // Why this run is not the tier, or null when it is. The tier compares models, so it is asked
    // for with one named: a pass on whatever the definition ships would file a scorecard nobody
    // chose to compare. And a meal whose photo is not on disk would be estimated from the sentence
    // announcing it, so missing photos close the tier rather than lowering its score.
    public static string? WhyNot(bool armed, string? apiKey, string? model, int missingPhotos) =>
        !armed
            ? EvalGate.Reason
            : apiKey is null
                ? "openRouter:apiKey is not set in user secrets"
                : string.IsNullOrWhiteSpace(model)
                    ? $"the Sugary tier scores a model by name: set {EvalModel.Variable}=<openrouter id> " +
                      "(the shipped one is google/gemini-3.8-flash)"
                    : missingPhotos > 0
                        ? $"{missingPhotos} of the benchmark's photos and clips are not in {SugaryCases.Directory}: " +
                          "they are not in git, see Tests/Eval/Sugary/README.md for where they come from " +
                          "(the clips are made by Tests/Eval/Sugary/fetch-clips.sh)"
                        : null;

    // Every file the run would send: the photos it takes of each meal, and a filmed meal's clip and stills.
    public static int MissingPhotos(IEnumerable<SugaryCase> cases, int photosPerCase) =>
        cases.SelectMany(c => c.Photos.Take(photosPerCase).Concat(c.Clip is { } clip ? [clip] : []).Concat(c.Stills))
            .Count(file => !File.Exists(Path.Combine(SugaryCases.Directory, file)));

    // One meal as the scenario the harness runs. Only the turn is the meal's; the rest says what
    // a run of it is, since the benchmark reads its answer rather than checking a contract.
    public static Scenario ScenarioOf(SugaryCase meal, int photosPerCase, bool described = false)
    {
        var photos = meal.Photos.Take(photosPerCase).ToList();
        var description = meal.Description ?? (described ? meal.Hint : null);
        return new Scenario
        {
            Name = $"benchmark: {meal.Name}",
            AgentId = Agent,
            Turn = new EvalTurn
            {
                // English, as the standalone benchmark asked: the truth is in grams, not words.
                Text = MealTurn.Text(new MealInput(photos.Count, description, null, "en", Filmed: meal.Clip is not null)),
                Sender = SugaryChannel.Sender,
                Channel = Agent,
                ResponseFormat = MealEstimateSchema.Format,
                Attachments =
                [
                    .. photos.Select(photo => new EvalAttachment(Path.Combine(SugaryCases.Directory, photo), MediaType(photo))),
                    .. meal.Clip is { } clip ? Filmed(clip, meal.Stills) : []
                ]
            },
            Instant = EvalInstant.Evening,
            // The agent is offered no tools, so a meal is one answer and no call; any call shows on
            // the scorecard as over the ceiling rather than failing a meal that was estimated.
            CallCeiling = 0,
            CeilingReported = true,
            Group = meal.Set,
            Tier = EvalTier.Sugary
        };
    }

    // What one run of a meal produced, read as the channel would read it.
    public static SugaryReading Read(SugaryCase meal, Scenario scenario, Recording recording)
    {
        var (sent, served) = Seen(scenario.Turn, recording.AttachmentsServed);
        return recording.TimedOut
            ? SugaryReading.Failed(meal, $"the turn never finished within {scenario.Budget.TotalSeconds:0}s",
                recording.Elapsed, recording.Spend, sent)
            : recording.ProviderError is { } refused
                ? SugaryReading.Failed(meal, $"the provider refused the turn: {refused}", recording.Elapsed,
                    recording.Spend, sent)
                : SugaryReading.Of(meal, recording.Answer, recording.Elapsed, recording.Spend, sent, served);
    }

    // How many of the meal's pictures the model had to see, and how many it was served. A clip counts
    // once whichever way it went: as itself to a model that watches video, or as every one of its
    // stills to one that only sees pictures — the send gives one or the other, never both.
    private static (int Sent, int Served) Seen(EvalTurn turn, IReadOnlyList<string> served)
    {
        var references = EvalAttachments.References(turn);
        var clips = references.Where(r => r.Stills is not null).ToList();
        var stills = clips.SelectMany(c => c.Stills!).ToHashSet(StringComparer.Ordinal);
        var photos = references.Where(r => r.Stills is null && !stills.Contains(r.Id)).ToList();
        var watched = clips.Count(c => served.Contains(c.Id) || c.Stills!.Count > 0 && c.Stills.All(served.Contains));
        return (photos.Count + clips.Count, photos.Count(p => served.Contains(p.Id)) + watched);
    }

    // Every meal at once, each in a stack of its own: the gate EvalRun holds bounds how many stand
    // at a time (ZIGGURAT_EVAL_PARALLELISM), as it does for the scenarios. Read back in the cases'
    // order, so two passes list their meals the same way. A meal whose run throws is a failed meal
    // with the exception as its reason: one refusal must not lose the rest of a paid pass.
    public static async Task<SugaryPass> RunAsync(
        IReadOnlyList<SugaryCase> cases, int photosPerCase, bool described = false,
        Func<Scenario, Task<Recording>>? execute = null)
    {
        execute ??= EvalRun.ExecuteAsync;
        var recordings = new ConcurrentDictionary<int, Recording>();
        var readings = await Task.WhenAll(cases.Select(async (meal, index) =>
        {
            var scenario = ScenarioOf(meal, photosPerCase, described);
            try
            {
                var recording = await execute(scenario);
                recordings[index] = recording;
                return Read(meal, scenario, recording);
            }
            catch (Exception e)
            {
                return SugaryReading.Failed(
                    meal, $"the run threw {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}",
                    TimeSpan.Zero, Spend.Nothing, scenario.Turn.Attachments.Count);
            }
        }));

        var ordered = recordings.OrderBy(run => run.Key).Select(run => run.Value).ToList();
        return new SugaryPass(
            readings,
            ordered.Select(recording => recording.Route).LastOrDefault(route => route is not null),
            ordered.Select(recording => recording.PreloadModel).LastOrDefault(model => model is not null));
    }

    // The clip naming its stills, then the stills, as the Sugary channel sends a filmed meal.
    private static IReadOnlyList<EvalAttachment> Filmed(string clip, IReadOnlyList<string> stills)
    {
        var pictures = stills.Select(still => Path.Combine(SugaryCases.Directory, still)).ToList();
        return
        [
            new EvalAttachment(Path.Combine(SugaryCases.Directory, clip), "video/mp4", pictures),
            .. pictures.Select(still => new EvalAttachment(still, MediaType(still)))
        ];
    }

    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg"
    };
}

public sealed record SugaryPass(IReadOnlyList<SugaryReading> Readings, ServedRoute? Route, string? PreloadModel);