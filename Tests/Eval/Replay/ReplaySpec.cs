using System.Text.Json;
using System.Text.Json.Serialization;
using Tests.Eval.Harness;

namespace Tests.Eval.Replay;

// What to send again and how: a JSON file of the author's own, named by ReplayRun.Variable.
//
//   { "requests": "a-failed-run.requests.br",   beside its dump in .eval-output/, relative to this file
//     "request": 3,                             which of them, as the dump numbers them; the last unless named
//     "runs": 12,                               of each wording
//     "wanted": "^file_read ",                  what the next step should be, a regex over its lines
//     "variants": [ { "name": "says where", "replace": [ { "old": "exact words", "new": "others" } ] } ] }
public sealed record ReplaySpec
{
    public required string Requests { get; init; }
    public int? Request { get; init; }
    public int Runs { get; init; } = 12;
    public string? Wanted { get; init; }
    public required IReadOnlyList<ReplayVariant> Variants { get; init; }

    [JsonIgnore]
    public string Path { get; private init; } = "";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static ReplaySpec Read(string path) =>
        JsonSerializer.Deserialize<ReplaySpec>(File.ReadAllText(path), _json)! with { Path = System.IO.Path.GetFullPath(path) };

    // The request it names, as it was sent.
    public string Sent()
    {
        var sent = RequestLog.Read(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, Requests));
        var asked = Request ?? sent.Count - 1;
        return asked >= 0 && asked < sent.Count
            ? sent[asked]
            : throw new InvalidOperationException($"{Requests} holds {sent.Count} requests, numbered from 0; there is no {asked}.");
    }
}

public sealed record ReplayVariant(string Name, IReadOnlyList<Replacement> Replace);

public sealed record Replacement(string Old, string New);