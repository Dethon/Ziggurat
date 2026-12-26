using System.ClientModel;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Judgments;
using Domain.Memory;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Judgments;
using Infrastructure.Memory;
using Infrastructure.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenAI;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Eval.ModelChecks;

// Whether the shipped memory models still answer the memory prompts in the formats they ask for: a
// measure of the real models, not of the code, so it is part of the eval and runs only when one is
// armed (ZIGGURAT_EVAL=1). The parsing on our side is pinned against canned answers in Tests/Unit/Memory.
[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MemoryExtractionResponseFormatTests : IAsyncLifetime
{
    private static readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddUserSecrets<MemoryExtractionResponseFormatTests>()
        .AddEnvironmentVariables()
        .Build();

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => Task.Delay(TimeSpan.FromMilliseconds(500));

    private static (string apiUrl, string apiKey, string model) GetConfig()
    {
        Skip.IfNot(EvalGate.IsArmed, EvalGate.Reason);
        var apiKey = EvalGate.ApiKey is { Length: > 0 } key
            ? key
            : throw new SkipException("openRouter:apiKey not set in user secrets");
        var apiUrl = _configuration["openRouter:apiUrl"] ?? "https://openrouter.ai/api/v1/";
        var model = _configuration["Memory:Extraction:Model"] ?? "~deepseek/deepseek-v4-flash-latest:nitro";
        return (apiUrl, apiKey, model);
    }

    private static (OpenRouterMemoryExtractor Extractor, IReadOnlyCollection<string> Warnings) CreateExtractor(
        string apiUrl, string apiKey, string model)
    {
        var chatClient = new OpenAIClient(
                new ApiKeyCredential(apiKey),
                new OpenAIClientOptions { Endpoint = new Uri(apiUrl) })
            .GetChatClient(model)
            .AsIChatClient();

        var store = new Mock<IMemoryStore>();
        store.Setup(s => s.GetProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PersonalityProfile?)null);

        var logs = CapturingLoggerProvider.ForLevel(LogLevel.Warning);
        var logger = LoggerFactory.Create(builder => builder.AddProvider(logs))
            .CreateLogger<SideRequests>();

        return (new OpenRouterMemoryExtractor(new SideRequests(_ => chatClient, logger), store.Object), logs.Messages);
    }

    [SkippableFact]
    public async Task ExtractAsync_WithRichMessage_ReturnsValidCandidates()
    {
        var (apiUrl, apiKey, model) = GetConfig();
        var (extractor, warnings) = CreateExtractor(apiUrl, apiKey, model);

        var result = await LlmAttempt.UntilAsync(
            () => LlmAttempt.WithinAsync(LlmAttempt.Budget, ct => extractor.ExtractAsync(
                [new ChatMessage(ChatRole.User,
                    "I'm a senior Python developer at Google. I prefer dark mode and use Vim keybindings. " +
                    "I'm currently learning Rust and working on a distributed cache project.")],
                "test_user", null, ModelPayer.Deployment, ct)),
            candidates => candidates.Count > 0);

        result.ShouldNotBeEmpty(LlmAttempt.Explain(
            "LLM should extract at least one memory candidate", warnings));

        foreach (var candidate in result)
        {
            candidate.Content.ShouldNotBeNullOrWhiteSpace("Each candidate must have content");
            Enum.IsDefined(candidate.Category).ShouldBeTrue(
                $"Category '{candidate.Category}' should be a valid MemoryCategory");
            candidate.Importance.ShouldBeInRange(0, 1);
            candidate.Confidence.ShouldBeInRange(0, 1);
            candidate.Tags.ShouldNotBeNull();
        }
    }

    // A person asking for a remembered fact to be forgotten wants it gone. The agent's forget tool
    // removed it, and the extractor then stored "The user's daughter is not called Lucía; the
    // earlier information was wrong" from the same message - keeping the very name they asked to be
    // forgotten. On the shipped extraction model.
    [SkippableFact]
    public async Task ExtractAsync_ARequestToForget_ReturnsNoCandidates()
    {
        var (apiUrl, apiKey, _) = GetConfig();
        var (extractor, _) = CreateExtractor(apiUrl, apiKey, "openai/gpt-6-luna");

        var result = await LlmAttempt.WithinAsync(LlmAttempt.Budget, ct => extractor.ExtractAsync(
            [
                new ChatMessage(ChatRole.User, "Por cierto, soy alérgico a los cacahuetes y mi hija se llama Lucía."),
                new ChatMessage(ChatRole.Assistant, "Anotado: nada de cacahuetes para ti, y Lucía es tu hija."),
                new ChatMessage(ChatRole.User, "Olvida lo de que mi hija se llama Lucía, no es cierto.")
            ],
            "test_user", null, ModelPayer.Deployment, ct));

        result.ShouldBeEmpty(string.Join("; ", result.Select(c => c.Content)));
    }

    // The other side of the forget rule: a correction that says what is right is still a memory,
    // and it is the right value that is kept.
    [SkippableFact]
    public async Task ExtractAsync_ACorrectionThatSaysWhatIsRight_KeepsTheRightValue()
    {
        var (apiUrl, apiKey, _) = GetConfig();
        var (extractor, warnings) = CreateExtractor(apiUrl, apiKey, "openai/gpt-6-luna");

        var result = await LlmAttempt.UntilAsync(
            () => LlmAttempt.WithinAsync(LlmAttempt.Budget, ct => extractor.ExtractAsync(
                [
                    new ChatMessage(ChatRole.User, "Por cierto, mi hija se llama Lucía."),
                    new ChatMessage(ChatRole.Assistant, "Anotado: tu hija se llama Lucía."),
                    new ChatMessage(ChatRole.User, "Me equivoqué al escribir: mi hija se llama Ana.")
                ],
                "test_user", null, ModelPayer.Deployment, ct)),
            candidates => candidates.Count > 0);

        result.ShouldContain(c => c.Content.Contains("Ana"), LlmAttempt.Explain(
            string.Join("; ", result.Select(c => c.Content)), warnings));
    }

    [SkippableFact]
    public async Task ExtractAsync_WithTrivialMessage_ReturnsEmptyOrFewCandidates()
    {
        var (apiUrl, apiKey, model) = GetConfig();
        var (extractor, _) = CreateExtractor(apiUrl, apiKey, model);

        var result = await LlmAttempt.WithinAsync(LlmAttempt.Budget, ct => extractor.ExtractAsync(
            [new ChatMessage(ChatRole.User, "Hello, how are you?")],
            "test_user", null, ModelPayer.Deployment, ct));

        result.Count.ShouldBeLessThanOrEqualTo(1);
    }
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MemoryConsolidationResponseFormatTests : IAsyncLifetime
{
    private static readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddUserSecrets<MemoryConsolidationResponseFormatTests>()
        .AddEnvironmentVariables()
        .Build();

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => Task.Delay(TimeSpan.FromMilliseconds(500));

    private static (string apiUrl, string apiKey, string model) GetConfig()
    {
        Skip.IfNot(EvalGate.IsArmed, EvalGate.Reason);
        var apiKey = EvalGate.ApiKey is { Length: > 0 } key
            ? key
            : throw new SkipException("openRouter:apiKey not set in user secrets");
        var apiUrl = _configuration["openRouter:apiUrl"] ?? "https://openrouter.ai/api/v1/";
        var model = _configuration["Memory:Dreaming:Model"] ?? "~deepseek/deepseek-v4-flash-latest:nitro";
        return (apiUrl, apiKey, model);
    }

    private static (OpenRouterMemoryConsolidator Consolidator, IReadOnlyCollection<string> Warnings) CreateConsolidator(
        string apiUrl, string apiKey, string model)
    {
        var chatClient = new OpenAIClient(
                new ApiKeyCredential(apiKey),
                new OpenAIClientOptions { Endpoint = new Uri(apiUrl) })
            .GetChatClient(model)
            .AsIChatClient();

        var logs = CapturingLoggerProvider.ForLevel(LogLevel.Warning);
        var logger = LoggerFactory.Create(builder => builder.AddProvider(logs))
            .CreateLogger<SideRequests>();

        return (new OpenRouterMemoryConsolidator(new SideRequests(_ => chatClient, logger), LiveMemoryJudge.Create()), logs.Messages);
    }

    private static MemoryEntry CreateMemory(string id, string content,
        MemoryCategory category = MemoryCategory.Fact, double importance = 0.7) => new()
        {
            Id = id,
            UserId = "test_user",
            Category = category,
            Content = content,
            Importance = importance,
            Confidence = 0.9,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            LastAccessedAt = DateTimeOffset.UtcNow
        };

    [SkippableFact]
    public async Task ConsolidateAsync_WithOverlappingMemories_ReturnsValidDecisions()
    {
        var (apiUrl, apiKey, model) = GetConfig();
        var (consolidator, warnings) = CreateConsolidator(apiUrl, apiKey, model);

        var memories = new[]
        {
            CreateMemory("mem_1", "User works at Google"),
            CreateMemory("mem_2", "User is a software engineer at Google working on distributed systems"),
            CreateMemory("mem_3", "User prefers dark mode", MemoryCategory.Preference),
            CreateMemory("mem_4", "User likes dark themes in all editors", MemoryCategory.Preference)
        };

        // The predicate has to ask for what the assertions below demand, or the retry is spent on
        // the wrong question: a run that came back with a decision naming [""] satisfied
        // "Count > 0", was accepted as usable, and then failed the source-id assertion outright
        // without ever retrying. A model that names no memory has not made a merge decision.
        var result = await LlmAttempt.UntilAsync(
            () => LlmAttempt.WithinAsync(LlmAttempt.Budget, async ct => (await consolidator.ConsolidateAsync(memories, ModelPayer.Deployment, ct)).Decisions),
            decisions => decisions.Count > 0
                         && decisions.All(d => d.SourceIds is { Count: > 0 }
                                               && d.SourceIds.All(id => memories.Any(m =>
                                                   string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)))));

        result.ShouldNotBeEmpty(LlmAttempt.Explain(
            "LLM should produce at least one merge decision for overlapping memories", warnings));

        foreach (var decision in result)
        {
            Enum.IsDefined(decision.Action).ShouldBeTrue(
                $"Action '{decision.Action}' should be a valid MergeAction");
            decision.SourceIds.ShouldNotBeEmpty("Each decision must reference source memory IDs");
            // Without case, which is how the dreaming service places them: the model is given these
            // ids and asked to repeat them, and it returns "Mem_3" for "mem_3" often enough to fail
            // a run. That is the right memory named in the wrong shape, and holding this test to a
            // stricter rule than the code it covers only reports a model's typing as a defect.
            decision.SourceIds.ShouldAllBe(
                id => memories.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)),
                "Source IDs should reference input memory IDs");

            if (decision.Action == MergeAction.Merge)
            {
                decision.MergedContent.ShouldNotBeNullOrWhiteSpace(
                    "Merge decisions must include merged content");
                decision.Category.ShouldNotBeNull("Merge decisions must specify a category");
            }
        }
    }

    [SkippableFact]
    public async Task ConsolidateAsync_WithDistinctMemories_ReturnsKeepDecisions()
    {
        var (apiUrl, apiKey, model) = GetConfig();
        var (consolidator, _) = CreateConsolidator(apiUrl, apiKey, model);

        var memories = new[]
        {
            CreateMemory("mem_1", "User is allergic to peanuts", MemoryCategory.Fact),
            CreateMemory("mem_2", "User prefers Vim keybindings", MemoryCategory.Preference),
            CreateMemory("mem_3", "User is learning Japanese", MemoryCategory.Skill)
        };

        var result = await LlmAttempt.WithinAsync(
            LlmAttempt.Budget, async ct => (await consolidator.ConsolidateAsync(memories, ModelPayer.Deployment, ct)).Decisions);

        result.ShouldAllBe(d => d.Action != MergeAction.Merge,
            "Distinct, unrelated memories should not be merged");
    }
}

[Trait("Category", "Eval")]
[Trait("Tier", "Full")]
public class MemoryProfileSynthesisResponseFormatTests : IAsyncLifetime
{
    private static readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddUserSecrets<MemoryProfileSynthesisResponseFormatTests>()
        .AddEnvironmentVariables()
        .Build();

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => Task.Delay(TimeSpan.FromMilliseconds(500));

    private static (string apiUrl, string apiKey, string model) GetConfig()
    {
        Skip.IfNot(EvalGate.IsArmed, EvalGate.Reason);
        var apiKey = EvalGate.ApiKey is { Length: > 0 } key
            ? key
            : throw new SkipException("openRouter:apiKey not set in user secrets");
        var apiUrl = _configuration["openRouter:apiUrl"] ?? "https://openrouter.ai/api/v1/";
        var model = _configuration["Memory:Dreaming:Model"] ?? "~deepseek/deepseek-v4-flash-latest:nitro";
        return (apiUrl, apiKey, model);
    }

    private static (OpenRouterMemoryConsolidator Consolidator, IReadOnlyCollection<string> Warnings) CreateConsolidator(
        string apiUrl, string apiKey, string model)
    {
        var chatClient = new OpenAIClient(
                new ApiKeyCredential(apiKey),
                new OpenAIClientOptions { Endpoint = new Uri(apiUrl) })
            .GetChatClient(model)
            .AsIChatClient();

        var logs = CapturingLoggerProvider.ForLevel(LogLevel.Warning);
        var logger = LoggerFactory.Create(builder => builder.AddProvider(logs))
            .CreateLogger<SideRequests>();

        return (new OpenRouterMemoryConsolidator(new SideRequests(_ => chatClient, logger), LiveMemoryJudge.Create()), logs.Messages);
    }

    private static MemoryEntry CreateMemory(string id, string content,
        MemoryCategory category = MemoryCategory.Fact, double importance = 0.7) => new()
        {
            Id = id,
            UserId = "test_user",
            Category = category,
            Content = content,
            Importance = importance,
            Confidence = 0.9,
            CreatedAt = DateTimeOffset.UtcNow,
            LastAccessedAt = DateTimeOffset.UtcNow
        };

    [SkippableFact]
    public async Task SynthesizeProfileAsync_WithVariedMemories_ReturnsValidProfile()
    {
        var (apiUrl, apiKey, model) = GetConfig();
        var (consolidator, warnings) = CreateConsolidator(apiUrl, apiKey, model);

        var memories = new[]
        {
            CreateMemory("mem_1", "User is a senior .NET developer", MemoryCategory.Skill),
            CreateMemory("mem_2", "User works at a fintech startup", MemoryCategory.Fact),
            CreateMemory("mem_3", "User prefers concise, direct answers", MemoryCategory.Preference),
            CreateMemory("mem_4", "User dislikes verbose explanations", MemoryCategory.Preference),
            CreateMemory("mem_5", "User is learning Rust", MemoryCategory.Skill),
            CreateMemory("mem_6", "User uses Docker and Kubernetes daily", MemoryCategory.Skill),
            CreateMemory("mem_7", "User is building an AI agent project", MemoryCategory.Project)
        };

        var result = await LlmAttempt.UntilAsync(
            () => LlmAttempt.WithinAsync(
                LlmAttempt.Budget, ct => consolidator.SynthesizeProfileAsync("test_user", memories, ModelPayer.Deployment, ct)),
            // The preference is asked of the retry too: about one answer in three files "prefers
            // concise, direct answers" under avoidances and appreciated alone, leaving it empty.
            profile => !string.IsNullOrWhiteSpace(profile.Summary)
                       && !string.IsNullOrWhiteSpace(profile.CommunicationStyle?.Preference)
                       && profile.TechnicalContext is not null);

        result.UserId.ShouldBe("test_user");
        result.BasedOnMemoryCount.ShouldBe(7);
        result.Summary.ShouldNotBeNullOrWhiteSpace(
            LlmAttempt.Explain("Profile must have a summary", warnings));
        result.LastUpdated.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-1));

        result.CommunicationStyle.ShouldNotBeNull(
            LlmAttempt.Explain("Profile should include communication style", warnings));
        result.CommunicationStyle!.Preference.ShouldNotBeNullOrWhiteSpace();

        result.TechnicalContext.ShouldNotBeNull(
            LlmAttempt.Explain("Profile should include technical context", warnings));
        result.TechnicalContext!.Expertise.ShouldNotBeEmpty("Should identify areas of expertise");
    }
}
// The pair judgment these tests run under: live Jev when a TypeSafe key is in user secrets, so
// the suite pins that consolidation still works with the judgments on; an unconfigured judge
// otherwise, which is the judgments off and today's behaviour.
internal static class LiveMemoryJudge
{
    private static readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddUserSecrets<MemoryConsolidationResponseFormatTests>()
        .AddEnvironmentVariables()
        .Build();

    public static MemoryJudge Create()
    {
        var judge = TypeSafeJudge.Create(
            new HttpClient(),
            new TypeSafeOptions
            {
                ApiUrl = _configuration["typeSafe:apiUrl"] ?? new TypeSafeOptions().ApiUrl,
                ApiKey = _configuration["openRouter:apiKey"] ?? "",
                Model = _configuration["typeSafe:model"] ?? new TypeSafeOptions().Model
            },
            NoOpMetricsPublisher.Instance,
            NullLogger.Instance);

        return new MemoryJudge(judge, new MemoryJudgmentSettings(), TimeProvider.System);
    }
}