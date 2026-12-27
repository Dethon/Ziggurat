using System.Text.Json;
using Domain.Extensions;
using Domain.Json;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Infrastructure.Agents.ChatClients;

// What one request's stream said beside its words: what it cost, how it ended, and whether it failed. Each
// update is put into the shape the reply is read in on its way through.
internal sealed class StreamedAnswer(bool answered)
{
    public UsageContent? Usage { get; private set; }

    public ChatFinishReason? Finish { get; private set; }

    public ErrorContent? Failure { get; private set; }

    // Words or a call; reasoning alone, or blank text, leaves the person with nothing to read. True from the
    // start where an earlier request of the same answer had said something.
    public bool Answered { get; private set; } = answered;

    public void Read(ChatResponseUpdate update, DateTimeOffset now)
    {
        // The Responses adapter leaves MessageId empty where the chat wire stamped the
        // completion id, and everything that reassembles a streamed turn keys on it. The
        // response id is one id per model turn — the aggregation the consumers want.
        update.MessageId ??= update.ResponseId;
        update.SetTimestamp(now);
        // OpenAI ends an answer that ran out of room with an event of its own, which the adapter passes
        // on saying neither why it ended nor what it cost.
        if (update.RawRepresentation is StreamingResponseIncompleteUpdate { Response: { } cutShort })
        {
            var ended = cutShort.AsChatResponse();
            update.FinishReason ??= ended.FinishReason;
            update.Contents = [.. update.Contents, .. ended.Usage is { } spent ? [new UsageContent(spent)] : Array.Empty<AIContent>()];
        }

        // What a persistent answer says of its deadline and its clock is nobody's to read, keep
        // or send back (PersistentReasoning).
        if (update.Contents.Any(PersistentReasoning.IsOfAnAnswer))
        {
            update.Contents = [.. update.Contents.Where(content => !PersistentReasoning.IsOfAnAnswer(content))];
        }

        if (FailureIn(update) is { } told)
        {
            Failure ??= told;
            update.Contents = [.. update.Contents.Where(content => content is not ErrorContent)];
        }

        MakeWhole(update.Contents.OfType<FunctionCallContent>());

        Usage = update.Contents.OfType<UsageContent>().FirstOrDefault() ?? Usage;
        Finish = update.FinishReason ?? Finish;
        Answered |= update.Contents.Any(c =>
            c is FunctionCallContent || c is TextContent { Text: var text } && !string.IsNullOrWhiteSpace(text));
    }

    // A call whose arguments spell half of a character is read and cannot be written, and a call is written down for
    // the screen, the history and the next request: its turn would fail. So the half is replaced as the call comes.
    private static void MakeWhole(IEnumerable<FunctionCallContent> calls)
    {
        var cut = calls.SelectMany(call => (call.Arguments ?? new Dictionary<string, object?>())
                .Where(argument => argument.Value is JsonElement given && HalfCharacters.In(given.GetRawText()))
                .Select(argument => (Of: call.Arguments!, argument.Key, Given: (JsonElement)argument.Value!)))
            .ToList();
        foreach (var argument in cut)
        {
            argument.Of[argument.Key] = JsonElement.Parse(HalfCharacters.Replaced(argument.Given.GetRawText()));
        }
    }

    // What a stream said went wrong, under a 200: an `error` event is the adapter's error content, and a
    // `response.failed` it hands on with no content at all.
    public static ErrorContent? FailureIn(ChatResponseUpdate update)
    {
        var told = update.Contents.OfType<ErrorContent>().LastOrDefault()
                   ?? (update.RawRepresentation is StreamingResponseFailedUpdate failed
                       ? new ErrorContent(failed.Response?.Error?.Message) { ErrorCode = failed.Response?.Error?.Code.ToString() }
                       : null);
        return told is null || !string.IsNullOrWhiteSpace(told.Message)
            ? told
            : new ErrorContent("the provider failed to answer") { ErrorCode = told.ErrorCode };
    }
}