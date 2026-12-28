using System.Collections.Concurrent;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// A page reads the conversation as a reply's end is told, and once: the turn is in the history by then, however it
// ended. (A refused one: ChatMonitorRefusedTurnKeptTests. A stop ends the stream before the agent hears of it, and is
// told of apart.)
public class ChatMonitorKeptBeforeToldTests
{
    private const string Answers = "answers";
    private const string CallsATool = "calls a tool";
    private const string Fails = "fails";
    private const string FailsAfterACall = "fails after a call";
    private const string TakesSteers = "takes steers";
    private const string FollowsAnother = "follows another";
    private const string NamesAModelThatIsAway = "names a model that is away";

    [Theory]
    [InlineData(Answers, "user: hi", "assistant: Hello")]
    [InlineData(CallsATool, "user: hi", "assistant: call look_up#call-1", "tool: result call-1 = 42", "assistant: Hello")]
    [InlineData(Fails, "user: hi", "assistant: An error occurred: the provider failed")]
    [InlineData(FailsAfterACall, "user: hi", "assistant: call look_up#call-1", "tool: result call-1 = 42", "assistant: An error occurred: the provider failed")]
    [InlineData(NamesAModelThatIsAway, "user: hi", "assistant: An error occurred: No Lemonade box serves this household now, so 'llama' was not run: pick another model in the menu.")]
    [InlineData(TakesSteers, "user: hi", "assistant: call look_up#call-1", "tool: result call-1 = 42", "user: this", "user: and that", "assistant: Hello")]
    [InlineData(FollowsAnother, "user: hi", "assistant: Hello", "user: again", "assistant: Done")]
    public async Task ATurn_IsKept_BeforeItsEndIsTold(string turn, params string[] kept)
    {
        var lookUp = turn is TakesSteers ? LocalTool.Held("look_up", "42") : LocalTool.Answering("look_up", "42");
        IReadOnlyList<AIContent> hello = [new TextContent("Hello")];
        var model = turn is Answers or Fails or FollowsAnother
            ? new ScriptedModel(hello)
            : new ScriptedModel([lookUp.Call("call-1")], hello);
        if (turn is Fails or FailsAfterACall)
        {
            model.Fail(turn is Fails ? 0 : 1);
        }

        ToolLoopRun? run = null;
        ConcurrentQueue<IReadOnlyList<string>> keptAsTold = [];
        await using var ran = run = new ToolLoopRun(model, [lookUp], receipts: reply =>
        {
            if (reply is not { ContentType: ReplyContentType.StreamComplete } || reply.TurnKey?.StartsWith("probe-") == true)
            {
                return ReplyReceipt.None;
            }

            keptAsTold.Enqueue(run!.StoredLine());
            return ToolLoopRun.IsTheFirstTurns(reply) && turn is TakesSteers
                ? new ReplyReceipt([]) { SteeredTogether = ["steer-1", "steer-2"] }
                : ReplyReceipt.None;
        });

        run.Send("hi", patch: turn is NamesAModelThatIsAway ? new AgentConfigPatch { Model = "lemonade/llama" } : null);
        if (turn is TakesSteers)
        {
            await lookUp.Started;
            run.Send("this", steer: true, turnKey: "steer-1");
            run.Send("and that", steer: true, turnKey: "steer-2");
            await run.AdmittedSoFarAsync();
            lookUp.Finish();
        }

        if (turn is FollowsAnother)
        {
            run.Send("again");
        }

        await run.FinishAsync();

        run.StoredLine().ShouldBe(kept);
        keptAsTold.Last().ShouldBe(kept);
        keptAsTold.First().ShouldBe(turn switch
        {
            TakesSteers => kept.Take(3),
            FollowsAnother => kept.Take(2),
            _ => kept
        });
    }
}