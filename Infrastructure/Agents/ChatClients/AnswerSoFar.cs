using Domain.Conversations;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// What has been shown of one answer, over every request it took: a connection lost on the way ends a request
// and not the answer, which is asked for again as often as any request is. Where words were shown the model
// carries on from them, as a Continue does (Continuation), and what it says then is the same message; where
// none were, it is asked the same again.
internal sealed class AnswerSoFar(int timesTakenUp)
{
    private readonly List<ChatResponseUpdate> _shown = [];
    private string? _messageId;

    public int Losses { get; private set; }

    public bool HasWords => _shown.Any(u => !string.IsNullOrWhiteSpace(u.Text));

    // One comes whole or not at all, so it can be made and the model go on from its result.
    public bool HasCall => LastCall is not null;

    public string? LastCall => _shown.SelectMany(u => u.Contents).OfType<FunctionCallContent>().LastOrDefault()?.CallId;

    // Half a document and the rest of it are only sometimes one, so what a caller parses is never pieced together.
    // A host asked nothing twice is not gone on with after a call either: its next request would meet the same loss.
    public bool CanBeTakenUp(ChatOptions? options) =>
        timesTakenUp > 0
        && (HasCall || (Losses < timesTakenUp && !(HasWords && options?.ResponseFormat is ChatResponseFormatJson)));

    // Its own list of what the update held: whoever is handed the update may rewrite it.
    public void Show(ChatResponseUpdate update)
    {
        update.MessageId = _messageId ?? update.MessageId;
        _shown.Add(new ChatResponseUpdate(ChatRole.Assistant, [.. update.Contents]) { MessageId = update.MessageId });
    }

    // What ends a thought the line took, for whoever puts the reply together: null where it took none.
    public ChatResponseUpdate? EndOfALostThought()
    {
        if (_shown.SelectMany(u => u.Contents).LastOrDefault(c => c is TextReasoningContent || LostThought.IsSaid(c)) is not TextReasoningContent)
        {
            return null;
        }

        var end = LostThought.EndOf(_shown[^1].MessageId);
        Show(end);
        return end;
    }

    // An error the turn goes on past, under the message it ended, or one of its own where nothing was said: a
    // page takes what comes under no name for a message of the conversation's, and never lets go of it.
    public ChatResponseUpdate Failed(ErrorContent error)
    {
        var failed = new ChatResponseUpdate(ChatRole.Assistant, [error])
        {
            MessageId = _shown.LastOrDefault(u => u.MessageId is not null)?.MessageId ?? Guid.NewGuid().ToString("N")
        };
        Show(failed);
        return failed;
    }

    // How long to wait before asking again: not at all the first time, since a line is mostly lost for its own reasons.
    public TimeSpan Lose()
    {
        Losses++;
        if (HasWords || HasCall)
        {
            _messageId = _shown[^1].MessageId;
        }
        else
        {
            _shown.Clear();
        }

        return Losses == 1 ? TimeSpan.Zero : TimeSpan.FromSeconds(1 << (Losses - 1));
    }

    // What follows the request to have the rest: nothing where no word was said. Any thought after the last word
    // goes with the line (LostThought).
    public IReadOnlyList<ChatMessage> CarriedOn()
    {
        if (!HasWords)
        {
            return [];
        }

        var said = LostThought.LeftOut(_shown.ToChatResponse().Messages).SelectMany(m => m.Contents).ToList();
        var lastWord = said.FindLastIndex(c => c is TextContent);
        return [new ChatMessage(ChatRole.Assistant, said[..(lastWord + 1)]), new ChatMessage(ChatRole.User, Continuation.Instruction)];
    }
}