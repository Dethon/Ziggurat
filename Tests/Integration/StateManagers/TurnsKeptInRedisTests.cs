using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Domain.Agents;
using Domain.DTOs;
using Domain.Extensions;
using Infrastructure.Agents.ChatClients;
using Infrastructure.StateManagers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shouldly;
using StackExchange.Redis;
using Tests.Integration.Fixtures;

namespace Tests.Integration.StateManagers;

// What a turn leaves of its conversation in Redis, run through the agent framework as the deployment runs it:
// kept in the shape conversations were kept in before, with nothing else of the line touched.
[Trait("Category", "Integration")]
public partial class TurnsKeptInRedisTests(RedisFixture redis) : IClassFixture<RedisFixture>
{
    private readonly string _key = new AgentKey($"{Random.Shared.NextInt64(1_000_000, 9_000_000)}:7", "jonas").ToString();

    private IDatabase Db => redis.Connection.GetDatabase();

    private RedisThreadStateStore NewStore() =>
        new(redis.Connection,
            new RetentionSettings
            {
                PurgeHorizon = TimeSpan.FromDays(365), ArchiveHorizon = TimeSpan.FromDays(182), SnippetLength = 120
            },
            TimeProvider.System);

    // A conversation kept before this build, in the very bytes: its line reads back, a turn on it writes none
    // of it again, and what the turn adds is in the same shape. The turn is the retry of the failed one the
    // line ends on, with a skill loaded ahead of its answer, so it drops, keeps a name and adds of each kind.
    [Fact]
    public async Task ATurnOnALineKeptBefore_LeavesItsBytes_AndAddsItsOwnInTheSameShape()
    {
        string[] before =
        [
            """{"AuthorName":null,"CreatedAt":null,"Role":"user","Contents":[{"$type":"text","Text":"Hola","Annotations":null,"AdditionalProperties":null}],"MessageId":null,"AdditionalProperties":{"SenderId":"sender-1","Model":"the/model","EntryId":"d2238aa718fe4ef0a116ba5d228f06bf"}}""",
            """{"AuthorName":null,"CreatedAt":null,"Role":"assistant","Contents":[{"$type":"reasoning","Text":"hm","ProtectedData":null,"Annotations":null,"AdditionalProperties":null},{"$type":"functionCall","Name":"lookup","Arguments":{"q":"a"},"InformationalOnly":true,"CallId":"c1","Annotations":null,"AdditionalProperties":null}],"MessageId":"m0","AdditionalProperties":{"Timestamp":"2026-12-26T10:44:19.9502458+00:00","Model":"the/model","EntryId":"a7f49036702c4ab18896ef055b3f06a4"}}""",
            """{"AuthorName":null,"CreatedAt":"2026-12-26T10:44:19.9493636+00:00","Role":"tool","Contents":[{"$type":"functionResult","Result":"found","CallId":"c1","Annotations":null,"AdditionalProperties":null}],"MessageId":"67b444f7a5494a05a3413097860601ed","AdditionalProperties":{"Timestamp":"2026-12-26T10:44:19.9502458+00:00","Model":"the/model","EntryId":"5950f12a5a4044baa8b2301fe84a46dc"}}""",
            """{"AuthorName":null,"CreatedAt":null,"Role":"assistant","Contents":[{"$type":"text","Text":"Once upon","Annotations":null,"AdditionalProperties":null}],"MessageId":"m0","AdditionalProperties":{"Interrupted":true,"Timestamp":"2026-12-26T10:44:19.8979458+00:00","Model":"the/model","EntryId":"76732e3bfe3f472aa93bf4db7e9706ee"}}"""
        ];
        string[] failed =
        [
            """{"AuthorName":null,"CreatedAt":null,"Role":"user","Contents":[{"$type":"text","Text":"Otra","Annotations":null,"AdditionalProperties":null}],"MessageId":null,"AdditionalProperties":{"SenderId":"sender-1","Model":"the/model","FailedTurn":true,"EntryId":"kept-name"}}""",
            """{"AuthorName":null,"CreatedAt":null,"Role":"assistant","Contents":[{"$type":"text","Text":"An error occurred: the provider fell over","Annotations":null,"AdditionalProperties":null}],"MessageId":null,"AdditionalProperties":{"FailedTurn":true,"Timestamp":"2026-12-26T10:44:19.9589058+00:00","Model":"the/model","EntryId":"1d009fbb37bd42afb57de4905942d5fc"}}"""
        ];
        await Db.ListRightPushAsync(_key, [.. before.Concat(failed).Select(raw => (RedisValue)raw)]);
        var model = new Model(
            [new TextReasoningContent("hm"), new FunctionCallContent("c2", "lookup", new Dictionary<string, object?> { ["q"] = "b" })],
            [new TextContent("Found it.")]);

        await RunAsync(model, "Otra", new PreloadedSkill());

        model.Asked[0].Select(m => m.Text).ShouldBe(["Hola", "", "", "Once upon", "Otra", "", ""]);
        var line = (await Db.ListRangeAsync(_key)).Select(raw => raw.ToString()).ToList();
        line.Take(before.Length).ShouldBe(before);
        line.Skip(before.Length).Select(Masked).ShouldBe(
        [
            """{"AuthorName":null,"CreatedAt":null,"Role":"user","Contents":[{"$type":"text","Text":"Otra","Annotations":null,"AdditionalProperties":null}],"MessageId":null,"AdditionalProperties":{"SenderId":"sender-1","Model":"the/model","EntryId":"kept-name"}}""",
            """{"AuthorName":null,"CreatedAt":null,"Role":"assistant","Contents":[{"$type":"functionCall","Name":"load_skill","Arguments":null,"InformationalOnly":false,"CallId":"host-1","Annotations":null,"AdditionalProperties":null}],"MessageId":null,"AdditionalProperties":{"_attribution":{"SourceType":{"Value":"AIContextProvider"},"SourceId":"Tests.Integration.StateManagers.TurnsKeptInRedisTests\u002BPreloadedSkill"},"EntryId":"(new)"}}""",
            """{"AuthorName":null,"CreatedAt":null,"Role":"tool","Contents":[{"$type":"functionResult","Result":"how to","CallId":"host-1","Annotations":null,"AdditionalProperties":null}],"MessageId":null,"AdditionalProperties":{"_attribution":{"SourceType":{"Value":"AIContextProvider"},"SourceId":"Tests.Integration.StateManagers.TurnsKeptInRedisTests\u002BPreloadedSkill"},"EntryId":"(new)"}}""",
            """{"AuthorName":null,"CreatedAt":null,"Role":"assistant","Contents":[{"$type":"reasoning","Text":"hm","ProtectedData":null,"Annotations":null,"AdditionalProperties":null},{"$type":"functionCall","Name":"lookup","Arguments":{"q":"b"},"InformationalOnly":true,"CallId":"c2","Annotations":null,"AdditionalProperties":null}],"MessageId":"m0","AdditionalProperties":{"Timestamp":"(now)","Model":"the/model","EntryId":"(new)"}}""",
            """{"AuthorName":null,"CreatedAt":"(now)","Role":"tool","Contents":[{"$type":"functionResult","Result":"found","CallId":"c2","Annotations":null,"AdditionalProperties":null}],"MessageId":"(new)","AdditionalProperties":{"Timestamp":"(now)","Model":"the/model","EntryId":"(new)"}}""",
            """{"AuthorName":null,"CreatedAt":null,"Role":"assistant","Contents":[{"$type":"text","Text":"Found it.","Annotations":null,"AdditionalProperties":null}],"MessageId":"m1","AdditionalProperties":{"Timestamp":"(now)","Model":"the/model","EntryId":"(new)"}}"""
        ]);
    }

    // A failed turn of several messages (steers that went in together) is retried by its last: the earlier
    // ones are read again by the model, which the framework marks as history, and kept again without that mark.
    [Fact]
    public async Task TheEarlierWordsOfARetriedTurn_AreKeptAsTheyWereKept()
    {
        var earlier = Failed(ChatRole.User, "in blue", "u1");
        await NewStore().AppendMessagesAsync(_key,
            [earlier, Failed(ChatRole.User, "and in red", "u2"), Failed(ChatRole.Assistant, "An error occurred: down", "e1")]);
        var model = new Model([new TextContent("Both it is.")]);

        await RunAsync(model, "and in red");

        model.Asked[0].Select(m => m.Text).ShouldBe(["in blue", "and in red"]);
        var line = await LineAsync();
        line.Select(m => (m.Text, m.GetEntryId() is "u1" or "u2", m.IsFailedTurn())).ShouldBe(
            [("in blue", true, false), ("and in red", true, false), ("Both it is.", false, false)]);
        line[0].AdditionalProperties!.Keys.ShouldBe(["EntryId"]);
    }

    // An agent that dies mid-turn clears no mark, and a conversation that kept one for good could never be
    // rewritten again: the mark a turn runs under ends by itself, later than any turn does.
    [Fact]
    public async Task TheMarkATurnRunsUnder_EndsByItself_AndGoesWithItsTurn()
    {
        TimeSpan? left = null;
        var model = new Model([new TextContent("Hi.")])
        {
            WhenAsked = async () => left = await Db.KeyTimeToLiveAsync(RedisThreadStateStore.TurnInFlightKey(_key))
        };

        await RunAsync(model, "Hola");

        left.ShouldNotBeNull().ShouldBeInRange(TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        (await Db.KeyExistsAsync(RedisThreadStateStore.TurnInFlightKey(_key))).ShouldBeFalse();
    }

    private static string Masked(string raw) => NamesAndTimes().Replace(raw, m => $"\"{m.Groups[1].Value}\":\"{(m.Groups[2].Success ? "(now)" : "(new)")}\"");

    [GeneratedRegex("""
                    "(EntryId|MessageId|Timestamp|CreatedAt)":"(?:(\d{4}-[^"]+)|[0-9a-f]{32})"
                    """)]
    private static partial Regex NamesAndTimes();

    private async Task<IReadOnlyList<ChatMessage>> LineAsync() => await NewStore().GetMessagesAsync(_key) ?? [];

    private static ChatMessage Failed(ChatRole role, string text, string entryId)
    {
        var message = new ChatMessage(role, text);
        message.SetEntryId(entryId);
        message.MarkFailedTurn();
        return message;
    }

    private async Task RunAsync(Model model, string text, params AIContextProvider[] beside)
    {
        var history = new RedisChatMessageStore(NewStore());
        var agent = model.AsAIAgent(new ChatClientAgentOptions
        {
            ChatHistoryProvider = history,
            AIContextProviders = beside,
            ChatOptions = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "found", "lookup")] }
        });
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue(RedisChatMessageStore.StateKey, _key);
        var message = new ChatMessage(ChatRole.User, text);
        message.SetSenderId("sender-1");
        message.SetModel("the/model");
        history.BeginCollecting(session);
        await foreach (var update in agent.RunStreamingAsync([message], session))
        {
            history.Collect(session, update);
        }
    }

    // A skill loaded ahead of the answer, as SkillsProvider hands the pair a load leaves.
    private sealed class PreloadedSkill : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default) =>
            new(new AIContext
            {
                Messages =
                [
                    new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("host-1", "load_skill")]),
                    new ChatMessage(ChatRole.Tool, [new FunctionResultContent("host-1", "how to")])
                ]
            });
    }

    // Each call to the model streams the next of its rounds, and a call past them ends the turn.
    private sealed class Model(params IReadOnlyList<AIContent>[] rounds) : IChatClient
    {
        public List<IReadOnlyList<ChatMessage>> Asked { get; } = [];

        public Func<Task> WhenAsked { get; init; } = () => Task.CompletedTask;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var round = Asked.Count;
            Asked.Add([.. messages]);
            await WhenAsked();
            if (round < rounds.Length)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [.. rounds[round]]) { MessageId = $"m{round}" };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}