using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.FileSystem;
using Domain.Json;
using Microsoft.Extensions.AI;

namespace Domain.Agents;

// What a tool answered: what it says, the pictures, clips and sounds it shows the model, and what each rests
// under. The one reader of the shapes an answer comes in, which are the same while its turn runs and once the
// history hands it back (ConversationJson): words, content parts, or the JSON a tool of the agent's own gave.
//
// A picture is shown by an envelope the answer holds, never by its bytes: they are taken out before anything
// keeps the answer (WithoutPictures), rest in the agent's own store, and go back beside the envelope on the
// way to the model (ReadImageHydration, docs/adr/0029).
public sealed class ToolResult
{
    private const string BetweenBlocks = "\n\n";
    private const string UnannouncedLabel = "an image the tool returned";

    private readonly string _callId;

    // One or the other: what it says, in the parts it came in, or the JSON it is.
    private readonly IReadOnlyList<AIContent> _parts = [];
    private readonly JsonElement? _own;
    private readonly bool _refused;
    private readonly Lazy<JsonNode?> _json;

    private ToolResult(string callId, object? answer)
    {
        _callId = callId;
        _json = new Lazy<JsonNode?>(() =>
            _own is { } own ? Parsed(own.GetRawText())
            : Text.TrimStart() is ['{', ..] or ['[', ..] ? Parsed(Text)
            : null);
        switch (answer)
        {
            case null or JsonElement { ValueKind: JsonValueKind.Null }:
                break;
            case string words:
                _parts = [new TextContent(words)];
                break;
            case JsonElement { ValueKind: JsonValueKind.String } words:
                _parts = [new TextContent(words.GetString())];
                break;
            case AIContent part:
                _parts = [part];
                break;
            case IEnumerable<AIContent> parts:
                _parts = [.. parts];
                break;
            // The client hands a server's refusal over as the protocol's own result, and the model is sent that JSON.
            case JsonElement refusal when Says(refusal, "isError"):
                _refused = true;
                _parts = [.. WordsOf(refusal)];
                break;
            default:
                _own = answer as JsonElement? ?? JsonSerializer.SerializeToElement(answer, AIJsonUtilities.DefaultOptions);
                break;
        }
    }

    public static ToolResult Of(FunctionResultContent answer) => new(answer.CallId, answer.Result);

    // Everything it says, as one text. A picture or a file still in it is named by its type.
    public string Text => field ??= _own is { } json
        ? JsonSerializer.Serialize(json)
        : string.Join(BetweenBlocks, _parts.Select(Said));

    // The JSON it is, or its words are; null where they are any other words.
    public JsonNode? Json => _json.Value;

    // Why the call failed, or null: what its envelope says, whoever's tool wrote it, or else what the server
    // refused it with.
    public ToolFailure? Failure =>
        !_refused ? ToolFailure.Of(Json)
        : _parts.Select(part => ToolFailure.Of(Parsed(Said(part)))).FirstOrDefault(failure => failure is not null)
          ?? new ToolFailure(null, Text, Hinted: false);

    // What it shows the model, in order. Each envelope is strict about its own shape, so no other tool's answer
    // passes for one, and one that says its picture was not shown is none: the tool refused, and why has not changed.
    internal IReadOnlyList<ReadImageReference> Shown => field ??= _own is { } json
        ? Says(json, "shown") ? [.. FileRead(Json) is { } file ? [file] : PagePictures()] : []
        : !_refused && _parts.All(IsWords) ? [.. PagePictures()] : [];

    // The file it put in front of the person, or null: nothing of it is shown to the model.
    internal FsShownFileResult? ForThePerson =>
        _own is { } json && Says(json, "shownToPerson") ? FsShownFileResult.TryRead(Json) : null;

    // An MCP server's answer as the conversation holds it. What the server said in several blocks is one text:
    // the shape the evals measured the model reading, and the one its pictures are counted in.
    public static object? Joined(object? answer) =>
        answer is IReadOnlyCollection<AIContent> { Count: > 1 } blocks && blocks.All(IsWords) ? JoinedText(blocks) : answer;

    // The same with its pictures taken out, each to rest under the key its envelope is found by from then on. One
    // the server announced by no envelope is given one: bytes nothing in the answer names are bytes no send can find.
    // Beside anything that is neither words nor a picture they all stay, since what was left would be read by nobody.
    public static (object? Answer, IReadOnlyList<(string Key, ReadImage Picture)> Pictures) WithoutPictures(string callId, object? answer)
    {
        IReadOnlyList<AIContent> blocks = answer switch
        {
            AIContent block => [block],
            IEnumerable<AIContent> several => [.. several],
            _ => []
        };
        if (!blocks.Any(IsPicture) || !blocks.All(block => IsWords(block) || IsPicture(block)))
        {
            return (Joined(answer), []);
        }

        var words = new List<AIContent>();
        var pictures = new List<(string Key, ReadImage Picture)>();
        var taken = -1;

        // A loop: a picture is announced by the last envelope before it, unless a picture before it was.
        foreach (var block in blocks)
        {
            if (block is not DataContent picture)
            {
                words.Add(block);
                continue;
            }

            if (PageEnvelopes(JoinedText(words)).LastOrDefault() is not { Envelope: not null } announced || announced.Number <= taken)
            {
                words.Add(new TextContent(Announcing(picture)));
                announced = PageEnvelopes(JoinedText(words)).Last();
            }

            taken = announced.Number;
            pictures.Add((ReadImageKey.Numbered(callId, taken), new ReadImage
            {
                VirtualPath = announced.Envelope.Label, MediaType = picture.MediaType, Bytes = picture.Data.ToArray()
            }));
        }

        return (Joined(words), pictures);
    }

    private static string JoinedText(IEnumerable<AIContent> parts) => string.Join(BetweenBlocks, parts.Select(Said));

    private static string Said(AIContent part) => part switch
    {
        TextContent words => words.Text,
        DataContent data => $"[{data.MediaType}]",
        UriContent link => $"[{link.MediaType}]",
        _ => "[other content]"
    };

    private static bool IsWords(AIContent part) => part is TextContent;

    private static bool IsPicture(AIContent part) =>
        part is DataContent data && data.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    // Asked of the element before the envelopes are, which each throw at an answer that is not theirs.
    private static bool Says(JsonElement json, string shown) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(shown, out var said) && said.ValueKind == JsonValueKind.True;

    private static IEnumerable<AIContent> WordsOf(JsonElement refusal) =>
        refusal.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray().Select(block => new TextContent(StringOf(block, "text") ?? $"[{StringOf(block, "mimeType") ?? "other content"}]"))
            : [];

    private static string? StringOf(JsonElement json, string field) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(field, out var said) && said.ValueKind == JsonValueKind.String
            ? said.GetString()
            : null;

    // One field twice makes a node that throws at whoever looks into it, and so does half of a character: what is
    // around that one is still what the tool said.
    private static JsonNode? Parsed(string text)
    {
        try
        {
            return JsonNode.Parse(HalfCharacters.Replaced(text), documentOptions: WrittenJson.EachFieldOnce);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private ReadImageReference? FileRead(JsonNode? envelope)
    {
        if (FsVideoReadResult.TryRead(envelope) is { } video)
        {
            return new ReadImageReference(_callId, video.FilePath, ReadImageOrigin.Video,
                SizeBytes: video.ClipBytes ?? 0, MediaType: "video/mp4",
                Window: new ReadMediaWindow(video.FromSeconds ?? 0, video.ToSeconds ?? 0, video.Stills ?? 0, video.StillBytes ?? 0)
                {
                    StillSeconds = video.StillSeconds,
                    SoundBytes = video.SoundBytes ?? 0,
                    Heard = video.Heard is not null
                });
        }

        // A document's and a recording's before the image's, whose fields theirs include.
        if (FsDocumentReadResult.TryRead(envelope) is { } document)
        {
            return new ReadImageReference(_callId, document.FilePath, ReadImageOrigin.Document,
                SizeBytes: document.SizeBytes ?? 0, MediaType: document.MediaType, Pages: document.Pages ?? 0);
        }

        if (FsAudioReadResult.TryRead(envelope) is { } audio)
        {
            return new ReadImageReference(_callId, audio.FilePath, ReadImageOrigin.Audio,
                SizeBytes: audio.ClipBytes ?? 0, MediaType: "audio/mpeg",
                Window: new ReadMediaWindow(audio.FromSeconds ?? 0, audio.ToSeconds ?? 0, 0, 0));
        }

        return FsImageReadResult.TryRead(envelope) is { } image
            ? new ReadImageReference(_callId, image.FilePath, ReadImageOrigin.Mount,
                SizeBytes: image.SizeBytes ?? 0, MediaType: image.MediaType)
            : null;
    }

    private IEnumerable<ReadImageReference> PagePictures() =>
        PageEnvelopes(Text)
            .Where(page => page.Envelope.Shown)
            .Select(page => new ReadImageReference(
                _callId, page.Envelope.Label,
                page.Envelope.Screenshot is true ? ReadImageOrigin.Screenshot : ReadImageOrigin.Page,
                page.Number, page.Envelope.SizeBytes ?? 0, page.Envelope.MediaType));

    // The envelopes of a page's pictures in a text, each by its number: its place among the paragraphs that begin
    // as JSON, whichever they are. The answer's own envelope, one that says its picture was refused and any JSON
    // a page holds take a number and show nothing. Kept conversations hold no number, so this is what they count by.
    private static IEnumerable<(int Number, PageImageResult Envelope)> PageEnvelopes(string text) =>
        text.Split(BetweenBlocks)
            .Select(paragraph => paragraph.Trim())
            .Where(paragraph => paragraph.StartsWith('{'))
            .Index()
            .Select(paragraph => (Number: paragraph.Index, Envelope: PageImageResult.TryRead(Parsed(paragraph.Item))!))
            .Where(paragraph => paragraph.Envelope is not null);

    // As view_image writes one, so it is read as any other.
    private static string Announcing(DataContent picture) =>
        FsResultContract.ToNode(new PageImageResult
        {
            ImageRef = "(unlisted)",
            Label = UnannouncedLabel,
            MediaType = picture.MediaType,
            SizeBytes = picture.Data.Length,
            Shown = true
        }).ToJsonString();
}