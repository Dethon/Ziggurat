using Domain.Conversations;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;
using static Tests.Unit.Infrastructure.Agents.ChatClients.ScriptedResponses;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// A host that goes silent in the middle of an answer ends the read as a cancellation nobody asked for. Taken for
// the person's stop, the turn ended on half a sentence with nothing said, and a schedule's was counted as done.
public class OpenRouterChatClientSilentHostTests
{
    private static readonly ChatMessage[] _asked = [new(ChatRole.User, "tell me a story")];

    [Fact]
    public async Task WordsAHostWentSilentAfter_AreCarriedOn_AsOneReply()
    {
        var host = new ScriptedResponses(Silent(Word("Once ")), Whole(Word("upon a time."), Completed()));

        var reply = (await Client(host).GetStreamingResponseAsync(_asked).ToListAsync()).ToChatResponse();

        reply.Messages.ShouldHaveSingleItem().Text.ShouldBe("Once upon a time.");
        host.Asked.Count.ShouldBe(2);
        host.Asked[1].ToJsonString().ShouldContain(Continuation.Instruction[..20]);
    }

    [Fact]
    public async Task AHostSilentEveryTime_IsAFailure_AndNoStop()
    {
        var host = new ScriptedResponses(Silent(Word("Once ")), Silent(Word("upon ")));

        await Should.ThrowAsync<HostSilentException>(() => AskAsync(Client(host, maxRetries: 1)));

        host.Asked.Count.ShouldBe(2);
    }

    // Asked as often as any request already, by the wire's own retries.
    [Fact]
    public async Task AHostThatNeverBegan_IsAFailure_AskedNoMoreThanItWas()
    {
        var host = new ScriptedResponses(Silent());

        await Should.ThrowAsync<HostSilentException>(() => AskAsync(Client(host, maxRetries: 0)));

        host.Asked.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AStopWhileTheHostIsSilent_IsAStop()
    {
        using var stop = new CancellationTokenSource();
        var host = new ScriptedResponses(Silent(Word("Once ")));

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in Client(host, answerWithin: TimeSpan.FromMinutes(5)).GetStreamingResponseAsync(_asked, ct: stop.Token))
            {
                await stop.CancelAsync();
            }
        });

        host.Asked.Count.ShouldBe(1);
    }

    private static Task AskAsync(OpenRouterChatClient client) => client.GetStreamingResponseAsync(_asked).ToListAsync().AsTask();

    private static OpenRouterChatClient Client(ScriptedResponses host, int? maxRetries = null, TimeSpan? answerWithin = null) =>
        new("https://openrouter.test/api/v1", "key", "openai/gpt-6.3-astra", transportHandler: host,
            maxRetries: maxRetries, answerWithin: answerWithin ?? TimeSpan.FromMilliseconds(500));
}