using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.WebChat;
using Domain.Monitor;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// A channel that draws a reply's tool calls (the chat client) is sent each call as the model writes it
// and its answer once it ran, in the order they happened, beside the words. Any other channel is sent
// none: its server may not know these kinds of reply at all, and every reply is awaited.
public class ChatMonitorToolCallDeliveryTests
{
    [Fact]
    public async Task AChannelThatShowsToolCalls_IsSentEachCallAndItsAnswer_InOrder()
    {
        var webchat = Channel("signalr", showsToolCalls: true);

        await RunAsync(webchat);

        var kinds = webchat.SentReplies.Select(r => r.ContentType).ToList();
        kinds.ShouldBe([ReplyContentType.ToolCall, ReplyContentType.ToolResult, ReplyContentType.Text, ReplyContentType.StreamComplete]);
        var call = Step(webchat.SentReplies[0]);
        (call.CallId, call.Name).ShouldBe(("c1", "mcp__x__glob"));
        JsonDocument.Parse(call.Arguments!).RootElement.GetProperty("pattern").GetString().ShouldBe("*");
        var answer = Step(webchat.SentReplies[1]);
        (answer.CallId, answer.Result, answer.Outcome).ShouldBe(("c1", "a.txt", ToolCallOutcome.Done));
    }

    [Fact]
    public async Task AChannelThatShowsNoToolCalls_IsSentNone_AndItsFirstReplyIsItsFirstWords()
    {
        var telegram = Channel("telegram", showsToolCalls: false);

        var published = await RunAsync(telegram);

        telegram.SentReplies.Select(r => r.ContentType)
            .ShouldBe([ReplyContentType.Text, ReplyContentType.StreamComplete]);
        published.OfType<LatencyEvent>().Where(e => e.Stage == LatencyStage.FirstReply).ShouldHaveSingleItem();
    }

    // A channel that shows a reply's calls but not their answers (Telegram) is sent each call, which tells
    // it where what the reply said so far ends, and none of the answers: nothing it would draw, and a
    // picture an answer showed is kept for a channel that draws it, never for one that does not.
    [Fact]
    public async Task AChannelThatShowsCallsAlone_IsSentEachCall_AndNoAnswerNorItsPicture()
    {
        var telegram = new FakeChannelConnection { ChannelId = "telegram", ShowsToolCalls = true, ShowsToolResults = false };
        telegram.WriteMessage(MonitorTestMocks.CreateChannelMessage(conversationId: "42:13", channelId: "telegram", agentId: "nabu"));
        telegram.Complete();
        var images = new PicturesStore();
        await images.PutAsync("42:13", "c1", new ReadImage { VirtualPath = "/vault/cat.png", MediaType = "image/png", Bytes = [0x89] }, default);
        var envelope = JsonSerializer.SerializeToElement(new FsImageReadResult
        {
            FilePath = "/vault/cat.png", MediaType = "image/png", SizeBytes = 1, Shown = true
        }, FsResultContract.SerializerOptions);

        await RunAsync(telegram,
        [
            new AgentResponseUpdate { MessageId = "m1", Contents = [new TextContent("Looking.")] },
            new AgentResponseUpdate
            {
                MessageId = "m1", Contents = [new FunctionCallContent("c1", "file_read", new Dictionary<string, object?> { ["path"] = "/vault/cat.png" })]
            },
            new AgentResponseUpdate { MessageId = "t1", Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", envelope)] },
            new AgentResponseUpdate { MessageId = "m2", Contents = [new TextContent("A cat.")] }
        ], images);

        telegram.SentReplies.Select(r => r.ContentType)
            .ShouldBe([ReplyContentType.Text, ReplyContentType.ToolCall, ReplyContentType.Text, ReplyContentType.StreamComplete]);
        telegram.StoredAttachments.ShouldBeEmpty();
    }

    // A file shown to the person reaches them wherever the turn delivers: a chat that draws answers keeps
    // a copy and is told of it on the answer's step, apart from what the model looked at; a channel that
    // draws no answers (Telegram) is handed the file itself.
    [Fact]
    public async Task AFileShownToThePerson_IsKeptWhereAnswersAreDrawn_AndSentWhereTheyAreNot()
    {
        var webchat = new FakeChannelConnection { ChannelId = "signalr", ShowsToolCalls = true };
        webchat.WriteMessage(MonitorTestMocks.CreateChannelMessage(conversationId: "42:13", channelId: "signalr", agentId: "nabu"));
        webchat.Complete();
        var telegram = new FakeChannelConnection { ChannelId = "telegram", ShowsToolCalls = true, ShowsToolResults = false };
        telegram.WriteMessage(MonitorTestMocks.CreateChannelMessage(conversationId: "42:13", channelId: "telegram", agentId: "nabu"));
        telegram.Complete();

        foreach (var channel in new[] { webchat, telegram })
        {
            var files = new PicturesStore();
            await files.PutAsync("42:13", "c1#shown",
                new ReadImage { VirtualPath = "/sandbox/report.pdf", MediaType = "application/pdf", Bytes = [1, 2, 3] }, default);
            var envelope = JsonSerializer.SerializeToElement(new FsShownFileResult
            {
                FilePath = "/sandbox/report.pdf", FileName = "report.pdf", MediaType = "application/pdf", SizeBytes = 3, ShownToPerson = true
            }, FsResultContract.SerializerOptions);

            await RunAsync(channel,
            [
                new AgentResponseUpdate
                {
                    MessageId = "m1", Contents = [new FunctionCallContent("c1", "file_show", new Dictionary<string, object?> { ["filePath"] = "/sandbox/report.pdf" })]
                },
                new AgentResponseUpdate { MessageId = "t1", Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", envelope)] },
                new AgentResponseUpdate { MessageId = "m2", Contents = [new TextContent("Here it is.")] }
            ], files);

            files.Deleted.ShouldBe(["42:13|c1#shown"]);
        }

        var kept = webchat.StoredAttachments.ShouldHaveSingleItem();
        (kept.ConversationId, kept.Attachment.Id, kept.Attachment.FileName).ShouldBe(("42:13", "42-13/shown-c1", "report.pdf"));
        kept.Bytes.ShouldBe([1, 2, 3]);
        var answer = Step(webchat.SentReplies.Single(r => r.ContentType == ReplyContentType.ToolResult));
        answer.Images.ShouldBeNull();
        answer.Shown.ShouldNotBeNull().ShouldHaveSingleItem().Id.ShouldBe("42-13/shown-c1");
        webchat.SentFiles.ShouldBeEmpty();

        var sent = telegram.SentFiles.ShouldHaveSingleItem();
        (sent.ConversationId, sent.File.FileName, sent.File.MediaType).ShouldBe(("42:13", "report.pdf", "application/pdf"));
        sent.Bytes.ShouldBe([1, 2, 3]);
        telegram.StoredAttachments.ShouldBeEmpty();
        telegram.SentReplies.Select(r => r.ContentType)
            .ShouldBe([ReplyContentType.ToolCall, ReplyContentType.Text, ReplyContentType.StreamComplete]);
    }

    // A copy the chat would not keep is not named on the answer: the page would draw a file it cannot open.
    [Fact]
    public async Task AShownFileTheChatWouldNotKeep_IsNotNamedOnTheAnswer()
    {
        var webchat = new FakeChannelConnection { ChannelId = "signalr", ShowsToolCalls = true, KeepsCopies = false };
        webchat.WriteMessage(MonitorTestMocks.CreateChannelMessage(conversationId: "42:13", channelId: "signalr", agentId: "nabu"));
        webchat.Complete();
        var files = new PicturesStore();
        await files.PutAsync("42:13", "c1#shown",
            new ReadImage { VirtualPath = "/sandbox/report.pdf", MediaType = "application/pdf", Bytes = [1, 2, 3] }, default);
        var envelope = JsonSerializer.SerializeToElement(new FsShownFileResult
        {
            FilePath = "/sandbox/report.pdf", FileName = "report.pdf", MediaType = "application/pdf", SizeBytes = 3, ShownToPerson = true
        }, FsResultContract.SerializerOptions);

        await RunAsync(webchat,
        [
            new AgentResponseUpdate { MessageId = "m1", Contents = [new FunctionCallContent("c1", "file_show", new Dictionary<string, object?>())] },
            new AgentResponseUpdate { MessageId = "t1", Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", envelope)] }
        ], files);

        Step(webchat.SentReplies.Single(r => r.ContentType == ReplyContentType.ToolResult)).Shown.ShouldBeNull();
    }

    // What a worker does inside the call that ran it is sent as that call's own steps, under the kind a
    // channel that shows calls already reads, and is no reply any more than the call is.
    [Fact]
    public async Task WhatAWorkerDid_IsSentAsStepsOfTheCallThatRanIt_AndOnlyWhereCallsAreShown()
    {
        var webchat = Channel("signalr", showsToolCalls: true);
        var telegram = Channel("telegram", showsToolCalls: false);
        AgentResponseUpdate[] updates =
        [
            new() { MessageId = "m1", Contents = [new FunctionCallContent("c1", "run_subagent", new Dictionary<string, object?>())] },
            new()
            {
                MessageId = "m1",
                Contents = [new WorkerActivityContent("c1", [new WorkerStep(0, Reasoning: "looking")])]
            },
            new() { MessageId = "m2", Contents = [new TextContent("Found it.")] }
        ];

        await RunAsync(webchat, updates);
        await RunAsync(telegram, updates);

        webchat.SentReplies.Select(r => r.ContentType)
            .ShouldBe([ReplyContentType.ToolCall, ReplyContentType.ToolCall, ReplyContentType.Text, ReplyContentType.StreamComplete]);
        var said = Step(webchat.SentReplies[1]);
        (said.CallId, said.Name).ShouldBe(("c1", null));
        said.Steps.ShouldHaveSingleItem().Reasoning.ShouldBe("looking");
        webchat.SentReplies[1].MessageId.ShouldBe("m1");
        telegram.SentReplies.Select(r => r.ContentType).ShouldBe([ReplyContentType.Text, ReplyContentType.StreamComplete]);
    }

    // That the conversation was summarised mid-turn is sent as a step of the call its round ended on,
    // in the kind a channel that shows calls already reads: a mark alone, which a page folds onto the call.
    [Fact]
    public async Task ThatTheConversationWasSummarised_IsSentAsAStepOfItsCall_AndOnlyWhereCallsAreShown()
    {
        var webchat = Channel("signalr", showsToolCalls: true);
        var telegram = Channel("telegram", showsToolCalls: false);
        AgentResponseUpdate[] updates =
        [
            new() { MessageId = "m1", Contents = [new FunctionCallContent("c1", "look", new Dictionary<string, object?>())] },
            new() { MessageId = "m1", Contents = [new ConversationCompactedContent("c1", new CompactionMark(900))] },
            new() { MessageId = "m1", Contents = [new ConversationCompactedContent("c1", new CompactionMark(900, 120))] },
            new() { MessageId = "m2", Contents = [new TextContent("Found it.")] }
        ];

        await RunAsync(webchat, updates);
        await RunAsync(telegram, updates);

        webchat.SentReplies.Select(r => r.ContentType).ShouldBe(
        [
            ReplyContentType.ToolCall, ReplyContentType.ToolCall, ReplyContentType.ToolCall, ReplyContentType.Text,
            ReplyContentType.StreamComplete
        ]);
        var begun = Step(webchat.SentReplies[1]);
        (begun.CallId, begun.Name, begun.Outcome).ShouldBe(("c1", null, null));
        begun.Compacted.ShouldBe(new CompactionMark(900));
        Step(webchat.SentReplies[2]).Compacted.ShouldBe(new CompactionMark(900, 120));
        webchat.SentReplies[2].MessageId.ShouldBe("m1");
        telegram.SentReplies.Select(r => r.ContentType).ShouldBe([ReplyContentType.Text, ReplyContentType.StreamComplete]);
    }

    // An error the turn went on past is a step of the call it came after, where the turn's own error ends the
    // reply: sent as that, it broke the reply in two on the page and was read out as its end elsewhere. Its
    // deployment's operator is told of it all the same.
    [Fact]
    public async Task AnErrorTheTurnWentOnPast_IsSentOnItsCall_AndNeverAsTheRepliesError()
    {
        var webchat = Channel("signalr", showsToolCalls: true);
        var telegram = Channel("telegram", showsToolCalls: false);
        IReadOnlyList<AgentResponseUpdate> updates =
        [
            new() { MessageId = "m1", Contents = [new FunctionCallContent("c1", "mcp__x__glob")] },
            new() { MessageId = "m2", Contents = [TemporaryError.After("c1", new ErrorContent("overloaded") { ErrorCode = "server_is_overloaded" })] },
            new() { MessageId = "m3", Contents = [new TextContent("Found it.")] }
        ];

        var published = await RunAsync(webchat, updates);
        await RunAsync(telegram, updates);

        webchat.SentReplies.Select(r => r.ContentType).ShouldBe(
            [ReplyContentType.ToolCall, ReplyContentType.ToolCall, ReplyContentType.Text, ReplyContentType.StreamComplete]);
        var error = Step(webchat.SentReplies[1]);
        (error.CallId, error.Name, error.Outcome).ShouldBe(("c1", null, null));
        error.ErrorsAfter.ShouldBe(["overloaded"]);
        telegram.SentReplies.Select(r => r.ContentType).ShouldBe([ReplyContentType.Text, ReplyContentType.StreamComplete]);
        published.OfType<ErrorEvent>().ShouldHaveSingleItem().ErrorType.ShouldBe("server_is_overloaded");
    }

    // A picture a tool showed the model is copied to the chat, which keeps it beside the conversation, and
    // the answer names that copy, so the page can show what the model saw.
    [Fact]
    public async Task AnAnswerThatShowedAPicture_CopiesItToTheChat_AndNamesTheCopy()
    {
        var webchat = Channel("signalr", showsToolCalls: true);
        var images = new PicturesStore();
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        await images.PutAsync("42:13", "c1", new ReadImage { VirtualPath = "/vault/cat.png", MediaType = "image/png", Bytes = png }, default);
        var envelope = JsonSerializer.SerializeToElement(new FsImageReadResult
        {
            FilePath = "/vault/cat.png", MediaType = "image/png", SizeBytes = 4, Shown = true
        }, FsResultContract.SerializerOptions);

        await RunAsync(webchat,
        [
            new AgentResponseUpdate
            {
                MessageId = "m1", Contents = [new FunctionCallContent("c1", "file_read", new Dictionary<string, object?> { ["path"] = "/vault/cat.png" })]
            },
            new AgentResponseUpdate { MessageId = "t1", Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", envelope)] },
            new AgentResponseUpdate { MessageId = "m2", Contents = [new TextContent("A cat.")] }
        ], images);

        var kept = webchat.StoredAttachments.ShouldHaveSingleItem();
        (kept.ConversationId, kept.Attachment.Id, kept.Attachment.MediaType).ShouldBe(("42:13", "42-13/tool-c1", "image/png"));
        kept.Bytes.ShouldBe(png);
        Step(webchat.SentReplies.Single(r => r.ContentType == ReplyContentType.ToolResult))
            .Images.ShouldHaveSingleItem().Id.ShouldBe("42-13/tool-c1");
    }

    private sealed class PicturesStore : IReadImageStore
    {
        private readonly Dictionary<string, ReadImage> _images = [];

        public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct)
        {
            _images[$"{conversationId}|{callId}"] = image;
            return Task.CompletedTask;
        }

        public Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
            Task.FromResult(_images.GetValueOrDefault($"{conversationId}|{callId}"));

        public List<string> Deleted { get; } = [];

        public Task DeleteAsync(string conversationId, string callId, CancellationToken ct)
        {
            Deleted.Add($"{conversationId}|{callId}");
            return Task.CompletedTask;
        }
    }

    private static ToolCallStep Step(SendReplyParams reply) =>
        JsonSerializer.Deserialize<ToolCallStep>(reply.Content, ChannelProtocol.SerializerOptions)!;

    private static FakeChannelConnection Channel(string id, bool showsToolCalls)
    {
        var channel = new FakeChannelConnection { ChannelId = id, ShowsToolCalls = showsToolCalls };
        channel.WriteMessage(MonitorTestMocks.CreateChannelMessage(
            conversationId: "42:13", channelId: id, agentId: "nabu"));
        channel.Complete();
        return channel;
    }

    private static Task<List<MetricEvent>> RunAsync(IChannelConnection channel) => RunAsync(channel,
    [
        new AgentResponseUpdate
        {
            MessageId = "m1",
            Contents = [new FunctionCallContent("c1", "mcp__x__glob", new Dictionary<string, object?> { ["pattern"] = "*" })]
        },
        new AgentResponseUpdate
        {
            MessageId = "t1", Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", "a.txt")]
        },
        new AgentResponseUpdate { MessageId = "m2", Contents = [new TextContent("Found a.txt.")] }
    ]);

    private static async Task<List<MetricEvent>> RunAsync(
        IChannelConnection channel, IReadOnlyList<AgentResponseUpdate> updates, IReadImageStore? images = null)
    {
        var published = new List<MetricEvent>();
        var metrics = new Mock<IMetricsPublisher>();
        metrics.Setup(m => m.Publish(It.IsAny<MetricEvent>()))
            .Callback((MetricEvent e) => { lock (published) { published.Add(e); } });

        await new ChatMonitor(
                ConnectionSet.Of([channel]),
                MonitorTestMocks.CreateAgentFactory(new FakeAiAgent { UpdatesToYield = [.. updates] }),
                MonitorTestMocks.CreateThreadResolver(),
                metrics.Object,
                null,
                new Mock<ILogger<ChatMonitor>>().Object,
                TestAssertions.Verifier(),
                readImages: images)
            .Monitor(CancellationToken.None);
        return published;
    }
}