using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Contacts;

// A contact as its file under contacts/ holds it, which is how it is kept and compared too: one contact is one text.
public static class ContactFile
{
    public const string DayFormat = "yyyy-MM-dd";

    public const string Example = """
        {
          "name": "Ana García",
          "emails": ["ana@example.com"],
          "mobile": "+34 600 000 000",
          "home_address": { "street": "Calle Mayor 1", "postal_code": "28013", "city": "Madrid" },
          "birthday": "1990-05-01",
          "notes": "The plumber's sister"
        }
        """;

    private static readonly JsonSerializerOptions _written =
        new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonDocumentOptions _read =
        new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false };

    public static string Write(MailContact contact) =>
        new JsonObject(
            from kind in ContactParts.All
            let values = contact.Of(kind.Name)
            where values.Count > 0
            select KeyValuePair.Create(kind.Name, Written(kind, values))).ToJsonString(_written) + "\n";

    // One kept here, as Write wrote it.
    public static MailContact Kept(string text, string id = "") =>
        Parse(text).TryGetValue(out var contact, out var wrong)
            ? contact with { Id = id }
            : throw new InvalidOperationException($"A contact kept here is none: {wrong.ErrorCode}");

    // A part said to be null or empty is one it has not.
    public static FsResult<MailContact> Parse(string content)
    {
        JsonObject? said;
        try
        {
            said = JsonNode.Parse(content, documentOptions: _read) as JsonObject;
        }
        catch (JsonException ex)
        {
            return Refused($"A contact is JSON, and this is none: {ex.Message}");
        }

        if (said is null)
        {
            return Refused("A contact is one JSON object.");
        }

        if (said.Select(part => part.Key).FirstOrDefault(name => ContactParts.All.All(kind => kind.Name != name)) is { } unknown)
        {
            return Refused($"A contact has no '{unknown}'. It has {string.Join(", ", ContactParts.All.Select(kind => kind.Name))}.");
        }

        var read = ContactParts.All.Select(kind => (Kind: kind, Is: ValuesOf(kind, said[kind.Name]))).ToList();
        return read.Where(part => part.Is.Values is null).Select(part => $"'{part.Kind.Name}' {part.Is.Why}").FirstOrDefault() is { } wrong
            ? Refused(wrong)
            : new FsResult<MailContact>.Ok(new MailContact("")
            {
                Parts = [.. read.Where(part => part.Is.Values!.Count > 0).Select(part => new ContactPart(part.Kind.Name, part.Is.Values!))]
            });
    }

    private static JsonNode? Written(ContactPartKind kind, IReadOnlyList<string> values) => kind.Takes switch
    {
        ContactValue.Text or ContactValue.Day => values[0],
        ContactValue.Address => new JsonObject(ContactParts.OfAnAddress.Zip(values)
            .Where(part => part.Second.Length > 0)
            .Select(part => KeyValuePair.Create(part.First, (JsonNode?)part.Second))),
        _ => new JsonArray([.. values.Select(value => (JsonNode)value)])
    };

    private static (IReadOnlyList<string>? Values, string Why) ValuesOf(ContactPartKind kind, JsonNode? said)
    {
        switch (kind.Takes)
        {
            case ContactValue.Text:
                return TextOf(said) is { } text ? (Listed(text), "") : (null, "is a text.");
            case ContactValue.Day:
                return TextOf(said) switch
                {
                    "" => ([], ""),
                    { } day when DateOnly.TryParseExact(day, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) => ([day], ""),
                    _ => (null, "is a day, as 1990-05-01.")
                };
            case ContactValue.Address:
                if (said is not (null or JsonObject)
                    || (said as JsonObject)?.Any(part => !ContactParts.OfAnAddress.Contains(part.Key) || TextOf(part.Value) is null) == true)
                {
                    return (null, $"is an object of {string.Join(", ", ContactParts.OfAnAddress)}, each a text.");
                }

                var parts = ContactParts.OfAnAddress.Select(part => TextOf(said?[part])!).ToList();
                return (parts.All(part => part.Length == 0) ? [] : parts, "");
            default:
                // One by itself stands for a list of one.
                var several = (said as JsonArray ?? [said?.DeepClone()]).Select(TextOf).ToList();
                if (several.Contains(null))
                {
                    return (null, "is a text, or several.");
                }

                IReadOnlyList<string> values = [.. several.OfType<string>().Where(value => value.Length > 0)];
                if (kind.Takes != ContactValue.Emails)
                {
                    return (values, "");
                }

                return values.FirstOrDefault(value => AddressText.Of(value) is null) is { } none
                    ? (null, $"are mail addresses, and '{none}' is none.")
                    : ([.. values.Select(value => AddressText.Of(value)!.Address)], "");
        }
    }

    // Null for what is no text; empty for what is not there.
    private static string? TextOf(JsonNode? said) => said?.GetValueKind() switch
    {
        null => "",
        JsonValueKind.String => said.GetValue<string>().ReplaceLineEndings("\n").Trim(),
        _ => null
    };

    private static IReadOnlyList<string> Listed(string text) => text.Length == 0 ? [] : [text];

    private static FsResult<MailContact> Refused(string message) =>
        FsError.Fail<MailContact>(ToolError.Codes.InvalidArgument, message, $"As:\n{Example}");
}