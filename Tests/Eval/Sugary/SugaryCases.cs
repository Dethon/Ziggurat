using System.Text.Json;
using Tests.Eval.Harness;

namespace Tests.Eval.Sugary;

// What reached the model: photos alone, or a clip (with the photos beside it). The scorecard keeps
// the two apart, because the gain video bought on the standalone benchmark came from the meals it
// was filmed for and would be hidden inside an average over both.
public enum SugaryInput
{
    Photo,
    Video
}

// One benchmark meal with known carbs, as the standalone Sugary benchmark wrote it
// (eval/external/cases.json there, copied here unchanged; video-cases.json films its 14 Nutrition5k
// dishes again, from the same dataset, with the same truth). `Carbs` is the truth the estimate is
// scored against: available carbohydrate with fibre excluded. The README beside the file says how
// each set's truth was obtained and what that means for its score.
public sealed record SugaryCase
{
    public required string Name { get; init; }

    public required string Set { get; init; }

    // Relative to the cases file. Not in git: the photos are fetched and placed by hand.
    public IReadOnlyList<string> Photos { get; init; } = [];

    // A short film around the plate, relative to the cases file (video-cases.json's cases).
    public string? Clip { get; init; }

    // Stills of the same plate the clip stands for, sent instead of it to a model that only sees
    // pictures, as the Sugary channel sends the stills it takes from a clip.
    public IReadOnlyList<string> Stills { get; init; } = [];

    // What the person typed. Null on every public case: the photo is what is measured.
    public string? Description { get; init; }

    public string? Hint { get; init; }

    public double Carbs { get; init; }

    // The published figure before fibre was subtracted, kept so the subtraction can be checked.
    public double? TotalCarbs { get; init; }

    // The edible weight on the plate, which the estimate's weights are compared with.
    public double? Grams { get; init; }

    // Every food with its weight, as the dataset recorded it.
    public string? Truth { get; init; }

    // What the photo shows that its recorded truth contradicts (disputed.json), or null. The case is
    // kept and scored apart, so the set stays the standalone's.
    public string? Disputed { get; init; }

    public SugaryInput Input => Clip is null ? SugaryInput.Photo : SugaryInput.Video;

    // Whether every food of the meal was weighed, so its score is accuracy; otherwise it is agreement
    // with what the eater recorded.
    public bool Weighed => SugaryCases.WeighedSets.Contains(Set);

    // How the scorecard counts the meal's truth: weighed, recorded by the eater, or recorded and
    // contradicted by its own photo.
    public string TruthKind => Disputed is not null ? "disputed" : Weighed ? "weighed" : "recorded";
}

public static class SugaryCases
{
    // Beside this code, in the working tree: the case files travel with the tier, and only the
    // photos they name stay out of git.
    public static string Directory { get; } =
        Path.Combine(RepositoryRoot.Path, "Tests", "Eval", "Sugary");

    public static string PhotoDirectory => Path.Combine(Directory, "photos");

    // The sets whose truth was weighed (README.md): `snap`'s is the eater's own food record, and
    // several of its records plainly disagree with their photos.
    public static IReadOnlySet<string> WeighedSets { get; } = new HashSet<string>(["n5k", "nvr"], StringComparer.Ordinal);

    // The photographed meals, then the filmed ones, with the disputes marked on them by name.
    private static readonly Lazy<IReadOnlyList<SugaryCase>> _shipped =
        new(() => Disputing(
        [
            .. Parse(File.ReadAllText(Path.Combine(Directory, "cases.json"))),
            .. Parse(File.ReadAllText(Path.Combine(Directory, "video-cases.json")))
        ], File.ReadAllText(Path.Combine(Directory, "disputed.json"))));

    public static IReadOnlyList<SugaryCase> Shipped => _shipped.Value;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    // Refused whole when a case has no truth: a missing `carbs` would read as zero, and a meal
    // scored against zero grams is an error the size of the meal that nothing would explain.
    public static IReadOnlyList<SugaryCase> Parse(string json)
    {
        var rows = JsonSerializer.Deserialize<List<Row>>(json, _json) ?? [];
        var unscorable = rows.Where(row => row.Carbs is null || string.IsNullOrWhiteSpace(row.Name)
                                                             || string.IsNullOrWhiteSpace(row.Set)).ToList();
        if (unscorable.Count > 0)
        {
            throw new InvalidDataException(
                "these cases have no name, set or carbs to score against: "
                + string.Join(", ", unscorable.Select(row => row.Name ?? "(unnamed)")));
        }

        return
        [
            .. rows.Select(row => new SugaryCase
            {
                Name = row.Name!,
                Set = row.Set!,
                Photos = row.Photos ?? [],
                Clip = row.Clip,
                Stills = row.Stills ?? [],
                Description = row.Description,
                Hint = row.Hint,
                Carbs = row.Carbs!.Value,
                TotalCarbs = row.TotalCarbs,
                Grams = row.Grams,
                Truth = row.Truth
            })
        ];
    }

    // Marks each case a dispute names with its reason. Refused whole when a dispute names no case: a
    // renamed case would otherwise quietly return to the score it was taken out of.
    public static IReadOnlyList<SugaryCase> Disputing(IReadOnlyList<SugaryCase> cases, string json)
    {
        var disputes = (JsonSerializer.Deserialize<List<Dispute>>(json, _json) ?? [])
            .ToDictionary(dispute => dispute.Name, dispute => dispute.Reason, StringComparer.Ordinal);
        var names = cases.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var unknown = disputes.Keys.Where(name => !names.Contains(name)).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidDataException("these disputes name no case: " + string.Join(", ", unknown));
        }

        return [.. cases.Select(c => disputes.TryGetValue(c.Name, out var reason) ? c with { Disputed = reason } : c)];
    }

    private sealed record Dispute(string Name, string Reason);

    private sealed record Row(
        string? Name, string? Set, IReadOnlyList<string>? Photos, string? Clip, IReadOnlyList<string>? Stills,
        string? Description,
        string? Hint, double? Carbs, double? TotalCarbs, double? Grams, string? Truth);
}