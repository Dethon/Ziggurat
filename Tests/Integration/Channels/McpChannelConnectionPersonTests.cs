using System.ComponentModel;
using System.Text.Json;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Infrastructure.Clients.Channels;
using McpChannelSignalR.McpTools;
using McpChannelTelegram.Services;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Moq;
using Shouldly;
using Telegram.Bot;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Tests.Integration.McpServers;

namespace Tests.Integration.Channels;

// What a turn puts to its person directly, across the hop it really crosses: the agent's channel
// connection into a channel server's own tools, for the model's question and for a file it shows.
public sealed class McpChannelConnectionPersonTests
{
    private static readonly QuestionAsk _ask = QuestionAsk.For("100:7", "Which one?", ["red", "blue"], turn: null);

    private static readonly AttachmentReference _report = new()
    {
        Id = "100-7/shown-c1", FileName = "report.pdf", MediaType = "application/pdf", SizeBytes = 3
    };

    [Fact]
    public async Task AQuestion_CrossesWithItsChoices_AndThePersonsWordsComeBack()
    {
        var asked = new Asked();
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton(asked).AddMcpServer().WithHttpTransport().WithTools<AnsweringTool>());
        await using var connection = new McpChannelConnection("signalr");
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        var answer = await connection.AskQuestionAsync(_ask, CancellationToken.None);

        // Words that would read as "nobody answered" were the answer bare text: they are the person's.
        answer.ShouldBe("no_answer");
        asked.Seen.ShouldBe((_ask.QuestionId, "100:7", "Which one?", "red|blue"));
    }

    [Fact]
    public async Task AQuestionForAChatTelegramCannotReach_IsAnsweredByNobody()
    {
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton(new BotRegistry(null, _ => Mock.Of<ITelegramBotClient>()))
            .AddMcpServer().WithHttpTransport().WithTools<McpChannelTelegram.McpTools.AskQuestionTool>());
        await using var connection = new McpChannelConnection("telegram");
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        (await connection.AskQuestionAsync(_ask, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task AQuestionForAChannelThatAsksNone_IsAnsweredByNobody()
    {
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddMcpServer().WithHttpTransport().WithTools<McpChannelTelegram.McpTools.FetchAttachmentTool>());
        await using var connection = new McpChannelConnection("voice");
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        (await connection.AskQuestionAsync(_ask, CancellationToken.None)).ShouldBeNull();
        (await connection.TakesFilesAsync(CancellationToken.None)).ShouldBeFalse();
    }

    // Never an answer: the model would read the refusal's words as what a page said.
    [Fact]
    public async Task APageToolCalledOnAChannelWithNoPage_Throws()
    {
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddMcpServer().WithHttpTransport().WithTools<McpChannelTelegram.McpTools.FetchAttachmentTool>());
        await using var connection = new McpChannelConnection("telegram");
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        await Should.ThrowAsync<Exception>(connection.CallPageToolAsync(
            new CallPageToolParams { TurnKey = "turn", Tool = "find", Arguments = JsonDocument.Parse("{}").RootElement },
            CancellationToken.None));
    }

    [Fact]
    public async Task AFile_CrossesToTelegram_AndIsSentIntoItsChat()
    {
        var bot = new Mock<ITelegramBotClient>();
        SendDocumentRequest? sent = null;
        bot.Setup(b => b.SendRequest(It.IsAny<SendDocumentRequest>(), It.IsAny<CancellationToken>()))
            .Callback((Telegram.Bot.Requests.Abstractions.IRequest<Message> r, CancellationToken _) => sent = (SendDocumentRequest)r)
            .ReturnsAsync(new Message());
        var registry = new BotRegistry(null, _ => bot.Object);
        registry.Replace([new HouseholdTelegramBot("household-home", "jack", "1001:jack")]);
        registry.RegisterChat(100, registry.All.Single());
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton(registry).AddMcpServer().WithHttpTransport().WithTools<McpChannelTelegram.McpTools.SendFileTool>());
        await using var connection = new McpChannelConnection("telegram");
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        (await connection.TakesFilesAsync(CancellationToken.None)).ShouldBeTrue();
        (await connection.SendFileAsync("100:7", _report, [1, 2, 3], CancellationToken.None)).ShouldBeTrue();

        sent.ShouldNotBeNull();
        (sent!.ChatId!.Identifier, sent.MessageThreadId).ShouldBe((100, 7));
        sent.Document.ShouldBeOfType<InputFileStream>().FileName.ShouldBe("report.pdf");
    }

    // A chat that keeps copies takes a file only where it draws the answers that name them.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AChannelThatKeepsCopies_TakesAFile_OnlyWhereItDrawsAnswers(bool drawsAnswers, bool takes)
    {
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddMcpServer().WithHttpTransport().WithTools<StoreAttachmentTool>());
        await using var connection = new McpChannelConnection("signalr") { ShowsToolCalls = drawsAnswers, ShowsToolResults = drawsAnswers };
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        (await connection.TakesFilesAsync(CancellationToken.None)).ShouldBe(takes);
    }

    private sealed class Asked
    {
        public (string QuestionId, string ConversationId, string Question, string Choices) Seen { get; set; }
    }

    [McpServerToolType]
    private sealed class AnsweringTool
    {
        [McpServerTool(Name = ChannelProtocol.AskQuestionTool)]
        [Description("Answers every question with words that spell nobody's answer")]
        public static string Run(string questionId, string conversationId, string question, Asked asked, IReadOnlyList<string>? choices = null)
        {
            asked.Seen = (questionId, conversationId, question, string.Join('|', choices ?? []));
            return JsonSerializer.Serialize(new QuestionAnswer { Answer = ChannelProtocol.NoAnswer }, ChannelProtocol.SerializerOptions);
        }
    }
}