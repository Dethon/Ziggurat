using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Domain.Exceptions;
using Domain.Judgments;
using Domain.Memory;
using Domain.Skills;
using Infrastructure.StateManagers;
using Infrastructure.Utils;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;
using Tests.Unit;
using Tests.Unit.Domain.Skills;

namespace Tests.Integration.Agents;

// A built app's ask, as the agent runs it: a message on the deployment's `apps` channel carrying the app
// turn, handed to the monitor with the household's agents built by the real factory against the fake
// model, a real server dialled, the real recall hook and a skill judge. The same person's ordinary turn
// with the same agent, beside it, sends everything the ask must not — the persona, every kind of tool,
// the skills, a recall block — so each absence below is one that could have been there.
//   AppTurnAgentTests.cs            the fixture; how an ask is answered: schema, model, follow-ups, images
//   AppTurnAgentTests.Scope.cs      what an ask is sent and offered, and whose usage it is
//   AppTurnAgentTests.Approvals.cs  calls that would be asked, and writes a later turn would act on
//   AppTurnAgentTests.Tools.cs      the tools an ask's page carries out itself
//   AppTurnAgentTests.Checks.cs     a check's ask: its call token, and its mocked writes
//   AppTurnAgentTests.Harness.cs    the messages, the run, and the agent it runs against
//   AppTurnAgentTests.Kit.cs        the household server and mounts the asks call
public sealed partial class AppTurnAgentTests(RedisFixture redis, AppTurnAgentTests.Servers servers)
    : IClassFixture<RedisFixture>, IClassFixture<AppTurnAgentTests.Servers>, IAsyncLifetime
{
    private const string Household = "fedcba9876543210fedcba9876543210";
    private const string Instructions = "You are the carb estimator of this app. Answer with the grams of carbohydrate.";
    private const string AskText = "How many carbs in a slice of bread?";
    private const string ChatText = "What did I eat yesterday?";
    private const string Remembered = "Prefers answers in grams";
    private const string PatchableModel = "z-ai/glm-5.3-flash";

    private static readonly Account _viewer = new(Household, "0123456789abcdef0123456789abcdef");

    private static readonly AppTurn _app = new() { AppId = "a1b2c3d4e5f6", Instructions = Instructions };

    private FakeOpenRouter _model = null!;
    private readonly SugaryServer _server = servers.Sugary;
    private readonly KitCalls _kitCalls = servers.KitCalls;
    private readonly RunningServer _kit = servers.Kit;

    private readonly List<MetricEvent> _published = [];
    private readonly CapturingLoggerProvider _warnings = new(LogLevel.Warning);
    private readonly MemoryExtractionQueue _extractions = new();
    private readonly Mock<IEmbeddingService> _embeddings = new();
    private const string Answered = "Nothing was done: nobody here may approve that.";

    // What the person answers a question on their own chat.
    private ToolApprovalResult _personAnswers = ToolApprovalResult.Approved;

    // What the asking page answers a call of its own tool with.
    private Func<CallPageToolParams, string>? _page;

    private readonly ScriptedJudge _judge = new(_ => new JudgmentOutcome.Absent(AbsenceReason.Error));

    // One preloader for the conversation group and the agent's skills provider, as the host registers it: with
    // none on the agent's side nobody awaited the judgment, and a loaded run ended the turn before it asked.
    private ISkillPreloader Preloader =>
        _preloader ??= new SkillPreloader(_judge, new SkillPreloadSettings { DeadlineMs = 600 }, TimeProvider.System);

    private ISkillPreloader? _preloader;

    // The household's features: the apps feature on, unless a case turns it off.
    private FeaturesSection _features = new() { Apps = true };

    // The model is each case's own (what it was asked is what a case reads); the servers a turn reaches
    // are the class's, since a case reads of them only what the kit ran, and that is emptied here.
    public async Task InitializeAsync()
    {
        _kitCalls.Clear();
        _model = await FakeOpenRouter.StartAsync();
    }

    public Task DisposeAsync() => _model.DisposeAsync().AsTask();

    // The Sugary server, a turn's shared one by its address alone, and the household's own kit: started
    // once for the class, where a pair of them a case was nine times what the cases themselves took.
    public sealed class Servers : IAsyncLifetime
    {
        internal SugaryServer Sugary { get; private set; } = null!;

        internal KitCalls KitCalls { get; } = new();

        internal RunningServer Kit { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            Sugary = await SugaryServer.StartAsync();
            Kit = await InMemoryMcpServer.StartAsync(services =>
            {
                services.AddSingleton(KitCalls);
                services.AddSingleton(new MachineMount(KitCalls));
                services.AddSingleton(new ScheduleMount(KitCalls));
                services.AddSingleton(new TimersMount(KitCalls));
                services.AddSingleton(new HomeMount(KitCalls));
                services.AddToolServer(new KitSettings())
                    .WithTools<KitTools>()
                    .AddFileSystemTools<MachineMount>()
                    .AddFileSystemResource<MachineMount>()
                    .AddFileSystemTools<ScheduleMount>()
                    .AddFileSystemResource<ScheduleMount>()
                    .AddFileSystemTools<TimersMount>()
                    .AddFileSystemResource<TimersMount>()
                    .AddFileSystemTools<HomeMount>()
                    .AddFileSystemResource<HomeMount>();
            });
        }

        public async Task DisposeAsync()
        {
            await Kit.DisposeAsync();
            await Sugary.DisposeAsync();
        }
    }

    // The apps server answers a schema's refusal as no retry and shows the reason on the preview alone
    // (AppAsks.Failed), so a check can say what to fix.
    [Theory]
    [InlineData(System.Net.HttpStatusCode.BadRequest, true, true)]
    [InlineData(System.Net.HttpStatusCode.BadRequest, false, false)]
    [InlineData(System.Net.HttpStatusCode.NotFound, true, false)]
    public async Task AProviderRefusingAnAsk_FailsItWithTheProvidersOwnReason_AsTheSchemasRefusalOnlyWhenItIsOne(
        System.Net.HttpStatusCode status, bool withSchema, bool schemaRefused)
    {
        const string reason = "Invalid schema for response_format 'carbs': 'minimum' is not supported";
        _model.Refuse(status, reason);

        var ask = Ask(turnKey: "ask-a");
        var (apps, _) = await RunAsync(withSchema
            ? ask with { ResponseFormat = new ResponseFormat { Name = "carbs", Schema = System.Text.Json.JsonDocument.Parse("""{"type":"object"}""").RootElement } }
            : ask);

        var failed = apps.SentReplies.Where(r => r.TurnKey == "ask-a" && r.ContentType == ReplyContentType.Error)
            .ShouldHaveSingleItem().Content;
        failed.ShouldContain(reason);
        ResponseFormatRefusedException.Answers(failed).ShouldBe(schemaRefused);
    }

    // As any channel's schema (ADR 0044): its minimum stays a minimum, not prose, and the tools are never strict.
    [Fact]
    public async Task AnAsksSchema_GoesToTheModelStrictAndAsWritten_OnlyToProvidersThatHonourIt()
    {
        const string schema =
            """{"type":"object","properties":{"grams":{"type":"number","minimum":0}},"required":["grams"],"additionalProperties":false}""";
        var ask = Ask(servers: [KitName]) with
        {
            ResponseFormat = new ResponseFormat { Name = "carbs", Schema = System.Text.Json.JsonDocument.Parse(schema).RootElement.Clone() }
        };

        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, ask);

        var body = RequestFor(AskText).Body;
        var format = body["text"]!["format"].ShouldBeOfType<JsonObject>();
        format["type"]!.GetValue<string>().ShouldBe("json_schema");
        format["name"]!.GetValue<string>().ShouldBe("carbs");
        format["strict"]!.GetValue<bool>().ShouldBeTrue();
        JsonNode.DeepEquals(format["schema"], JsonNode.Parse(schema)).ShouldBeTrue(format["schema"]?.ToJsonString());
        body["provider"]!["require_parameters"]!.GetValue<bool>().ShouldBeTrue();
        var tools = (body["tools"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        tools.ShouldNotBeEmpty();
        tools.ShouldAllBe(tool => tool["strict"] == null || !tool["strict"]!.GetValue<bool>());
        System.Text.Json.JsonDocument.Parse(AnswerOf(apps, "ask-turn")).RootElement.GetProperty("grams")
            .ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Number);
    }

    [Fact]
    public async Task AFollowUp_SeesTheEarlierExchange_AndCarriesItsOwnFormatOrNone()
    {
        const string followUpText = "And with butter on it?";
        var conversation = ConversationIdGenerator.CreateFor(ConversationIdGenerator.NewTopicId()).ConversationId;
        var history = new RedisThreadStateStore(
            redis.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(5) }, TimeProvider.System);
        var first = Ask() with
        {
            ConversationId = conversation,
            ResponseFormat = new ResponseFormat
            {
                Name = "carbs",
                Schema = System.Text.Json.JsonDocument.Parse(
                    """{"type":"object","properties":{"grams":{"type":"number"}},"required":["grams"],"additionalProperties":false}""")
                    .RootElement.Clone()
            }
        };
        var followUp = Ask(followUpText, turnKey: "follow-up-turn") with { ConversationId = conversation };

        var (apps, _) = await RunAsync(Jonas(), history, first, followUp);

        var firstAnswer = AnswerOf(apps, "ask-turn");
        System.Text.Json.JsonDocument.Parse(firstAnswer).RootElement.GetProperty("grams")
            .ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Number);
        var second = RequestFor(followUpText);
        var said = TextsIn(second.Body["input"]!);
        said.ShouldContain(text => text.Contains(AskText, StringComparison.Ordinal));
        said.ShouldContain(text => text.Contains(firstAnswer, StringComparison.Ordinal));
        second.Body["text"]?["format"]?["type"]?.GetValue<string>().ShouldNotBe("json_schema");
        AnswerOf(apps, "follow-up-turn").ShouldNotBeEmpty();
        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
    }

    // Signed for the viewer and the ask's conversation, which the apps channel keeps them under.
    [Fact]
    public async Task AnAsksImages_AreFetchedOnTheAppsChannelForTheViewer_AndSentToTheModel()
    {
        var (apps, _) = await RunAsync(Jonas(), Mock.Of<IThreadStateStore>(), _plateImages, Ask() with { Attachments = [_plate] });

        var fetched = apps.Fetches.ShouldHaveSingleItem();
        fetched.Id.ShouldBe(_plate.Id);
        fetched.Turn!.Identity!.Account.ShouldBe(_viewer);
        fetched.Turn.ConversationId.ShouldBe(Ask().ConversationId);
        ImagesIn(RequestFor(AskText)).ShouldBe([Convert.ToBase64String(_plateBytes)]);
        AnswerOf(apps, "ask-turn").ShouldNotBeEmpty();
    }

    // They come back from the conversation's history, fetched again for the turn asking now.
    [Fact]
    public async Task AFollowUp_CarriesNoImages_AndTheModelStillSeesTheFirstAsks()
    {
        const string followUpText = "And if I scrape the sauce off?";
        var conversation = ConversationIdGenerator.CreateFor(ConversationIdGenerator.NewTopicId()).ConversationId;
        var history = new RedisThreadStateStore(
            redis.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(5) }, TimeProvider.System);
        var first = Ask() with { ConversationId = conversation, Attachments = [_plate] };
        var followUp = Ask(followUpText, turnKey: "follow-up-turn") with { ConversationId = conversation };

        var (apps, _) = await RunAsync(Jonas(), history, _plateImages, first, followUp);

        ImagesIn(RequestFor(followUpText)).ShouldBe([Convert.ToBase64String(_plateBytes)]);
        apps.Fetches.Select(f => f.Turn!.Identity!.Account).Distinct().ShouldBe([_viewer]);
        apps.Fetches.Select(f => f.Turn!.ConversationId).Distinct().ShouldBe([conversation]);
        AnswerOf(apps, "follow-up-turn").ShouldNotBeEmpty();
    }

    private static readonly byte[] _plateBytes = TestPictures.Png("plate");

    private static readonly AttachmentReference _plate = new()
    {
        Id = "ask-1/plate", FileName = "plate.png", MediaType = "image/png", SizeBytes = _plateBytes.Length
    };

    private static readonly IReadOnlyDictionary<string, byte[]> _plateImages = new Dictionary<string, byte[]>
    {
        [_plate.Id] = _plateBytes
    };

    // The base64 of every picture a request's input carries, as a data URL's payload.
    private static IReadOnlyList<string> ImagesIn(FakeOpenRouter.Request request) =>
    [
        .. TextsIn(request.Body["input"]!)
            .Where(text => text.StartsWith("data:image/", StringComparison.Ordinal))
            .Select(url => url[(url.IndexOf(',') + 1)..])
    ];

    // Every string a request's input carries, however its items nest them.
    private static IReadOnlyList<string> TextsIn(JsonNode node) => node switch
    {
        JsonArray array => [.. array.OfType<JsonNode>().SelectMany(TextsIn)],
        JsonObject item => [.. item.Select(field => field.Value).OfType<JsonNode>().SelectMany(TextsIn)],
        JsonValue value when value.TryGetValue<string>(out var text) => [text],
        _ => []
    };

    // The app's model travels as the ask's config patch, under the agent's usual patch rules.
    [Theory]
    [InlineData("z-ai/glm-5.3-flash", "z-ai/glm-5.3-flash")]
    [InlineData("vendor/a-model-nobody-offers", "deepseek/deepseek-v4.1-flash-1214")]
    public async Task AnAsksModel_AnswersIt_WhenTheAgentMayBePatchedToIt_ElseTheAgentsOwnDoes(string named, string answering)
    {
        var (apps, _) = await RunAsync(Ask() with { ConfigPatch = new AgentConfigPatch { Model = named } });

        RequestFor(AskText).Body["model"]!.GetValue<string>().ShouldBe(answering);
        AnswerOf(apps, "ask-turn").ShouldNotBeEmpty();
    }
}