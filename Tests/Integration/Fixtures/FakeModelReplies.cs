using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.Prompts;
using Domain.Tools.Ask;
using Domain.Tools.Todo;

namespace Tests.Integration.Fixtures;

// What the fake model says, as a pure function of the request it was sent: the suite's tests share
// one fake at once (the E2E stack's agent serves every test's turns), so an answer cannot come off a
// queue whose order belongs to whichever test asked first. The rules read the words the suite's tests
// already send — "reply with only the word X", "answer only OK", a demand to call the glob tool (after
// words, when told what to say first) or to read a file with file_read or show the person one with file_show, or to ask the person a question (whose answer is then said back), a very long story — and
// anything else gets one short sentence. Reasoning, where it is asked for, is a sentence too, and long
// for whoever says to "think at length".
public static partial class FakeModelReplies
{
    public const string ShortReply = "OK, noted.";

    public static readonly string Summary =
        "SUMMARY. " + string.Concat(Enumerable.Repeat("The person asked for the files, one search ran, and what it found was read. ", 6));

    // More than a page shows of reasoning before it is asked for whole, for whoever asks to "think at length".
    public static readonly string LongReasoning =
        string.Join(" ", Enumerable.Range(1, 40).Select(step => $"Step {step}: weighing what was asked against what is known so far."));

    // Whoever asks for it stops it, and it has to be still going by then: it is written by the clock, and beside a second
    // suite a page opened again on it took longer to start than the thirty seconds it once was. One nothing stops ends.
    public const int StoryChunks = 3000;
    public static readonly TimeSpan StoryChunkDelay = TimeSpan.FromMilliseconds(100);

    // What a provider says mid-answer, under a 200, when it cannot finish it.
    public const string Overloaded = "Our servers are currently overloaded. Please try again later.";

    // What a provider says of a request holding something it cannot read, for as long as the conversation holds it.
    public const string Unreadable = "input_image image_url could not parse image: unexpected end of file";

    public abstract record Output;

    public sealed record Text(IReadOnlyList<string> Chunks, TimeSpan ChunkDelay) : Output
    {
        public string Whole => string.Concat(Chunks);
    }

    public sealed record ToolCall(string Name, string Arguments) : Output
    {
        public string Id { get; } = $"call_{Guid.NewGuid():N}";
    }

    // Several calls in one message, as a model writes calls it means to run together.
    public sealed record ToolCalls(IReadOnlyList<ToolCall> Calls) : Output;

    // Words and then a call in one message, as a model says what it is about to do.
    public sealed record SaidThenCall(Text Said, ToolCall Call) : Output;

    // The reply as items in the order the model emits them: reasoning (when asked for), then text, one
    // tool call or several.
    // Its own ids, as a provider's are: the agent and the chat key a streamed message by its id, so two
    // replies in one conversation must never share one.
    // InputTokens: what the request is counted as in the reply's usage.
    // Failure: what the reply ends on in place of its completion.
    public sealed record Reply(string? Reasoning, Output Output, int InputTokens = 1, string? Failure = null)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
    }

    public static Reply For(JsonObject request)
    {
        var reasoning = !AsksForReasoning(request) ? null
            : ThinksAtLength().IsMatch(LastAsked(request)) ? LongReasoning
            : "Thinking about it step by step.";
        var output = OutputFor(request);
        var failure = output is ToolCall && FailsAfterItsCall().IsMatch(LastAsked(request)) ? Overloaded : null;
        return new Reply(reasoning, output, InputTokensOf(request), failure);
    }

    // Why the request is refused outright (400): it holds the tool's answer its person said refuses it.
    public static string? RefusalOf(JsonObject request)
    {
        var items = Items(request);
        return items.Where(item => Role(item) == "user")
            .SelectMany(item => RefusedHolding().Matches(TextOf(item)))
            .Any(told => items.Any(item =>
                Type(item) == "function_call_output" && OutputOf(item).Contains(told.Groups["held"].Value, StringComparison.Ordinal)))
            ? Unreadable
            : null;
    }

    // One token, whatever was sent: the agent corrects its own estimate by the count, so every
    // conversation here weighs next to nothing and none is ever cut. A turn worked persistently is
    // summarised by what its conversation weighs, so its requests are counted as they weigh: a token
    // for every four characters of what was sent, as the agent estimates it.
    private static int InputTokensOf(JsonObject request) =>
        request["reasoning"]?["experimental"]?["persistent"] is not null
            ? Items(request).Sum(item => TextOf(item).Length + (item["arguments"]?.ToString().Length ?? 0) + OutputOf(item).Length) / 4
            : 1;

    private static string OutputOf(JsonObject item) => item["output"] switch
    {
        null => "",
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        var other => other.ToJsonString()
    };

    private static Output OutputFor(JsonObject request)
    {
        if (request["text"]?["format"] is JsonObject { } format && format["type"]?.GetValue<string>() == "json_schema")
        {
            var schema = format["schema"] as JsonObject ?? new JsonObject();
            return Says(Instance(schema, schema)?.ToJsonString() ?? "{}");
        }

        // The clips of a video or recording the model read, and a PDF it read, follow the round's outputs
        // as a user-role message nobody said (MediaInputParts); they are counted, never read as the person.
        var all = Items(request);
        var items = all.Where(item => !IsReadClips(item)).ToList();
        var lastUser = items.FindLastIndex(item => Role(item) == "user");
        if (lastUser < 0)
        {
            return Says(ShortReply);
        }

        // A turn asked for its conversation's summary (a turn grown past its size, /compact):
        // one long enough to be kept, that asks for nothing itself when it is read back.
        if (TextOf(items[lastUser]).Trim() == CompactionPrompt.Ask.Trim())
        {
            return Says(Summary);
        }

        // A Continue carries on whatever the message before it asked for.
        var asking = items.Take(lastUser).LastOrDefault(item => Role(item) == "user");
        var instruction = TextOf(items[lastUser]) is var last && last.Contains(Continuation.Instruction, StringComparison.Ordinal)
                          && asking is not null
            ? TextOf(asking)
            : TextOf(items[lastUser]);
        var lastCall = items.FindLastIndex(item => Type(item) == "function_call");
        var lastSpoke = items.FindLastIndex(item => Role(item) == "assistant");

        // A turn that keeps a to-do list writes it, does its one piece of work, and writes it again.
        if (ListKept(request, instruction, items.Skip(lastUser).Count(item => Type(item) == "function_call")) is { } keeps)
        {
            return keeps;
        }

        // A tool called in this turn has answered: a message steered in after the call is what is
        // answered now, and otherwise whatever the demand said to say once the tool was done.
        if (lastCall > lastSpoke)
        {
            // The person's answer to the model's question is what the turn goes on with.
            if (Name(items[lastCall]) == AskPersonTool.Callable)
            {
                return Says(AnswerTo(items, items[lastCall]) is { } answer ? $"You answered: {answer}" : "Nobody answered.");
            }

            // A question demanded for after the tool is asked once the tool answered: a turn of two
            // steps whose second waits on its person.
            if (AsksAfterItsTool().IsMatch(instruction) && Asking(request, instruction) is { } later)
            {
                return later;
            }

            var steered = WordsIn(items.Skip(lastCall + 1));
            var clips = all.Skip(all.IndexOf(items[lastCall]) + 1).Where(IsReadClips)
                .SelectMany(item => (item["content"] as JsonArray)?.OfType<JsonObject>() ?? [])
                .Select(Type)
                .ToList();
            var watched = clips.Count(type => type == "input_video");
            var heard = clips.Count(type => type == "input_audio");
            var documents = clips.Count(type => type == "input_file");
            return Says(steered.Count > 0 ? string.Join(' ', steered)
                : lastUser > lastCall ? ShortReply
                : string.Join(' ', new[]
                {
                    AfterTool(instruction),
                    watched > 0 ? $"watched {watched}" : null,
                    heard > 0 ? $"heard {heard}" : null,
                    documents > 0 ? $"read {documents}" : null
                }.OfType<string>()));
        }

        // Before the demands a worker's task may itself be: the one asked to delegate hands the task on.
        if (DemandsDelegation().Match(instruction) is { Success: true } handed && ToolNamed(request, "run_subagent") is { } runSubagent)
        {
            return new ToolCall(runSubagent, new JsonObject
            {
                ["subAgentId"] = handed.Groups["worker"].Value, ["prompt"] = handed.Groups["task"].Value
            }.ToJsonString());
        }

        if (!AsksAfterItsTool().IsMatch(instruction) && Asking(request, instruction) is { } asksNow)
        {
            return asksNow;
        }

        if (DemandsRead().Match(instruction) is { Success: true } read && ToolNamed(request, read.Groups["tool"].Value) is { } fileTool)
        {
            return new ToolCall(fileTool, new JsonObject { ["filePath"] = read.Groups["path"].Value }.ToJsonString());
        }

        if (DemandsGlob().IsMatch(instruction) && ToolNamed(request, "glob") is { } glob)
        {
            var call = new ToolCall(glob, """{"pattern":"**/*"}""");
            return ToldFirst().Match(instruction) is { Success: true } told
                ? new SaidThenCall(Says(told.Groups["said"].Value), call)
                : call;
        }

        if (instruction.Contains("very long and detailed story", StringComparison.OrdinalIgnoreCase))
        {
            return Story();
        }

        // Every user message since the model last spoke: steers sent together are answered together.
        var words = WordsIn(items.Skip(Math.Max(lastSpoke, lastCall) + 1));
        return Says(words.Count > 0 ? string.Join(' ', words) : ShortReply);
    }

    // The words asked for by the user messages among these, leaving out a tool demand an earlier,
    // turned-down turn left unanswered: its "reply with the word" was for after a tool that never ran.
    private static List<string> WordsIn(IEnumerable<JsonObject> items) =>
    [
        .. items.Where(item => Role(item) == "user")
            .Select(TextOf)
            .Where(text => !DemandsGlob().IsMatch(text))
            .SelectMany(text => WordAsked().Matches(text).Select(m => m.Groups["word"].Value))
    ];

    private static string? Name(JsonObject item) => item["name"]?.GetValue<string>();

    // The call that asks the person what the instruction demands they be asked, where they can be.
    private static ToolCall? Asking(JsonObject request, string instruction) =>
        DemandsAsk().Match(instruction) is { Success: true } ask && ToolNamed(request, AskPersonTool.Callable) is { } askPerson
            ? new ToolCall(askPerson, new JsonObject
            {
                ["question"] = ask.Groups["question"].Value,
                ["choices"] = new JsonArray([.. Quoted().Matches(ask.Groups["choices"].Value).Select(m => JsonValue.Create(m.Groups["text"].Value))])
            }.ToJsonString())
            : null;

    private static ToolCall? ListKept(JsonObject request, string instruction, int calls)
    {
        if (DemandsList().Match(instruction) is not { Success: true } kept || ToolNamed(request, TodoTools.Write) is not { } write)
        {
            return null;
        }

        var steps = Quoted().Matches(kept.Groups["steps"].Value).Select(m => m.Groups["text"].Value).ToList();
        return calls switch
        {
            0 => writing((step, at) => new JsonObject { ["content"] = step, ["status"] = at == 0 ? TodoList.InProgress : TodoList.Pending }),
            1 when ToolNamed(request, "glob") is { } glob => new ToolCall(glob, """{"pattern":"**/*"}"""),
            2 => writing((_, at) => new JsonObject { ["item"] = at + 1, ["status"] = TodoList.Completed }),
            _ => null
        };

        ToolCall writing(Func<string, int, JsonObject> item) => new(
            write, new JsonObject { [TodoTools.TodosParameter] = new JsonArray([.. steps.Select(item)]) }.ToJsonString());
    }

    // What the ask tool answered its call with: the person's words, or none when nobody answered.
    private static string? AnswerTo(IEnumerable<JsonObject> items, JsonObject call)
    {
        var output = items.LastOrDefault(item =>
            Type(item) == "function_call_output" && item["call_id"]?.GetValue<string>() == call["call_id"]?.GetValue<string>());
        try
        {
            return output?["output"] is JsonValue text && text.TryGetValue<string>(out var json)
                ? JsonNode.Parse(json)?["answer"]?.GetValue<string>()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string AfterTool(string instruction) =>
        WordAsked().Match(instruction) is { Success: true } word ? word.Groups["word"].Value
        : SayQuoted().Match(instruction) is { Success: true } said ? said.Groups["word"].Value
        : "Done.";

    private static Text Says(string text) => new([text], TimeSpan.Zero);

    private static Text Story() => new(
        [.. Enumerable.Range(1, StoryChunks).Select(i => $"Chapter line {i} of the voyage went on. ")],
        StoryChunkDelay);

    private static string LastAsked(JsonObject request) =>
        Items(request).LastOrDefault(item => Role(item) == "user") is { } asked ? TextOf(asked) : "";

    private static bool AsksForReasoning(JsonObject request) =>
        request["reasoning"] is JsonObject reasoning
        && reasoning["effort"]?.GetValue<string>() is { } effort
        && effort != "none"
        && reasoning["summary"] is not null;

    private static List<JsonObject> Items(JsonObject request) => request["input"] switch
    {
        JsonArray input => [.. input.OfType<JsonObject>()],
        JsonValue text => [new JsonObject { ["role"] = "user", ["content"] = text.GetValue<string>() }],
        _ => []
    };

    private static string? Role(JsonObject item) => item["role"]?.GetValue<string>();

    // The clips of videos and recordings read, and the PDFs read, following the round's outputs as a
    // message nobody said.
    private static bool IsReadClips(JsonObject item) =>
        Role(item) == "user"
        && item["content"] is JsonArray parts
        && parts.OfType<JsonObject>().Any(part => Type(part) is "input_video" or "input_audio" or "input_file")
        && (TextOf(item).StartsWith("[The video you read from", StringComparison.Ordinal)
            || TextOf(item).StartsWith("[The recording you read from", StringComparison.Ordinal)
            || TextOf(item).StartsWith("[The document you read from", StringComparison.Ordinal));

    private static string? Type(JsonObject item) => item["type"]?.GetValue<string>();

    private static string TextOf(JsonObject item) => item["content"] switch
    {
        JsonValue text => text.GetValue<string>(),
        JsonArray parts => string.Join("\n", parts.OfType<JsonObject>()
            .Select(part => part["text"]?.GetValue<string>())
            .OfType<string>()
            .Where(text => !text.StartsWith(_sideChatNote, StringComparison.Ordinal))),
        _ => ""
    };

    // The host's words ahead of a side chat's message, what the main chat has under way among them: nobody asks for what
    // they quote.
    private static readonly string _sideChatNote = SideChatPrompt.Note(new SideChatNote(ReadsMain: true));

    // By the tool's own name or the last segment of a namespaced one, so the domain tool and the raw
    // MCP one both answer to "glob".
    public static string? ToolNamed(JsonObject request, string name) =>
        (request["tools"] as JsonArray)?.OfType<JsonObject>()
        .Select(tool => tool["name"]?.GetValue<string>() ?? tool["function"]?["name"]?.GetValue<string>())
        .OfType<string>()
        .FirstOrDefault(tool => tool == name || tool.EndsWith($"_{name}", StringComparison.Ordinal)
                                || tool.EndsWith($"__{name}", StringComparison.Ordinal));

    // A minimal instance of a strict schema: every declared property, the first enum value, one item
    // per array, and numbers that are positive, so an estimate reads as some food rather than none.
    private static JsonNode? Instance(JsonObject schema, JsonObject root)
    {
        if (schema["$ref"]?.GetValue<string>() is { } reference)
        {
            var target = reference.TrimStart('#', '/').Split('/')
                .Aggregate((JsonNode?)root, (node, segment) => node?[segment]);
            return target is JsonObject resolved ? Instance(resolved, root) : null;
        }

        if (schema["const"] is { } constant)
        {
            return constant.DeepClone();
        }

        if (schema["enum"] is JsonArray values)
        {
            return values.FirstOrDefault(v => v is not null)?.DeepClone();
        }

        if ((schema["anyOf"] ?? schema["oneOf"]) is JsonArray choices)
        {
            var chosen = choices.OfType<JsonObject>().FirstOrDefault(c => TypeOf(c) != "null");
            return chosen is null ? null : Instance(chosen, root);
        }

        return TypeOf(schema) switch
        {
            "object" => new JsonObject(((schema["properties"] as JsonObject) ?? [])
                .Select(p => KeyValuePair.Create(p.Key, p.Value is JsonObject property ? Instance(property, root) : null))),
            "array" => schema["items"] is JsonObject item ? new JsonArray(Instance(item, root)) : new JsonArray(),
            "integer" or "number" => JsonValue.Create(10),
            "boolean" => JsonValue.Create(false),
            "string" => JsonValue.Create("fake"),
            _ => null
        };
    }

    private static string? TypeOf(JsonObject schema) => schema["type"] switch
    {
        JsonValue single => single.GetValue<string>(),
        JsonArray several => several.Select(t => t?.GetValue<string>()).FirstOrDefault(t => t != "null"),
        _ => schema["properties"] is not null ? "object" : null
    };

    // "Reply with only the word X", "reply with the word X", "after it, the word X", "answer only X".
    [GeneratedRegex(@"(?:\bthe word|\banswer only)\s+(?<word>[A-Za-z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex WordAsked();

    [GeneratedRegex(@"\bthink at length\b", RegexOptions.IgnoreCase)]
    private static partial Regex ThinksAtLength();

    [GeneratedRegex(@"\bsay\s+'(?<word>[^']+)'", RegexOptions.IgnoreCase)]
    private static partial Regex SayQuoted();

    [GeneratedRegex(@"MUST call a tool.*\b(?<tool>file_read|file_show) tool on (?<path>/\S+?)\.?(?:\s|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DemandsRead();

    // "You MUST delegate to finder: <the worker's task, to the end of the message>".
    [GeneratedRegex(@"MUST delegate to (?<worker>[\w-]+):\s*(?<task>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DemandsDelegation();

    // "Your answer fails after the call": the answer that makes the demanded call ends on an error.
    [GeneratedRegex(@"\banswer fails after the call\b", RegexOptions.IgnoreCase)]
    private static partial Regex FailsAfterItsCall();

    // "Every request holding 'X' is refused": once a tool has answered X, until the conversation holds it no more.
    [GeneratedRegex(@"\bevery request holding '(?<held>[^']+)' is refused\b", RegexOptions.IgnoreCase)]
    private static partial Regex RefusedHolding();

    // "First tell them 'X'": words the demanded call comes after, in the same message.
    [GeneratedRegex(@"\bfirst tell them\s+'(?<said>[^']+)'", RegexOptions.IgnoreCase)]
    private static partial Regex ToldFirst();

    // "You MUST ask the person 'Which jam?' offering 'Plum', 'Fig'": the question, and the choices if any.
    [GeneratedRegex(@"MUST ask the person '(?<question>[^']+)'(?:\s+offering (?<choices>'[^.]*'))?", RegexOptions.IgnoreCase)]
    private static partial Regex DemandsAsk();

    // "You MUST keep a to-do list of 'model it', 'paint it'": its one piece of work is a glob.
    [GeneratedRegex(@"MUST keep a to-do list of (?<steps>'[^.]*')", RegexOptions.IgnoreCase)]
    private static partial Regex DemandsList();

    [GeneratedRegex(@"\bafter the tool is called you MUST ask the person\b", RegexOptions.IgnoreCase)]
    private static partial Regex AsksAfterItsTool();

    [GeneratedRegex(@"'(?<text>[^']+)'")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"MUST call a tool.*glob", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DemandsGlob();
}