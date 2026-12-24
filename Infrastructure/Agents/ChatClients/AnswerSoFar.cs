using Domain.Conversations;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// What has been shown of one answer, over every request it took: a connection lost on the way, or a provider in
// trouble, ends a request and not the answer, which is asked for again as often as any request is. Where words
// were shown the model carries on from them, as a Continue does (Continuation), and what it says then is the same
// message; where none were, it is asked the same again.
//
// An overload is over in minutes and not in seconds, so it is waited out for longer (user's decision, 2026-12-24):
// ten times, each wait a step longer than the last rather than twice it, under three minutes in all.
internal sealed class AnswerSoFar(int timesTakenUp)
{
    private const int OverloadsWaitedOut = 10;
    private const string ServerError = "server_error";
    private static readonly TimeSpan _overloadStep = TimeSpan.FromSeconds(3);

    private readonly List<ChatResponseUpdate> _shown = [];
    private string? _messageId;
    private int _overloads;
    private bool _wasEmpty;

    public static bool IsOverload(string? code) => code is "server_is_overloaded" or "slow_down";

    public int Losses { get; private set; }

    public bool HasWords => _shown.Any(u => !string.IsNullOrWhiteSpace(u.Text));

    // One comes whole or not at all, so it can be made and the model go on from its result.
    public bool HasCall => LastCall is not null;

    public string? LastCall => _shown.SelectMany(u => u.Contents).OfType<FunctionCallContent>().LastOrDefault()?.CallId;

    // A host asked nothing twice is not gone on with after a call either: its next request would meet the same loss.
    public bool CanBeTakenUp(ChatOptions? options) =>
        timesTakenUp > 0 && (HasCall || (Losses < timesTakenUp && CanBePiecedTogether(options)));

    // How long to wait before asking again after a request that gave no whole answer, null where it is not asked
    // again: one that failed, or one with nothing in it, which is asked about once more as any other failure is.
    public TimeSpan? WaitAfter(ErrorContent? failure, bool isEmpty, ChatOptions? options)
    {
        if (timesTakenUp == 0 || HasCall)
        {
            return null;
        }

        if (IsOverload(failure?.ErrorCode))
        {
            return _overloads < OverloadsWaitedOut && CanBePiecedTogether(options) ? ++_overloads * _overloadStep : null;
        }

        if (failure?.ErrorCode is ServerError)
        {
            return CanBeTakenUp(options) ? Lose() : null;
        }

        var again = isEmpty && !_wasEmpty;
        _wasEmpty |= isEmpty;
        return again ? TimeSpan.Zero : null;
    }

    // Half a document and the rest of it are only sometimes one, so what a caller parses is never pieced together.
    private bool CanBePiecedTogether(ChatOptions? options) => !(HasWords && options?.ResponseFormat is ChatResponseFormatJson);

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
    public TimeSpan Lose() => ++Losses == 1 ? TimeSpan.Zero : TimeSpan.FromSeconds(1 << (Losses - 1));

    // Before it is asked for again: what follows words is their message, and nothing else shown is any part of it.
    public void TakeUp()
    {
        if (HasWords)
        {
            _messageId = _shown[^1].MessageId;
        }
        else
        {
            _shown.Clear();
        }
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