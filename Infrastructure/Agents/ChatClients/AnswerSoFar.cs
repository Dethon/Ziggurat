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
    public bool HasCall => _shown.Any(u => u.Contents.OfType<FunctionCallContent>().Any());

    // Half a document and the rest of it are only sometimes one, so what a caller parses is never pieced together.
    public bool CanBeTakenUp(ChatOptions? options) =>
        HasCall || (Losses < timesTakenUp && !(HasWords && options?.ResponseFormat is ChatResponseFormatJson));

    // Its own list of what the update held: whoever is handed the update may rewrite it.
    public void Show(ChatResponseUpdate update)
    {
        update.MessageId = _messageId ?? update.MessageId;
        _shown.Add(new ChatResponseUpdate(ChatRole.Assistant, [.. update.Contents]) { MessageId = update.MessageId });
    }

    // How long to wait before asking again: not at all the first time, since a line is mostly lost for its own reasons.
    public TimeSpan Lose()
    {
        Losses++;
        if (HasWords)
        {
            _messageId = _shown[^1].MessageId;
        }
        else
        {
            _shown.Clear();
        }

        return Losses == 1 ? TimeSpan.Zero : TimeSpan.FromSeconds(1 << (Losses - 1));
    }

    // What follows the request to have the rest: nothing where no word was said. A thought begun after the last
    // word goes with the line, since nothing of it was sealed.
    public IReadOnlyList<ChatMessage> CarriedOn()
    {
        if (!HasWords)
        {
            return [];
        }

        var said = _shown.ToChatResponse().Messages.SelectMany(m => m.Contents).ToList();
        var lastWord = said.FindLastIndex(c => c is TextContent);
        return [new ChatMessage(ChatRole.Assistant, said[..(lastWord + 1)]), new ChatMessage(ChatRole.User, Continuation.Instruction)];
    }
}