using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Internal;

// One question of the model's waiting for its person. It is kept by its conversation, not its topic:
// asked while no page has the conversation open here, it has no topic yet and waits for the page that
// brings one. TopicId is the topic it was last found under, which outlives the session that named it.
internal sealed class QuestionContext : IDisposable
{
    private readonly TaskCompletionSource<string?> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationTokenRegistration _registration;

    public required string ConversationId { get; init; }
    public required QuestionAskedMessage Asked { get; init; }
    public Account? Asker { get; init; }

    // Oldest first, wherever several are shown.
    public required long Order { get; init; }
    public string? TopicId { get; set; }

    // The agent whose turn asked, which is what finds the stored topic while no page has it open here.
    public string? AgentId { get; init; }

    // The topic as the store held it when no session said: whose it is, its space and its name.
    public TopicMetadata? Held { get; set; }

    // Null is nobody answered: the turn was stopped, or its topic deleted.
    public bool TrySetAnswer(string? answer) => _tcs.TrySetResult(answer);

    public Task<string?> WaitForAnswerAsync(CancellationToken cancellationToken)
    {
        _registration = cancellationToken.Register(() => _tcs.TrySetCanceled(cancellationToken));
        return _tcs.Task;
    }

    public void Dispose() => _registration.Dispose();
}