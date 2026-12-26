using Domain.DTOs;
using Domain.DTOs.Household;
using McpChannelTelegram.McpTools;
using McpChannelTelegram.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Tests.Unit.McpChannelTelegram;

public class SendReplyToolTests
{
    private readonly Mock<ITelegramBotClient> _botClient = new();
    private readonly MessageAccumulator _accumulator = new();
    private readonly IServiceProvider _services;

    public SendReplyToolTests()
    {
        var botRegistry = new BotRegistry(null, _ => _botClient.Object);
        botRegistry.Replace([new HouseholdTelegramBot("household-home", "jack", "1001:jack")]);
        botRegistry.RegisterChat(100, botRegistry.All.Single());

        _services = new ServiceCollection()
            .AddSingleton(botRegistry)
            .AddSingleton(_accumulator)
            .BuildServiceProvider();
    }

    [Fact]
    public async Task Run_WithReasoningContentType_ReturnsOkWithoutSending()
    {
        var reasoningResult = await SendReplyTool.McpRun("100:100", "thinking...", ReplyContentType.Reasoning, false, null, _services);

        reasoningResult.ShouldBe("ok");
        _botClient.Verify(b => b.SendRequest(
            It.IsAny<SendMessageRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task McpRun_Error_SendsErrorAndFlushesAccumulated()
    {
        _accumulator.Append("100:100", "partial text");

        var result = await SendReplyTool.McpRun("100:100", "something broke", ReplyContentType.Error, false, null, _services);

        result.ShouldBe("ok");
        // Two sends: one for accumulated text, one for error
        _botClient.Verify(b => b.SendRequest(
            It.IsAny<SendMessageRequest>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task McpRun_TextNotComplete_AccumulatesWithoutSending()
    {
        var result = await SendReplyTool.McpRun("100:100", "chunk1", ReplyContentType.Text, false, "msg-1", _services);

        result.ShouldBe("ok");
        _botClient.Verify(b => b.SendRequest(
            It.IsAny<SendMessageRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // Refused for its Markdown, nothing was sent: it goes as plain text.
    [Fact]
    public async Task McpRun_MarkdownTelegramRefuses_IsSentAsPlainText()
    {
        var sent = Failing(new ApiRequestException("Bad Request: can't parse entities: unclosed *", 400));

        await SendReplyTool.McpRun("100:100", "2 * 3", ReplyContentType.Text, true, "msg-1", _services);

        sent.Select(r => r.ParseMode).ShouldBe([ParseMode.Markdown, ParseMode.None]);
    }

    // Never reached Telegram, so a second try says it once.
    [Fact]
    public async Task McpRun_AConnectionThatNeverOpened_IsTriedAgain()
    {
        var sent = Failing(new RequestException(
            "Exception during making request", new HttpRequestException(HttpRequestError.ConnectionError)));

        await SendReplyTool.McpRun("100:100", "hola", ReplyContentType.Text, true, "msg-1", _services);

        sent.Count.ShouldBe(2);
    }

    // Timed out or cut off on the way back, the message may be in the chat already: sent again, it is there twice.
    [Fact]
    public async Task McpRun_AnAnswerThatNeverCame_IsNotSentTwice()
    {
        var sent = Failing(new RequestException("Bot API Request timed out", new TaskCanceledException()));

        await Should.ThrowAsync<RequestException>(
            () => SendReplyTool.McpRun("100:100", "hola", ReplyContentType.Text, true, "msg-1", _services));

        sent.ShouldHaveSingleItem();
    }

    // One part of a long reply that may or may not have arrived is no reason to keep the rest, or why the reply
    // failed, from the person.
    [Theory]
    [InlineData(ReplyContentType.StreamComplete)]
    [InlineData(ReplyContentType.Error)]
    public async Task McpRun_AnAnswerThatNeverCame_LosesOnlyWhatItWasFor(ReplyContentType end)
    {
        var sent = Failing(new RequestException("Bot API Request timed out", new TaskCanceledException()));
        _accumulator.Append("100:100", $"{new string('a', 4000)}\n{new string('b', 4000)}");

        await Should.ThrowAsync<RequestException>(
            () => SendReplyTool.McpRun("100:100", "something broke", end, true, "msg-1", _services));

        sent.Select(r => r.Text.Trim()[..1]).ShouldBe(end is ReplyContentType.Error ? ["a", "b", "⚠"] : ["a", "b"]);
    }

    // What was asked of Telegram, whose first answer is the failure.
    private List<SendMessageRequest> Failing(Exception first)
    {
        List<SendMessageRequest> sent = [];
        _botClient.Setup(b => b.SendRequest(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Returns((IRequest<Message> request, CancellationToken _) =>
            {
                sent.Add((SendMessageRequest)request);
                return sent.Count == 1 ? Task.FromException<Message>(first) : Task.FromResult(new Message());
            });
        return sent;
    }

    // A Telegram tool should never receive another channel's address; when it does, the error
    // names the value instead of an unguarded parse throwing whatever it throws.
    [Fact]
    public async Task McpRun_SomeOtherChannelsAddress_IsRefusedNamingTheValue()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => SendReplyTool.McpRun("kitchen-satellite", "hello", ReplyContentType.Text, true, null, _services));

        ex.Message.ShouldContain("kitchen-satellite");
        ex.Message.ShouldContain("conversation identity");
    }

    // The forum case: an unequal thread rides along to the Telegram API, narrowed to its int.
    [Fact]
    public async Task McpRun_ForumThread_SendsIntoTheThread()
    {
        _accumulator.Append("100:42", "hola");

        var result = await SendReplyTool.McpRun("100:42", "", ReplyContentType.StreamComplete, true, null, _services);

        result.ShouldBe("ok");
        _botClient.Verify(b => b.SendRequest(
            It.Is<SendMessageRequest>(r => r.MessageThreadId == 42),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // What a reply said before a tool call is sent as a message of its own once the call is made, rather
    // than held and glued to the front of the answer at the turn's end; the call itself, and any answer to
    // it, is never shown in the chat.
    [Fact]
    public async Task McpRun_ToolCall_SendsWhatWasSaidBeforeIt_AndNeverTheCall()
    {
        List<string> sent = [];
        _botClient.Setup(b => b.SendRequest(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Callback((IRequest<Message> r, CancellationToken _) => sent.Add(((SendMessageRequest)r).Text))
            .ReturnsAsync(new Message());
        const string call = """{"callId":"c1","name":"web_search","arguments":"{}"}""";

        await SendReplyTool.McpRun("100:100", "Busco el formulario.", ReplyContentType.Text, false, "m1", _services);
        await SendReplyTool.McpRun("100:100", call, ReplyContentType.ToolCall, false, "m1", _services);
        sent.ShouldBe(["Busco el formulario."]);

        await SendReplyTool.McpRun("100:100", call, ReplyContentType.ToolResult, false, "t1", _services);
        await SendReplyTool.McpRun("100:100", "Reservado: R-4471.", ReplyContentType.Text, false, "m2", _services);
        await SendReplyTool.McpRun("100:100", "", ReplyContentType.StreamComplete, true, null, _services);

        sent.ShouldBe(["Busco el formulario.", "Reservado: R-4471."]);
    }

    // A model writes its question out and then asks it by the call, in the same words (seen on every one
    // of thirteen turns by hand): the call's own message is the question, so the line that only repeats
    // it is not sent before it. Anything else said before the call still is.
    [Theory]
    [InlineData("Which jam?", new string[0])]
    [InlineData("  which jam?\n", new string[0])]
    [InlineData("Let me check the pantry first. Which jam?", new[] { "Let me check the pantry first. Which jam?" })]
    public async Task McpRun_TheQuestionWrittenOutBeforeItIsAsked_IsNotSaidTwice(string written, string[] expected)
    {
        List<string> sent = [];
        _botClient.Setup(b => b.SendRequest(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Callback((IRequest<Message> r, CancellationToken _) => sent.Add(((SendMessageRequest)r).Text))
            .ReturnsAsync(new Message());
        const string call = """{"callId":"c1","name":"domain__person__ask","arguments":"{\"question\":\"Which jam?\",\"choices\":[\"Plum\"]}"}""";

        await SendReplyTool.McpRun("100:100", written, ReplyContentType.Text, false, "m1", _services);
        await SendReplyTool.McpRun("100:100", call, ReplyContentType.ToolCall, false, "m1", _services);
        await SendReplyTool.McpRun("100:100", "", ReplyContentType.StreamComplete, true, null, _services);

        sent.ShouldBe(expected);
    }

    [Fact]
    public async Task McpRun_StreamComplete_NoAccumulated_DoesNotSend()
    {
        var result = await SendReplyTool.McpRun("100:100", "", ReplyContentType.StreamComplete, true, null, _services);

        result.ShouldBe("ok");
        _botClient.Verify(b => b.SendRequest(
            It.IsAny<SendMessageRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }
}