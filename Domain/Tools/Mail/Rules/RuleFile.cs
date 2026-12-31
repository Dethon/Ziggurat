using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Rules;

// A rule as its file under rules/ holds it. What is left out is null: as it was, or as a new rule has it.
public sealed record RuleFile
{
    public const string Example = """
        {
          "when": { "from": ["facturas@iberdrola.es"], "subject_contains": ["factura", "recibo"] },
          "unless": { "importance": "high" },
          "do": { "move_to": "Facturas/Luz", "mark_read": true }
        }
        """;

    // Told in place of a folder's path, and read back as the folder it was.
    public const string FolderGone = "(a folder no longer there)";

    private const string When = "when";
    private const string Unless = "unless";
    private const string Do = "do";

    // Told of a rule and not written.
    private static readonly IReadOnlyList<string> _told = ["in_error", "read_only", "only_in_outlook"];

    private static readonly JsonSerializerOptions _written =
        new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonDocumentOptions _read =
        new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false };

    public string? Name { get; private init; }
    public bool? IsOn { get; private init; }
    public int? Order { get; private init; }
    public IReadOnlyList<RuleTerm>? Conditions { get; private init; }
    public IReadOnlyList<RuleTerm>? Exceptions { get; private init; }
    public IReadOnlyList<RuleTerm>? Actions { get; private init; }

    public override string ToString() => nameof(RuleFile);

    // `folderOf`: the path of a folder by its provider's id.
    public static string Write(MailRule rule, Func<string, string?> folderOf)
    {
        var written = new JsonObject { ["name"] = rule.Name, ["on"] = rule.IsOn, ["order"] = rule.Order };
        foreach (var (name, terms, kinds) in new[]
                 {
                     (When, rule.When, RuleTerms.Conditions), (Unless, rule.Unless, RuleTerms.Conditions), (Do, rule.Do, RuleTerms.Actions)
                 }.Where(part => part.Item1 != Unless || part.Item2.Count > 0))
        {
            written[name] = new JsonObject(
                from kind in kinds
                from term in terms
                where term.Name == kind.Name
                select KeyValuePair.Create(kind.Name, Written(kind, term, folderOf)));
        }

        foreach (var (name, holds) in new[] { ("in_error", rule.IsInError), ("read_only", rule.IsReadOnly) }.Where(mark => mark.Item2))
        {
            written[name] = holds;
        }

        if (rule.Unknown.Count > 0)
        {
            written["only_in_outlook"] = new JsonArray([.. rule.Unknown.Select(one => (JsonNode)one)]);
        }

        return written.ToJsonString(_written) + "\n";
    }

    private static JsonNode? Written(RuleTermKind kind, RuleTerm term, Func<string, string?> folderOf) => kind.Takes switch
    {
        RuleValue.Flag => true,
        RuleValue.Number => long.Parse(term.Values[0], CultureInfo.InvariantCulture),
        RuleValue.OneOf => term.Values[0],
        RuleValue.Folder => folderOf(term.Values[0]) ?? FolderGone,
        _ => new JsonArray([.. term.Values.Select(value => (JsonNode)value)])
    };

    // `folderAt`: the provider's id of the folder a path names. `was`: the rule this is written over.
    public static FsResult<RuleFile> Parse(string content, Func<string, string?> folderAt, string folders, MailRule? was)
    {
        JsonObject? said;
        try
        {
            said = JsonNode.Parse(content, documentOptions: _read) as JsonObject;
        }
        catch (JsonException ex)
        {
            return Refused($"A rule is JSON, and this is none: {ex.Message}");
        }

        if (said is null)
        {
            return Refused("A rule is one JSON object.");
        }

        if (said.Select(part => part.Key).FirstOrDefault(name => name is not ("name" or "on" or "order" or When or Unless or Do) && !_told.Contains(name)) is
            { } unknown)
        {
            return Refused($"A rule has no '{unknown}'. It has name, on, order, {When}, {Unless} and {Do}.");
        }

        if (said["on"] is { } on && on.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            return Refused("'on' is true or false.");
        }

        if (said["order"] is { } order && !(order.GetValueKind() == JsonValueKind.Number && order.AsValue().TryGetValue<int>(out var at) && at > 0))
        {
            return Refused("'order' is a whole number from 1: the rules run from the lowest on.");
        }

        if (said["name"] is { } name && name.GetValueKind() != JsonValueKind.String)
        {
            return Refused("'name' is a text.");
        }

        var parts = new Dictionary<string, IReadOnlyList<RuleTerm>?>();
        foreach (var (part, kinds, had) in new[]
                 {
                     (When, RuleTerms.Conditions, was?.When), (Unless, RuleTerms.Conditions, was?.Unless), (Do, RuleTerms.Actions, was?.Do)
                 })
        {
            if (!Terms(said, part, kinds, folderAt, folders, had).TryGetValue(out var terms, out var wrong))
            {
                return new FsResult<RuleFile>.Err(wrong);
            }

            parts[part] = terms.Said;
        }

        return new FsResult<RuleFile>.Ok(new RuleFile
        {
            Name = said["name"]?.GetValue<string>().Trim(),
            IsOn = said["on"]?.GetValue<bool>(),
            Order = said["order"]?.GetValue<int>(),
            Conditions = parts[When],
            Exceptions = parts[Unless],
            Actions = parts[Do]
        });
    }

    private static FsResult<Part> Terms(
        JsonObject rule, string part, IReadOnlyList<RuleTermKind> kinds, Func<string, string?> folderAt, string folders, IReadOnlyList<RuleTerm>? had)
    {
        if (!rule.TryGetPropertyValue(part, out var said) || said is null)
        {
            return new FsResult<Part>.Ok(new Part(null));
        }

        if (said is not JsonObject terms)
        {
            return wrong($"'{part}' is an object, of what it {(part == Do ? "does" : "looks at")} and with which values.");
        }

        var read = new List<RuleTerm>();
        foreach (var (name, value) in terms)
        {
            if (kinds.FirstOrDefault(kind => kind.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } kind)
            {
                return wrong($"There is no '{name}' in '{part}'. There is {string.Join(", ", kinds.Where(one => !one.IsRefused).Select(one => one.Name))}.");
            }

            var given = value switch
            {
                JsonArray several when kind.Takes is RuleValue.Words or RuleValue.People or RuleValue.PartsOfAddresses => several.ToList(),
                _ => [value]
            };
            var values = new List<string>();
            foreach (var one in given)
            {
                var (kept, why) = Value(kind, one, folderAt, folders, had);
                if (kept is null)
                {
                    return wrong($"'{name}' in '{part}' {why}");
                }

                values.Add(kept);
            }

            if (values.Count == 0)
            {
                return wrong($"'{name}' in '{part}' is empty: leave it out.");
            }

            read.Add(new RuleTerm(kind.Name, values));
        }

        return new FsResult<Part>.Ok(new Part(read));

        static FsResult<Part> wrong(string message) => FsError.Fail<Part>(ToolError.Codes.InvalidArgument, message, $"As:\n{Example}");
    }

    private static (string? Kept, string Why) Value(
        RuleTermKind kind, JsonNode? said, Func<string, string?> folderAt, string folders, IReadOnlyList<RuleTerm>? had)
    {
        var given = said?.GetValueKind();
        var text = given == JsonValueKind.String ? said!.GetValue<string>().Trim() : null;
        return kind.Takes switch
        {
            RuleValue.Flag => given == JsonValueKind.True ? ("true", "") : (null, "is true or left out. To hold a rule to what is not there, put it in 'unless'."),
            RuleValue.Number => given == JsonValueKind.Number && said!.AsValue().TryGetValue<int>(out var number) && number >= 0
                ? (number.ToString(CultureInfo.InvariantCulture), "")
                : (null, "is a whole number of KB."),
            RuleValue.OneOf => kind.Choices.FirstOrDefault(choice => choice.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } choice
                ? (choice, "")
                : (null, $"is one of {string.Join(", ", kind.Choices)}."),
            RuleValue.People => AddressText.Of(text ?? "") is { } address
                ? (address.Address, "")
                : (null, $"is an address, or several: '{text}' is none. For a part of one, as a domain, there are from_contains and to_contains."),
            // Outlook takes any other letter and keeps a question mark for it, which no address has.
            RuleValue.PartsOfAddresses when text is { Length: > 0 } => text.ToLowerInvariant() is var part
                && (part.All(letter => char.IsAscii(letter) && !char.IsWhiteSpace(letter))
                    || had?.Any(term => term.Name == kind.Name && term.Values.Contains(part)) == true)
                    ? (part, "")
                    : (null, $"looks at the address, and never at the name: '{text}' is in none. Give an address they write from or a part of it, as @iberdrola.es."),
            RuleValue.Folder => text is null ? (null, "is a folder's path, as under folders/.")
                : text == FolderGone && had?.FirstOrDefault(term => term.Name == kind.Name) is { } before ? (before.Values[0], "")
                : folderAt(text) is { } folder ? (folder, "")
                : (null, $"names a folder there is not: {text}. Make it first with ./new_folder. {folders}"),
            _ => text is { Length: > 0 } ? (text, "") : (null, "is a text, or several.")
        };
    }

    private static FsResult<RuleFile> Refused(string message) => FsError.Fail<RuleFile>(ToolError.Codes.InvalidArgument, message, $"As:\n{Example}");

    private sealed record Part(IReadOnlyList<RuleTerm>? Said);
}