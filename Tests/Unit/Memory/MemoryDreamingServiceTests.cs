using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Infrastructure.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;

namespace Tests.Unit.Memory;

public class MemoryDreamingServiceTests
{
    private readonly Mock<IMemoryStore> _store = new();
    private readonly Mock<IMemoryConsolidator> _consolidator = new();
    private readonly Mock<IEmbeddingService> _embeddingService = new();
    private readonly Mock<IMetricsPublisher> _metricsPublisher = new();
    private readonly Mock<IHouseholdConfiguration> _households = new();
    private readonly Mock<IAgentDefinitionProvider> _agents = new();
    private readonly MemoryDreamingOptions _options = new();
    private readonly List<HouseholdMembers> _walk = [];
    private readonly Dictionary<string, HouseholdAgents> _householdAgents = [];
    private readonly MemoryDreamingService _service;
    private readonly IReadOnlyCollection<string> _warnings;

    private static readonly DateTimeOffset _now = new(2026, 3, 28, 3, 0, 0, TimeSpan.Zero);

    public MemoryDreamingServiceTests()
    {
        _store
            .Setup(s => s.StoreAsync(It.IsAny<MemoryEntry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MemoryEntry m, CancellationToken _) => m);

        _consolidator
            .Setup(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Consolidation.Empty);

        _consolidator
            .Setup(c => c.SynthesizeProfileAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PersonalityProfile
            {
                UserId = "user1",
                Summary = "Test profile",
                LastUpdated = _now
            });

        _store
            .Setup(s => s.SaveProfileAsync(It.IsAny<PersonalityProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PersonalityProfile p, CancellationToken _) => p);

        _metricsPublisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()));

        _households.Setup(h => h.PeopleAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _walk);
        _agents.Setup(a => a.ForHouseholdAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? household, CancellationToken _) => _householdAgents[household!]);

        var logs = CapturingLoggerProvider.ForLevel(LogLevel.Warning);
        _warnings = logs.Messages;

        _service = new MemoryDreamingService(
            _store.Object,
            _consolidator.Object,
            _embeddingService.Object,
            _metricsPublisher.Object,
            Mock.Of<ICronValidator>(),
            LoggerFactory.Create(builder => builder.AddProvider(logs)).CreateLogger<MemoryDreamingService>(),
            _options,
            _households.Object,
            _agents.Object);
    }

    [Fact]
    public async Task RunDreamingForUserAsync_ExecutesMergeThenDecayThenReflect()
    {
        var callOrder = new List<string>();

        var memories = new List<MemoryEntry>
        {
            MakeMemory("m1", "user1", MemoryCategory.Fact, 0.8, _now.AddDays(-5), _now.AddDays(-5))
        };

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(memories);

        _consolidator
            .Setup(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("consolidate"))
            .ReturnsAsync(Consolidation.Empty);

        _consolidator
            .Setup(c => c.SynthesizeProfileAsync("user1", It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("synthesize"))
            .ReturnsAsync(new PersonalityProfile
            {
                UserId = "user1",
                Summary = "Test",
                LastUpdated = _now
            });

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        callOrder.Count.ShouldBe(2);
        callOrder[0].ShouldBe("consolidate");
        callOrder[1].ShouldBe("synthesize");
    }

    [Fact]
    public async Task RunDreamingForUserAsync_DecaysOldUnaccesedMemories()
    {
        var oldFact = MakeMemory("old_fact", "user1", MemoryCategory.Fact, 0.8,
            _now.AddDays(-60), _now.AddDays(-60));
        var recentFact = MakeMemory("recent_fact", "user1", MemoryCategory.Fact, 0.8,
            _now.AddDays(-5), _now.AddDays(-5));
        var oldInstruction = MakeMemory("old_instr", "user1", MemoryCategory.Instruction, 0.8,
            _now.AddDays(-60), _now.AddDays(-60));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { oldFact, recentFact, oldInstruction });

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        // Old fact should be decayed: 0.8 * 0.9 = 0.72
        _store.Verify(s => s.UpdateImportanceAsync("user1", "old_fact", 0.72, It.IsAny<CancellationToken>()), Times.Once);

        // Recent fact should NOT be decayed
        _store.Verify(s => s.UpdateImportanceAsync("user1", "recent_fact", It.IsAny<double>(), It.IsAny<CancellationToken>()), Times.Never);

        // Old instruction should NOT be decayed (exempt category)
        _store.Verify(s => s.UpdateImportanceAsync("user1", "old_instr", It.IsAny<double>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunDreamingForUserAsync_DecayRespectsFloor()
    {
        // importance 0.05 * 0.9 = 0.045 < floor 0.1 → NOT decayed
        var lowImportance = MakeMemory("low", "user1", MemoryCategory.Fact, 0.05,
            _now.AddDays(-60), _now.AddDays(-60));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { lowImportance });

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.UpdateImportanceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<double>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunDreamingForUserAsync_AppliesMergeDecisions()
    {
        var m1 = MakeMemory("m1", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var m2 = MakeMemory("m2", "user1", MemoryCategory.Fact, 0.8, _now.AddDays(-5), _now.AddDays(-5));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { m1, m2 });

        var mergeDecision = new MergeDecision(
            SourceIds: ["m1", "m2"],
            Action: MergeAction.Merge,
            MergedContent: "Combined fact about user",
            Category: MemoryCategory.Fact,
            Importance: 0.85,
            Tags: ["merged"]);

        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Unvetted(mergeDecision))
            .ReturnsAsync(Consolidation.Empty);

        var embedding = new float[] { 0.1f, 0.2f };
        _embeddingService
            .Setup(e => e.GenerateEmbeddingAsync("Combined fact about user", It.IsAny<CancellationToken>()))
            .ReturnsAsync(embedding);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.StoreAsync(
            It.Is<MemoryEntry>(m =>
                m.Content == "Combined fact about user" &&
                m.Category == MemoryCategory.Fact &&
                m.Importance == 0.85),
            It.IsAny<CancellationToken>()), Times.Once);

        _store.Verify(s => s.DeleteAsync("user1", "m1", It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.DeleteAsync("user1", "m2", It.IsAny<CancellationToken>()), Times.Once);
    }

    // The ids in a decision came back through a language model, which was given them and asked to
    // repeat them. It mostly does, and sometimes returns "Mem_3" for "mem_3" — the right memory,
    // typed differently. Matched exactly, both source ids miss, the decision falls under the
    // two-source guard and is dropped without a word: the pass reports fewer merges than the model
    // decided and nothing says why. Ids are mem_{Guid:N}, so two of them cannot differ by case
    // alone and there is nothing to lose by ignoring it.
    [Fact]
    public async Task RunDreamingForUserAsync_MergeSourceIdsInAnotherCase_StillMergesThem()
    {
        var m1 = MakeMemory("mem_1", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var m2 = MakeMemory("mem_2", "user1", MemoryCategory.Fact, 0.8, _now.AddDays(-5), _now.AddDays(-5));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { m1, m2 });

        var mergeDecision = new MergeDecision(
            SourceIds: ["Mem_1", "MEM_2"],
            Action: MergeAction.Merge,
            MergedContent: "Combined fact about user",
            Category: MemoryCategory.Fact,
            Importance: 0.85,
            Tags: ["merged"]);

        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Unvetted(mergeDecision))
            .ReturnsAsync(Consolidation.Empty);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.StoreAsync(
            It.Is<MemoryEntry>(m => m.Content == "Combined fact about user"),
            It.IsAny<CancellationToken>()), Times.Once);

        // The stored id, not the one the model typed: the store is asked to delete by key, and a
        // key it does not hold deletes nothing while the merged memory it duplicates lives on.
        _store.Verify(s => s.DeleteAsync("user1", "mem_1", It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.DeleteAsync("user1", "mem_2", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunDreamingForUserAsync_SupersededSourceIdInAnotherCase_DeletesTheStoredOne()
    {
        var oldMemory = MakeMemory("mem_old", "user1", MemoryCategory.Fact, 0.5, _now.AddDays(-30), _now.AddDays(-30));
        var newMemory = MakeMemory("mem_new", "user1", MemoryCategory.Fact, 0.9, _now.AddDays(-1), _now.AddDays(-1));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { oldMemory, newMemory });

        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Unvetted(new MergeDecision(SourceIds: ["Mem_Old", "Mem_New"], Action: MergeAction.SupersedeOlder)))
            .ReturnsAsync(Consolidation.Empty);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.DeleteAsync("user1", "mem_old", It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.DeleteAsync("user1", "mem_new", It.IsAny<CancellationToken>()), Times.Never);
    }

    // A source id that names no memory at all is still dropped: the guard exists because a model
    // can invent one, and ignoring case is not the same as accepting anything. Dropping it without a
    // word is what made the same thing happen to the wrongly-cased ids for as long as it did, so the
    // pass says which id it could not place.
    [Fact]
    public async Task RunDreamingForUserAsync_MergeSourceIdThatNamesNoMemory_IsStillDropped()
    {
        var m1 = MakeMemory("mem_1", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { m1 });

        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Unvetted(new MergeDecision(
                SourceIds: ["mem_1", "mem_invented"],
                Action: MergeAction.Merge,
                MergedContent: "Combined fact about user",
                Category: MemoryCategory.Fact,
                Importance: 0.85,
                Tags: [])))
            .ReturnsAsync(Consolidation.Empty);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.StoreAsync(It.IsAny<MemoryEntry>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.DeleteAsync("user1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _warnings.ShouldContain(message => message.Contains("mem_invented", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunDreamingForUserAsync_LoopsMergePassUntilConsolidatorReturnsEmpty()
    {
        var m1 = MakeMemory("m1", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var m2 = MakeMemory("m2", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var m3 = MakeMemory("m3", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));

        // After first merge, m1+m2 are deleted and a new memory appears.
        // Second consolidation pass has the chance to merge the survivor with m3.
        var afterFirstMerge = new List<MemoryEntry>
        {
            m3,
            MakeMemory("merged1", "user1", MemoryCategory.Fact, 0.85, _now, _now)
        };
        var afterSecondMerge = new List<MemoryEntry>
        {
            MakeMemory("merged2", "user1", MemoryCategory.Fact, 0.9, _now, _now)
        };

        _store
            .SetupSequence(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { m1, m2, m3 })
            .ReturnsAsync(afterFirstMerge)
            .ReturnsAsync(afterSecondMerge)
            .ReturnsAsync(afterSecondMerge);

        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Unvetted(new MergeDecision(["m1", "m2"], MergeAction.Merge, "merged", MemoryCategory.Fact, 0.85, [])))
            .ReturnsAsync(Unvetted(new MergeDecision(["merged1", "m3"], MergeAction.Merge, "merged again", MemoryCategory.Fact, 0.9, [])))
            .ReturnsAsync(Consolidation.Empty);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _consolidator.Verify(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        _store.Verify(s => s.StoreAsync(It.Is<MemoryEntry>(m => m.Content == "merged"), It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.StoreAsync(It.Is<MemoryEntry>(m => m.Content == "merged again"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunDreamingForUserAsync_MergeLoopIsBoundedByMaxPasses()
    {
        var memories = new List<MemoryEntry>
        {
            MakeMemory("a", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10)),
            MakeMemory("b", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10))
        };

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(memories);

        // Consolidator never returns empty — only the bound should stop the loop.
        // Use fresh (valid) source IDs on every pass by referencing the ones the store returns.
        _consolidator
            .Setup(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<MemoryEntry> list, ModelPayer _, CancellationToken _) =>
                list.Count >= 2
                    ? Unvetted(new MergeDecision([list[0].Id, list[1].Id], MergeAction.Merge, "x", MemoryCategory.Fact, 0.8, []))
                    : Consolidation.Empty);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _consolidator.Verify(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()),
            Times.AtMost(_options.MaxMergePasses));
    }

    [Fact]
    public async Task RunDreamingForUserAsync_PublishesDreamingMetric()
    {
        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry>
            {
                MakeMemory("m1", "user1", MemoryCategory.Fact, 0.8, _now.AddDays(-5), _now.AddDays(-5))
            });

        MetricEvent? published = null;
        _metricsPublisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(evt => published = evt);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        published.ShouldNotBeNull();
        published.ShouldBeOfType<MemoryDreamingEvent>();
        var dreamingEvent = (MemoryDreamingEvent)published;
        dreamingEvent.UserId.ShouldBe("user1");
        dreamingEvent.ProfileRegenerated.ShouldBeTrue();
        dreamingEvent.ProfileRemoved.ShouldBeFalse();
    }

    [Fact]
    public async Task RunDreamingForUserAsync_NoMemories_RemovesProfileInsteadOfSynthesizing()
    {
        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry>());
        _store
            .Setup(s => s.DeleteProfileAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        MetricEvent? published = null;
        _metricsPublisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(evt => published = evt);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.DeleteProfileAsync("user1", It.IsAny<CancellationToken>()), Times.Once);
        _consolidator.Verify(
            c => c.SynthesizeProfileAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _store.Verify(s => s.SaveProfileAsync(It.IsAny<PersonalityProfile>(), It.IsAny<CancellationToken>()), Times.Never);
        var dreamingEvent = published.ShouldBeOfType<MemoryDreamingEvent>();
        dreamingEvent.UserId.ShouldBe("user1");
        dreamingEvent.ProfileRemoved.ShouldBeTrue();
        dreamingEvent.ProfileRegenerated.ShouldBeFalse();
    }

    // The night's steps are worth something each: a merge that could not be asked for is no reason to leave
    // what a person never comes back to as important as it was, nor their profile a night behind.
    [Fact]
    public async Task RunDreamingForUserAsync_AMergeThatFails_StillDecaysAndProfiles_AndIsTold()
    {
        var published = Publishing();
        _store.Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeMemory("old", "user1", MemoryCategory.Fact, 0.8, _now.AddDays(-60), _now.AddDays(-60))]);
        _consolidator
            .Setup(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Consolidation.Empty with { Failures = [new HttpRequestException("lost")] });

        await _service.RunDreamingForUserAsync("user1", _now, new ModelPayer(Casa, null), CancellationToken.None);

        _store.Verify(s => s.UpdateImportanceAsync("user1", "old", 0.72, It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.SaveProfileAsync(It.IsAny<PersonalityProfile>(), It.IsAny<CancellationToken>()), Times.Once);
        var told = published.OfType<ErrorEvent>().ShouldHaveSingleItem();
        (told.Service, told.TenantId).ShouldBe(("memory", Casa));
        told.Message.ShouldContain("lost");
        published.OfType<MemoryDreamingEvent>().ShouldHaveSingleItem().DecayedCount.ShouldBe(1);
    }

    // The merge was decided and could not be written: what embeds its text was away.
    [Fact]
    public async Task RunDreamingForUserAsync_AMergeThatCannotBeWritten_StillProfiles_AndIsTold()
    {
        var published = Publishing();
        _store.Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                MakeMemory("mem_1", "user1", MemoryCategory.Fact, 0.8, _now, _now),
                MakeMemory("mem_2", "user1", MemoryCategory.Fact, 0.8, _now, _now)
            ]);
        _consolidator
            .Setup(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Consolidation(
                [new MergeDecision(["mem_1", "mem_2"], MergeAction.Merge, "Merged")], [new HashSet<string> { "mem_1", "mem_2" }]));
        _embeddingService.Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("lost"));

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.DeleteAsync("user1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.SaveProfileAsync(It.IsAny<PersonalityProfile>(), It.IsAny<CancellationToken>()), Times.Once);
        published.OfType<ErrorEvent>().ShouldHaveSingleItem().Message.ShouldContain("lost");
    }

    [Fact]
    public async Task RunDreamingForUserAsync_AProfileThatCouldNotBeWritten_LeavesTheOldOne_AndIsTold()
    {
        var published = Publishing();
        _store.Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeMemory("m1", "user1", MemoryCategory.Fact, 0.8, _now, _now)]);
        _consolidator
            .Setup(c => c.SynthesizeProfileAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("lost"));

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.SaveProfileAsync(It.IsAny<PersonalityProfile>(), It.IsAny<CancellationToken>()), Times.Never);
        published.OfType<ErrorEvent>().ShouldHaveSingleItem().Message.ShouldContain("lost");
        published.OfType<MemoryDreamingEvent>().ShouldHaveSingleItem().ProfileRegenerated.ShouldBeFalse();
    }

    // A night that did not happen was a line in a log nobody reads: one person's, one household's, everybody's.
    [Theory]
    [InlineData("person")]
    [InlineData("household")]
    [InlineData("everybody")]
    public async Task RunDreamingAsync_ANightThatDidNotHappen_IsTold_AndThrowsNothing(string whose)
    {
        var published = Publishing();
        _store.Setup(s => s.GetAllUserIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(["fran", "luis"]);
        foreach (var person in new[] { "fran", "luis" })
        {
            _store.Setup(s => s.GetByUserIdAsync(person, It.IsAny<CancellationToken>()))
                .ReturnsAsync([MakeMemory($"mem_{person}", person, MemoryCategory.Fact, 0.9, _now, _now)]);
        }

        InHousehold(Home, isHome: true, key: null, "fran");
        InHousehold(Casa, isHome: false, key: "casa-key", "luis");
        switch (whose)
        {
            case "person":
                _store.Setup(s => s.GetByUserIdAsync("fran", It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("redis"));
                break;
            case "household":
                _agents.Setup(a => a.ForHouseholdAsync(Home, It.IsAny<CancellationToken>())).ThrowsAsync(AccountsAway.Failure());
                break;
            default:
                _store.Setup(s => s.GetAllUserIdsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("redis"));
                break;
        }

        await _service.RunDreamingAsync(_now, CancellationToken.None);

        published.OfType<ErrorEvent>().ShouldHaveSingleItem().Service.ShouldBe("memory");
        published.OfType<MemoryDreamingEvent>().Select(e => e.UserId).ShouldBe(whose == "everybody" ? [] : ["luis"]);
    }

    private List<MetricEvent> Publishing()
    {
        var published = new List<MetricEvent>();
        _metricsPublisher.Setup(p => p.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(published.Add);
        return published;
    }

    // Memory is keyed by account, and one person's memories from every channel sit under one id:
    // a run dreams for each account the store names, each over its own memories.
    [Fact]
    public async Task ExecuteAsync_EveryAccountTheStoreNames_IsDreamedForOverItsOwnMemories()
    {
        var cron = new Mock<ICronValidator>();
        cron.SetupSequence(c => c.GetNextOccurrence(It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<TimeZoneInfo>()))
            .Returns(DateTime.UtcNow.AddMilliseconds(-1))
            .Returns((DateTime?)null);

        var fran = Guid.NewGuid().ToString("N");
        var ana = Guid.NewGuid().ToString("N");
        var franMemory = MakeMemory("mem_fran", fran, MemoryCategory.Preference, 0.8, _now, _now);
        var anaMemory = MakeMemory("mem_ana", ana, MemoryCategory.Fact, 0.9, _now, _now);
        _store
            .Setup(s => s.GetAllUserIdsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { fran, ana });
        _store
            .Setup(s => s.GetByUserIdAsync(fran, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { franMemory });
        _store
            .Setup(s => s.GetByUserIdAsync(ana, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { anaMemory });
        InHousehold(Home, isHome: true, key: null, fran, ana);

        var service = new MemoryDreamingService(
            _store.Object,
            _consolidator.Object,
            _embeddingService.Object,
            _metricsPublisher.Object,
            cron.Object,
            NullLogger<MemoryDreamingService>.Instance,
            _options,
            _households.Object,
            _agents.Object);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;

        _consolidator.Verify(c => c.SynthesizeProfileAsync(
            fran, It.Is<IReadOnlyList<MemoryEntry>>(m => m.Single().Id == "mem_fran"), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()), Times.Once);
        _consolidator.Verify(c => c.SynthesizeProfileAsync(
            ana, It.Is<IReadOnlyList<MemoryEntry>>(m => m.Single().Id == "mem_ana"), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // A night's dreaming walks every household and its people: each person is dreamt for on their
    // household's key — the home's own when it saved one, which takes priority over the deployment's —
    // and counted under it; a household of its own
    // that set no key is asked nothing, and a person the store names who is in no household is left alone.
    [Fact]
    public async Task RunDreamingAsync_EachHouseholdsPeople_AreDreamtForOnItsKeyAndCountedUnderIt()
    {
        var published = new List<MetricEvent>();
        _metricsPublisher.Setup(p => p.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(published.Add);
        string[] people = ["fran", "luis", "eva", "stranger"];
        foreach (var person in people)
        {
            _store.Setup(s => s.GetByUserIdAsync(person, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<MemoryEntry> { MakeMemory($"mem_{person}", person, MemoryCategory.Fact, 0.9, _now, _now) });
        }

        _store.Setup(s => s.GetAllUserIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(people);
        InHousehold(Home, isHome: true, key: "homes-own-key", "fran", "nobody-with-memories");
        InHousehold(Casa, isHome: false, key: "casa-key", "luis");
        InHousehold(Keyless, isHome: false, key: null, "eva");

        await _service.RunDreamingAsync(_now, CancellationToken.None);

        _consolidator.Verify(c => c.SynthesizeProfileAsync(
            "fran", It.IsAny<IReadOnlyList<MemoryEntry>>(), new ModelPayer(Home, new ModelKey("homes-own-key")), It.IsAny<CancellationToken>()),
            Times.Once);
        _consolidator.Verify(c => c.SynthesizeProfileAsync(
            "luis", It.IsAny<IReadOnlyList<MemoryEntry>>(), new ModelPayer(Casa, new ModelKey("casa-key")), It.IsAny<CancellationToken>()),
            Times.Once);
        _consolidator.Verify(c => c.ConsolidateAsync(
            It.IsAny<IReadOnlyList<MemoryEntry>>(), new ModelPayer(Casa, new ModelKey("casa-key")), It.IsAny<CancellationToken>()), Times.Once);
        foreach (var unpaid in new[] { "eva", "stranger" })
        {
            _consolidator.Verify(c => c.SynthesizeProfileAsync(
                unpaid, It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()), Times.Never);
            _store.Verify(s => s.GetByUserIdAsync(unpaid, It.IsAny<CancellationToken>()), Times.Never);
        }
        published.OfType<MemoryDreamingEvent>().Select(e => (e.UserId, e.TenantId))
            .ShouldBe([("fran", Home), ("luis", Casa)], ignoreOrder: true);
    }

    // A suspended household runs nothing, dreaming included, and nothing acts for a member an owner
    // disabled: the walk reads both off the view of the household it reads for the key, the one its
    // turns are refused by. Their memories are left as they are, for when they are back.
    [Fact]
    public async Task RunDreamingAsync_ASuspendedHouseholdAndADisabledMember_AreNotDreamtFor()
    {
        string[] people = ["fran", "laura", "luis"];
        foreach (var person in people)
        {
            _store.Setup(s => s.GetByUserIdAsync(person, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<MemoryEntry> { MakeMemory($"mem_{person}", person, MemoryCategory.Fact, 0.9, _now, _now) });
        }

        _store.Setup(s => s.GetAllUserIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(people);
        InHousehold(Home, isHome: true, key: null, "fran", "laura");
        Disable(Home, "laura");
        InHousehold(Casa, isHome: false, key: "casa-key", "luis");
        Suspend(Casa);

        await _service.RunDreamingAsync(_now, CancellationToken.None);

        _consolidator.Verify(c => c.SynthesizeProfileAsync(
            "fran", It.IsAny<IReadOnlyList<MemoryEntry>>(), new ModelPayer(Home, null), It.IsAny<CancellationToken>()),
            Times.Once);
        foreach (var left in new[] { "laura", "luis" })
        {
            _consolidator.Verify(c => c.SynthesizeProfileAsync(
                left, It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()), Times.Never);
            _store.Verify(s => s.GetByUserIdAsync(left, It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    // Nobody can be paid for without knowing their household: an accounts service away at the night's
    // tick skips the night and says so, and never takes the agent down with it.
    [Fact]
    public async Task RunDreamingAsync_WhenTheHouseholdsCannotBeRead_SkipsTheNightAndThrowsNothing()
    {
        var published = new List<MetricEvent>();
        _metricsPublisher.Setup(p => p.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(published.Add);
        _store.Setup(s => s.GetAllUserIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(["fran"]);
        _households.Setup(h => h.PeopleAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(AccountsAway.Failure());

        await _service.RunDreamingAsync(_now, CancellationToken.None);

        _consolidator.Verify(c => c.ConsolidateAsync(
            It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()), Times.Never);
        published.OfType<ErrorEvent>().ShouldHaveSingleItem().Service.ShouldBe("memory");
    }

    // A merge embeds its text on the shared Lemonade, which is counted as the household's use.
    [Fact]
    public async Task RunDreamingForUserAsync_AMerge_CountsItsEmbeddingUnderTheHousehold()
    {
        var published = new List<MetricEvent>();
        _metricsPublisher.Setup(p => p.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(published.Add);
        var memories = new List<MemoryEntry>
        {
            MakeMemory("mem_1", "fran", MemoryCategory.Fact, 0.8, _now, _now),
            MakeMemory("mem_2", "fran", MemoryCategory.Fact, 0.8, _now, _now)
        };
        _store.Setup(s => s.GetByUserIdAsync("fran", It.IsAny<CancellationToken>())).ReturnsAsync(memories);
        _consolidator
            .Setup(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Consolidation(
                [new MergeDecision(["mem_1", "mem_2"], MergeAction.Merge, "Merged")],
                [new HashSet<string> { "mem_1", "mem_2" }]));
        _embeddingService.Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([0.1f]);

        await _service.RunDreamingForUserAsync("fran", _now, new ModelPayer(Casa, new ModelKey("casa-key")), CancellationToken.None);

        published.OfType<LemonadeUsageEvent>().ShouldNotBeEmpty();
        published.OfType<LemonadeUsageEvent>().ShouldAllBe(e => e.TenantId == Casa);
    }

    [Fact]
    public async Task ExecuteAsync_UserHoldingOnlyAProfile_IsVisitedByTheRunAndCleared()
    {
        // The enumeration was the defect: a profile-only user never appeared in the
        // run's user list. Drives the real run loop, not RunDreamingForUserAsync.
        var cron = new Mock<ICronValidator>();
        cron.SetupSequence(c => c.GetNextOccurrence(It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<TimeZoneInfo>()))
            .Returns(DateTime.UtcNow.AddMilliseconds(-1))
            .Returns((DateTime?)null);

        _store
            .Setup(s => s.GetAllUserIdsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { "orphan" });
        _store
            .Setup(s => s.GetByUserIdAsync("orphan", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry>());
        _store
            .Setup(s => s.DeleteProfileAsync("orphan", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        InHousehold(Home, isHome: true, key: null, "orphan");

        var service = new MemoryDreamingService(
            _store.Object,
            _consolidator.Object,
            _embeddingService.Object,
            _metricsPublisher.Object,
            cron.Object,
            NullLogger<MemoryDreamingService>.Instance,
            _options,
            _households.Object,
            _agents.Object);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;

        _store.Verify(s => s.DeleteProfileAsync("orphan", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunDreamingForUserAsync_SomeMemoriesRemain_KeepsProfile()
    {
        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry>
            {
                MakeMemory("survivor", "user1", MemoryCategory.Fact, 0.8, _now.AddDays(-5), _now.AddDays(-5))
            });

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.DeleteProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.SaveProfileAsync(It.IsAny<PersonalityProfile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // Today's behaviour: the pair judgment did not answer, so whatever the merge model decided
    // over the cluster is permitted. The one group is every id the decisions name.
    private static Consolidation Unvetted(params MergeDecision[] decisions) =>
        new(decisions, [decisions.SelectMany(d => d.SourceIds).Select(id => id.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal)]);

    // The pair judgment answered: only these groups may be merged.
    private static Consolidation Vetted(IReadOnlyList<MergeDecision> decisions, params string[][] groups) =>
        new(decisions, groups.Select(g => (IReadOnlySet<string>)g.ToHashSet(StringComparer.Ordinal)).ToList());

    [Fact]
    public async Task RunDreamingForUserAsync_ADecisionSpanningTwoUnlinkedGroups_IsRefusedAndBothSurvive()
    {
        var madrid = MakeMemory("mem_madrid", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var sister = MakeMemory("mem_sister", "user1", MemoryCategory.Relationship, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var brother = MakeMemory("mem_brother", "user1", MemoryCategory.Relationship, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var valencia = MakeMemory("mem_valencia", "user1", MemoryCategory.Fact, 0.9, _now.AddDays(-1), _now.AddDays(-1));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { madrid, sister, brother, valencia });

        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Vetted(
                [new MergeDecision(["mem_sister", "mem_valencia"], MergeAction.Merge, "Her sister lives in Valencia", MemoryCategory.Relationship, 0.8, [])],
                ["mem_madrid", "mem_valencia"], ["mem_sister", "mem_brother"]))
            .ReturnsAsync(Consolidation.Empty);

        MetricEvent? published = null;
        _metricsPublisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(evt => published = evt);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.StoreAsync(It.IsAny<MemoryEntry>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.DeleteAsync("user1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _warnings.ShouldContain(m => m.Contains("mem_sister") && m.Contains("mem_valencia"));
        var evt = published.ShouldBeOfType<MemoryDreamingEvent>();
        evt.MergedCount.ShouldBe(0);
        evt.RefusedMerges.ShouldHaveSingleItem().ShouldBe(["mem_sister", "mem_valencia"]);
    }

    [Fact]
    public async Task RunDreamingForUserAsync_ASupersedeOverALinkedPair_IsApplied()
    {
        var madrid = MakeMemory("mem_madrid", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var valencia = MakeMemory("mem_valencia", "user1", MemoryCategory.Fact, 0.9, _now.AddDays(-1), _now.AddDays(-1));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { madrid, valencia });

        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Vetted(
                [new MergeDecision(["mem_madrid", "mem_valencia"], MergeAction.SupersedeOlder)],
                ["mem_madrid", "mem_valencia"]))
            .ReturnsAsync(Consolidation.Empty);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.DeleteAsync("user1", "mem_madrid", It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.DeleteAsync("user1", "mem_valencia", It.IsAny<CancellationToken>()), Times.Never);
    }

    // Which of the two is the older is in the store, and the model that was told to name it first may not have.
    [Fact]
    public async Task RunDreamingForUserAsync_ASupersedeNamedNewestFirst_StillDropsTheOlder()
    {
        var madrid = MakeMemory("mem_madrid", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-1));
        var valencia = MakeMemory("mem_valencia", "user1", MemoryCategory.Fact, 0.9, _now.AddDays(-1), _now.AddDays(-1));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { madrid, valencia });

        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Unvetted(new MergeDecision(["mem_valencia", "mem_madrid"], MergeAction.SupersedeOlder)))
            .ReturnsAsync(Consolidation.Empty);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.DeleteAsync("user1", "mem_madrid", It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.DeleteAsync("user1", "mem_valencia", It.IsAny<CancellationToken>()), Times.Never);
    }

    // Dated the night it was merged, an old fact would win over the correction learned since.
    [Fact]
    public async Task RunDreamingForUserAsync_AMerge_IsAsOldAsTheNewestOfWhatItMerged()
    {
        var m1 = MakeMemory("mem_1", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var m2 = MakeMemory("mem_2", "user1", MemoryCategory.Fact, 0.8, _now.AddDays(-5), _now.AddDays(-5));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { m1, m2 });

        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Unvetted(new MergeDecision(["mem_2", "mem_1"], MergeAction.Merge, "Lives in Madrid", MemoryCategory.Fact, 0.8, [])))
            .ReturnsAsync(Consolidation.Empty);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.StoreAsync(
            It.Is<MemoryEntry>(m => m.CreatedAt == m2.CreatedAt), It.IsAny<CancellationToken>()), Times.Once);
    }

    // A model's blank answer cannot erase what it was given, whether or not the pair judgment
    // vouched for the pair.
    [Theory]
    [InlineData(true, "   ")]
    [InlineData(true, null)]
    [InlineData(false, "")]
    public async Task RunDreamingForUserAsync_AMergeWithNoText_DeletesNothing(bool vetted, string? mergedContent)
    {
        var m1 = MakeMemory("mem_1", "user1", MemoryCategory.Fact, 0.7, _now.AddDays(-10), _now.AddDays(-10));
        var m2 = MakeMemory("mem_2", "user1", MemoryCategory.Fact, 0.8, _now.AddDays(-5), _now.AddDays(-5));

        _store
            .Setup(s => s.GetByUserIdAsync("user1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MemoryEntry> { m1, m2 });

        var blank = new MergeDecision(["mem_1", "mem_2"], MergeAction.Merge, mergedContent, MemoryCategory.Fact, 0.8, []);
        _consolidator
            .SetupSequence(c => c.ConsolidateAsync(It.IsAny<IReadOnlyList<MemoryEntry>>(), It.IsAny<ModelPayer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(vetted ? Vetted([blank], ["mem_1", "mem_2"]) : Unvetted(blank))
            .ReturnsAsync(Consolidation.Empty);

        MetricEvent? published = null;
        _metricsPublisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(evt => published = evt);

        await _service.RunDreamingForUserAsync("user1", _now, ModelPayer.Deployment, CancellationToken.None);

        _store.Verify(s => s.StoreAsync(It.IsAny<MemoryEntry>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.DeleteAsync("user1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        published.ShouldBeOfType<MemoryDreamingEvent>().RefusedMerges.ShouldHaveSingleItem().ShouldBe(["mem_1", "mem_2"]);
    }

    private static MemoryEntry MakeMemory(
        string id, string userId, MemoryCategory category, double importance,
        DateTimeOffset createdAt, DateTimeOffset lastAccessedAt) =>
        new()
        {
            Id = id,
            UserId = userId,
            Category = category,
            Content = $"Memory {id}",
            Importance = importance,
            Confidence = 0.9,
            CreatedAt = createdAt,
            LastAccessedAt = lastAccessedAt
        };

    private const string Home = "fedcba9876543210fedcba9876543210";
    private const string Casa = "0123456789abcdef0123456789abcdef";
    private const string Keyless = "00112233445566778899aabbccddeeff";

    // A household of the walk, with its people, read by the agent as the accounts service answers it.
    private void InHousehold(string household, bool isHome, string? key, params string[] people)
    {
        _walk.Add(new HouseholdMembers(household, people));
        _householdAgents[household] = new HouseholdAgents
        {
            HouseholdId = household,
            Agents = [],
            Configuration = new AgentHouseholdConfig(
                household, isHome, new HouseholdSettings { Name = household, TimeZone = "UTC" }, new AgentsSection(),
                new FeaturesSection(), new SpacesSection(), key)
        };
    }

    private void Suspend(string household) => Reconfigure(household, c => c with { Suspended = true });

    private void Disable(string household, string person) =>
        Reconfigure(household, c => c with { DisabledPeople = [.. c.DisabledPeople ?? [], person] });

    private void Reconfigure(string household, Func<AgentHouseholdConfig, AgentHouseholdConfig> change) =>
        _householdAgents[household] = _householdAgents[household] with
        {
            Configuration = change(_householdAgents[household].Configuration!)
        };
}