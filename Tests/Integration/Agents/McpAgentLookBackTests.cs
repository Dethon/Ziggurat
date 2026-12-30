using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.Extensions;
using Domain.Prompts;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Metrics;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain.Monitor;

namespace Tests.Integration.Agents;

// A conversation read through its summary, and the model looking up in it what the summary left out, with the file tools
// it has already: the real agent, its history and its client, over a server with files and a scripted model.
public class McpAgentLookBackTests(McpVaultServerFixture vault) : IClassFixture<McpVaultServerFixture>, IAsyncLifetime
{
    private static readonly AgentKey _key = new("1:1", "jonas");
    private static readonly string _search = FileSystemToolFeature.Callable(VfsTextSearchTool.Name);
    private static readonly string _read = FileSystemToolFeature.Callable(VfsFileReadTool.Name);

    private readonly InMemoryLines _lines = new();
    private readonly Kept _kept = new();
    private FakeOpenRouter _model = null!;

    public async Task InitializeAsync() => _model = await FakeOpenRouter.StartAsync();

    public async Task DisposeAsync() => await _model.DisposeAsync();

    [Fact]
    public async Task WhatASummaryLeftOut_IsFoundInTheConversation_ByTheToolsTheSummaryNames()
    {
        await ASummarisedConversationAsync();
        _model.Script(Calling(_search, ("path", "/conversation"), ("query", "gate code")), _ => FakeOpenRouter.Saying("4711-B."));

        await AskAsync("what was the code?", FileSystemToolFeature.AllToolKeys);

        var asked = _model.Requests[0];
        asked.Body.ToJsonString().ShouldNotContain("4711-B");
        asked.Body.ToJsonString().ShouldNotContain(ConversationFileSystem.OptionsKey);
        Texts(asked).ShouldContain(text => text.Contains("They read a note about a gate.") && text.EndsWith(CompactionPrompt.KeptInFull, StringComparison.Ordinal));
        CompactionPrompt.KeptInFull.ShouldContain($"`{_search}`");
        CompactionPrompt.KeptInFull.ShouldContain($"`{_read}`");
        asked.ToolNames.ShouldContain(_search);
        asked.ToolNames.ShouldContain(_read);
        var found = _model.Requests[^1].ToolOutputs.ShouldHaveSingleItem();
        found.ShouldContain("/conversation/0001.md");
        found.ShouldContain("4711-B");
    }

    // A long turn is summarised while it runs, when the store holds nothing of it.
    [Fact]
    public async Task TheTurnUnderWay_IsThereToo_AsFarAsItsRoundsAreFinished()
    {
        await ASummarisedConversationAsync();
        vault.CreateFile("animal.md", "the animal is a zebra-42");
        _model.Script(
            Calling(_read, ("filePath", "/vault/animal.md")),
            Calling(_search, ("path", "/conversation"), ("query", "zebra-42")),
            _ => FakeOpenRouter.Saying("A zebra."));

        await AskAsync("which animal?", FileSystemToolFeature.AllToolKeys);

        _model.Requests[^1].ToolOutputs[^1].ShouldContain("/conversation/0002.md");
    }

    // The prompt says its list of mounts is complete and any other path out of reach, which a model holds against whatever
    // names one later: so it lists this one from the first turn, and the summary only says when it is of use.
    [Fact]
    public async Task ItIsAmongTheMountsThePromptLists_BeforeThereIsASummaryAndAfter()
    {
        _model.Script(FakeOpenRouter.Saying("Hi."), FakeOpenRouter.Saying("No idea."));

        await AskAsync("hola", FileSystemToolFeature.AllToolKeys);
        await ASummarisedConversationAsync();
        await AskAsync("what was the code?", FileSystemToolFeature.AllToolKeys);

        _model.Requests.Count.ShouldBe(2);
        _model.Requests.ShouldAllBe(asked => asked.SystemPrompt!.Contains($"- `{ConversationFileSystem.Root}` — "));
        _model.Requests[1].SystemPrompt.ShouldBe(_model.Requests[0].SystemPrompt);
        Texts(_model.Requests[0]).ShouldNotContain(text => text.Contains(CompactionPrompt.KeptInFull));
    }

    // An agent given no file tools, or only one of the two the summary would name, has no way there.
    [Theory]
    [InlineData]
    [InlineData(VfsFileReadTool.Key)]
    public async Task AnAgentThatCannotSearchAndRead_IsNotSentThere(params string[] fileTools)
    {
        await ASummarisedConversationAsync();
        _model.Script(FakeOpenRouter.Saying("No idea."));

        await AskAsync("what was the code?", fileTools.ToHashSet());

        var asked = _model.Requests.ShouldHaveSingleItem().Body.ToJsonString();
        asked.ShouldContain("They read a note about a gate.");
        asked.ShouldNotContain("/conversation");
    }

    private async Task ASummarisedConversationAsync()
    {
        var first = new ChatMessage(ChatRole.User, "read the note");
        first.SetEntryId("turn-1");
        await _lines.Store.AppendMessagesAsync(_key.ToString(),
        [
            first,
            new(ChatRole.Assistant, [new FunctionCallContent("c1", _read, new Dictionary<string, object?> { ["filePath"] = "/vault/note.md" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", """{"content":"1: # Gate\n2: the gate code is 4711-B","totalLines":2}""")]),
            new(ChatRole.Assistant, "Noted.")
        ]);
        await _kept.KeepAsync(_key.ToString(), ConversationCompaction.OfTurn("turn-1", "They read a note about a gate."), default);
    }

    private async Task AskAsync(string text, IReadOnlySet<string> fileTools)
    {
        using var client = new OpenRouterChatClient(
            _model.ApiUrl, "sk-or-fake", "fake/model", summaries: new ConversationSummaries(_kept, _key.ToString(), _ => null));
        await using var agent = new McpAgent(
            TestAgentSpec.Named(_key.ConversationId) with
            {
                McpServerEndpoints = [McpServerEndpoint.Configured(vault.McpEndpoint, McpTestSecret.Value)],
                FilesystemEnabledTools = fileTools
            },
            client, _lines.Store, NoOpMetricsPublisher.Instance, TimeProvider.System, [], [], callTokens: McpTestSecret.CallTokens);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await agent.RunAsync(
            [new ChatMessage(ChatRole.User, text)],
            await agent.DeserializeSessionAsync(JsonSerializer.SerializeToElement(_key.ToString())), cancellationToken: budget.Token);
    }

    private static Func<JsonObject, string> Calling(string tool, params (string Name, string Value)[] arguments) =>
        FakeOpenRouter.CallingToolNamed(tool, new JsonObject(arguments.Select(a => KeyValuePair.Create(a.Name, (JsonNode?)a.Value))).ToJsonString());

    private static IReadOnlyList<string> Texts(FakeOpenRouter.Request request) =>
    [
        .. request.Body["input"]!.AsArray()
            .Where(item => item!["type"]?.GetValue<string>() == "message")
            .Select(item => item!["content"]![0]!["text"]!.GetValue<string>())
    ];

    private sealed class Kept : IConversationCompactions
    {
        private readonly Dictionary<string, ConversationCompaction> _byHistory = [];

        public Task<ConversationCompaction?> FindAsync(string history, CancellationToken ct) => Task.FromResult(_byHistory.GetValueOrDefault(history));

        public Task KeepAsync(string history, ConversationCompaction compaction, CancellationToken ct)
        {
            _byHistory[history] = compaction;
            return Task.CompletedTask;
        }
    }
}