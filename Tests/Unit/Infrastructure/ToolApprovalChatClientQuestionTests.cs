using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools.Ask;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Unit.Infrastructure.Helpers;
using static Tests.Unit.Infrastructure.Helpers.ToolApprovalResponseFactory;

namespace Tests.Unit.Infrastructure;

public class ToolApprovalChatClientQuestionTests
{
    private static readonly ConversationContext _persons = new(
        "jonas", "conv-1", "fran", new ReplyTarget("signalr", "conv-1"),
        Principal: new Principal("signalr", "fran", new Account("home", "fran")));

    [Fact]
    public async Task AQuestion_IsPutToTheTurnsPerson_AndItsAnswerIsTheCallsResult()
    {
        var handler = new AnsweringHandler("the blue one");

        var result = await AskAsync(handler, _persons);

        var ask = handler.Questions.ShouldHaveSingleItem();
        ask.Question.ShouldBe("Which one?");
        ask.Choices.ShouldBe(["red", "blue"]);
        ask.ConversationId.ShouldBe("conv-1");
        ask.Turn.ShouldBe(_persons);
        Guid.TryParseExact(ask.QuestionId, "N", out _).ShouldBeTrue();
        result.GetProperty("answer").GetString().ShouldBe("the blue one");
    }

    // Asking is the tool's whole effect: a card asking leave to ask would be two questions for one.
    [Fact]
    public async Task AQuestion_IsNeverItselfAskedAbout()
    {
        var handler = new AnsweringHandler("yes");

        await AskAsync(handler, _persons);

        handler.Approvals.ShouldBe(0);
    }

    // Nobody answering is the call's result, never the turn's end: the model goes on by its own judgment.
    [Fact]
    public async Task AQuestionNobodyCouldBeAsked_IsAnsweredAsUnanswered_AndTheTurnGoesOn()
    {
        var handler = new AnsweringHandler(null);

        var result = await AskAsync(handler, _persons);

        result.GetProperty("answered").GetBoolean().ShouldBeFalse();
        handler.Questions.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(MessageOriginKind.Schedule)]
    [InlineData(MessageOriginKind.Watch)]
    [InlineData(MessageOriginKind.Download)]
    public async Task AFiresQuestion_ReachesNobody(MessageOriginKind origin)
    {
        var handler = new AnsweringHandler("yes");

        var result = await AskAsync(handler, _persons with { OriginKind = origin });

        result.GetProperty("answered").GetBoolean().ShouldBeFalse();
        handler.Questions.ShouldBeEmpty();
    }

    [Fact]
    public async Task ATurnThatAsksNobody_PutsItsQuestionToNobody()
    {
        var handler = new AnsweringHandler("yes");

        var result = await AskAsync(handler, _persons, asksNobody: true);

        result.GetProperty("answered").GetBoolean().ShouldBeFalse();
        handler.Questions.ShouldBeEmpty();
    }

    // Whether the turn's channel can put a file in front of its person is asked of the same handler, on
    // each call's own arguments, so file_show refuses before it pulls a byte nobody would get.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACall_IsHandedWhetherTheTurnsChannelTakesFiles(bool takes)
    {
        bool? told = null;
        var function = AIFunctionFactory.Create(async (AIFunctionArguments arguments) =>
        {
            told = await ((global::Domain.Tools.FileSystem.PersonFiles)arguments.Context![global::Domain.Tools.FileSystem.PersonFiles.ContextKey]!)
                .TakenAsync(CancellationToken.None);
            return "ok";
        }, "mcp__x__y");
        var fakeClient = new FakeChatClient();
        fakeClient.SetNextResponse(CreateToolCallResponse("mcp__x__y", "call1"));
        var client = new ToolApprovalChatClient(fakeClient, new AnsweringHandler("yes") { TakesFiles = takes }, "conv-1", ["mcp__x__*"]);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], new ChatOptions { Tools = [function] });

        told.ShouldBe(takes);
    }

    private static async Task<JsonElement> AskAsync(AnsweringHandler handler, ConversationContext turn, bool asksNobody = false)
    {
        var fakeClient = new FakeChatClient();
        fakeClient.SetNextResponse(CreateToolCallResponse(AskPersonTool.Callable, "call1", new Dictionary<string, object?>
        {
            ["question"] = "Which one?",
            ["choices"] = new[] { "red", "blue" }
        }));
        var client = new ToolApprovalChatClient(fakeClient, handler, "conv-1");
        var properties = new AdditionalPropertiesDictionary { ["ConversationContext"] = turn };
        if (asksNobody)
        {
            properties[ToolApprovalChatClient.AsksNobodyKey] = true;
        }

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "test")],
            new ChatOptions { Tools = [AskPersonTool.Create()], AdditionalProperties = properties });

        var answer = response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ShouldHaveSingleItem();
        // The turn went on to the model's own words after the call.
        response.Messages.Last().Text.ShouldBe("Done");
        return JsonSerializer.SerializeToElement(answer.Result);
    }

    private sealed class AnsweringHandler(string? answer) : IToolApprovalHandler
    {
        public List<QuestionAsk> Questions { get; } = [];
        public int Approvals;

        public Task<ToolApprovalResult> RequestApprovalAsync(ApprovalAsk ask, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Approvals);
            return Task.FromResult(ToolApprovalResult.Rejected);
        }

        public Task NotifyAutoApprovedAsync(
            string conversationId, IReadOnlyList<ToolApprovalRequest> requests, ConversationContext? turn,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public bool TakesFiles { get; init; } = true;

        public Task<bool> TakesFilesAsync(ConversationContext? turn, CancellationToken cancellationToken) => Task.FromResult(TakesFiles);

        public Task<string?> AskQuestionAsync(QuestionAsk ask, CancellationToken cancellationToken)
        {
            Questions.Add(ask);
            return Task.FromResult(answer);
        }
    }
}