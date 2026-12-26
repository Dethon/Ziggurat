using Domain.DTOs;
using Infrastructure.Memory;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Memory;

public class RedisMemoryStoreTests(MemorySearchFixture redisFixture) : IClassFixture<MemorySearchFixture>
{
    private const int EmbeddingDimension = MemorySearchFixture.VectorWidth;

    private RedisStackMemoryStore CreateStore()
    {
        return new RedisStackMemoryStore(redisFixture.Connection, TestEmbeddingOptions.At(EmbeddingDimension));
    }

    private static float[] CreateTestEmbedding(float primaryValue = 1.0f, int primaryIndex = 0)
    {
        var embedding = new float[EmbeddingDimension];
        embedding[primaryIndex % EmbeddingDimension] = primaryValue;
        // Add some variation to avoid degenerate vectors
        embedding[(primaryIndex + 100) % EmbeddingDimension] = 0.1f;
        return embedding;
    }

    private static MemoryEntry CreateMemory(
        string userId,
        string content,
        double importance = 0.5,
        float[]? embedding = null)
    {
        return new MemoryEntry
        {
            Id = $"mem_{Guid.NewGuid():N}",
            UserId = userId,
            Category = MemoryCategory.Fact,
            Content = content,
            Importance = importance,
            Confidence = 0.7,
            Embedding = embedding,
            Tags = [],
            CreatedAt = DateTimeOffset.UtcNow,
            LastAccessedAt = DateTimeOffset.UtcNow
        };
    }

    [Fact]
    public async Task StoreAsync_AndGetById_ReturnsStoredMemory()
    {
        // Arrange
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";
        var memory = CreateMemory(userId, "User prefers TypeScript");

        // Act
        await store.StoreAsync(memory);
        var retrieved = await store.GetByIdAsync(userId, memory.Id);

        // Assert
        retrieved.ShouldNotBeNull();
        retrieved.Id.ShouldBe(memory.Id);
        retrieved.Content.ShouldBe("User prefers TypeScript");
        retrieved.UserId.ShouldBe(userId);
    }

    [Fact]
    public async Task GetByUserIdAsync_DifferentUsers_AreIsolated()
    {
        // Arrange
        var store = CreateStore();
        var userId1 = $"user_{Guid.NewGuid():N}";
        var userId2 = $"user_{Guid.NewGuid():N}";

        await store.StoreAsync(CreateMemory(userId1, "User 1 memory"));
        await store.StoreAsync(CreateMemory(userId2, "User 2 memory"));

        // Act
        var user1Memories = await store.GetByUserIdAsync(userId1);
        var user2Memories = await store.GetByUserIdAsync(userId2);

        // Assert
        user1Memories.Count.ShouldBe(1);
        user1Memories[0].Content.ShouldBe("User 1 memory");
        user2Memories.Count.ShouldBe(1);
        user2Memories[0].Content.ShouldBe("User 2 memory");
    }

    [Fact]
    public async Task DeleteAsync_RemovesMemory()
    {
        // Arrange
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";
        var memory = CreateMemory(userId, "To be deleted");
        await store.StoreAsync(memory);

        // Act
        var deleted = await store.DeleteAsync(userId, memory.Id);
        var retrieved = await store.GetByIdAsync(userId, memory.Id);

        // Assert
        deleted.ShouldBeTrue();
        retrieved.ShouldBeNull();
    }

    [Fact]
    public async Task UpdateAccessAsync_UpdatesTimestampAndCount()
    {
        // Arrange
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";
        // Last read an hour ago: the update reads the wall clock, which this machine's VM has been seen
        // to step back by a second between two readings ten milliseconds apart (pass 18's suite).
        var memory = CreateMemory(userId, "Accessed memory") with { LastAccessedAt = DateTimeOffset.UtcNow.AddHours(-1) };
        await store.StoreAsync(memory);
        var originalAccessTime = memory.LastAccessedAt;

        // Act
        var updated = await store.UpdateAccessAsync(userId, memory.Id);
        var retrieved = await store.GetByIdAsync(userId, memory.Id);

        // Assert
        updated.ShouldBeTrue();
        retrieved.ShouldNotBeNull();
        retrieved.AccessCount.ShouldBe(1);
        retrieved.LastAccessedAt.ShouldBeGreaterThan(originalAccessTime);
    }

    // Recall stamps what it read while the person, or the night's dreaming, forgets it. The window is a round trip
    // wide, so it is tried many times, each on a memory of its own.
    [Fact]
    public async Task AMemoryForgottenWhileItIsUpdated_StaysForgotten()
    {
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";
        var memories = Enumerable.Range(0, 200).Select(i => CreateMemory(userId, $"Memory {i}")).ToList();
        await Task.WhenAll(memories.Select(m => store.StoreAsync(m)));

        await Task.WhenAll(memories.SelectMany(m => new Task[]
        {
            store.UpdateAccessAsync(userId, m.Id), store.UpdateImportanceAsync(userId, m.Id, 0.5), store.DeleteAsync(userId, m.Id)
        }));

        (await store.GetByUserIdAsync(userId)).ShouldBeEmpty();
    }

    // Two updates at once each keep the other's.
    [Fact]
    public async Task AMemoryReadWhileItsImportanceChanges_KeepsBoth()
    {
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";
        var memories = Enumerable.Range(0, 100).Select(i => CreateMemory(userId, $"Memory {i}")).ToList();
        await Task.WhenAll(memories.Select(m => store.StoreAsync(m)));

        await Task.WhenAll(memories.SelectMany(m => new Task[]
        {
            store.UpdateAccessAsync(userId, m.Id), store.UpdateImportanceAsync(userId, m.Id, 0.25), store.UpdateAccessAsync(userId, m.Id)
        }));

        (await store.GetByUserIdAsync(userId)).Select(m => (m.AccessCount, m.Importance)).Distinct().ShouldBe([(2, 0.25)]);
    }

    [Fact]
    public async Task UpdateImportanceAsync_ClampsToValidRange()
    {
        // Arrange
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";
        var memory = CreateMemory(userId, "Clamped memory");
        await store.StoreAsync(memory);

        // Act
        await store.UpdateImportanceAsync(userId, memory.Id, 1.5); // Over max
        var retrieved1 = await store.GetByIdAsync(userId, memory.Id);

        await store.UpdateImportanceAsync(userId, memory.Id, -0.5); // Under min
        var retrieved2 = await store.GetByIdAsync(userId, memory.Id);

        // Assert
        retrieved1!.Importance.ShouldBe(1.0);
        retrieved2!.Importance.ShouldBe(0.0);
    }

    [Fact]
    public async Task SearchAsync_WithEmbedding_RanksResultsBySimilarity()
    {
        // Arrange
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";

        var similar = CreateMemory(userId, "Similar content",
            embedding: CreateTestEmbedding(0.9f)); // Primary value at index 0
        var different = CreateMemory(userId, "Different content",
            embedding: CreateTestEmbedding(0.9f, 500)); // Primary value at index 500
        await store.StoreAsync(similar);
        await store.StoreAsync(different);

        // Query embedding close to "similar" - primary value at index 0
        var queryEmbedding = CreateTestEmbedding();

        // Act
        var results = await store.SearchAsync(userId, queryEmbedding: queryEmbedding);

        // Assert
        results.Count.ShouldBe(2);
        results[0].Memory.Content.ShouldBe("Similar content"); // Higher similarity first
    }

    // Recall holds a memory to a floor on how close it is, and Relevance cannot answer that: it is
    // weighted by importance, so a far memory that matters scores like a near one that does not.
    // The raw cosine is carried beside it, unweighted.
    [Fact]
    public async Task SearchAsync_WithEmbedding_CarriesTheUnweightedSimilarity()
    {
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";
        var vector = CreateTestEmbedding();
        await store.StoreAsync(CreateMemory(userId, "Same direction", importance: 0.5, embedding: vector));
        await store.StoreAsync(CreateMemory(userId, "Orthogonal", importance: 0.9,
            embedding: CreateTestEmbedding(1.0f, 500)));

        var results = await store.SearchAsync(userId, queryEmbedding: vector);

        var same = results.Single(r => r.Memory.Content == "Same direction");
        same.Similarity.ShouldNotBeNull().ShouldBe(1.0, tolerance: 0.001);
        same.Relevance.ShouldBe(0.5, tolerance: 0.001);
        results.Single(r => r.Memory.Content == "Orthogonal").Similarity.ShouldNotBeNull().ShouldBeLessThan(0.1);
    }

    [Fact]
    public async Task SaveProfileAsync_AndGetProfile_Works()
    {
        // Arrange
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";
        var profile = new PersonalityProfile
        {
            UserId = userId,
            Summary = "Technical user who prefers concise responses",
            InteractionGuidelines = ["Skip basic explanations", "Include code examples"],
            Confidence = 0.85,
            BasedOnMemoryCount = 20,
            LastUpdated = DateTimeOffset.UtcNow
        };

        // Act
        await store.SaveProfileAsync(profile);
        var retrieved = await store.GetProfileAsync(userId);

        // Assert
        retrieved.ShouldNotBeNull();
        retrieved.Summary.ShouldBe("Technical user who prefers concise responses");
        retrieved.InteractionGuidelines.Count.ShouldBe(2);
        retrieved.Confidence.ShouldBe(0.85);
    }

    // Memory is keyed by account now, and dreaming visits whoever this names: every account
    // holding a memory or a profile is one of them, under the opaque id the accounts service gave.
    [Fact]
    public async Task GetAllUserIdsAsync_AccountsHoldingMemoriesOrAProfile_AreEachNamed()
    {
        // Arrange
        var store = CreateStore();
        var fran = Guid.NewGuid().ToString("N");
        var ana = Guid.NewGuid().ToString("N");
        var luis = Guid.NewGuid().ToString("N");
        await store.StoreAsync(CreateMemory(fran, "Le gusta el café solo"));
        await store.StoreAsync(CreateMemory(fran, "Tiene un gato"));
        await store.StoreAsync(CreateMemory(ana, "Es alérgica a los cacahuetes"));
        await store.SaveProfileAsync(new PersonalityProfile
        {
            UserId = luis,
            Summary = "Va al grano",
            LastUpdated = DateTimeOffset.UtcNow
        });

        // Act
        var userIds = await store.GetAllUserIdsAsync();

        // Assert
        userIds.ShouldContain(fran);
        userIds.ShouldContain(ana);
        userIds.ShouldContain(luis);
        userIds.Count(id => id == fran).ShouldBe(1);
    }

    [Fact]
    public async Task DeleteProfileAsync_RemovesProfile()
    {
        // Arrange
        var store = CreateStore();
        var userId = $"user_{Guid.NewGuid():N}";
        await store.SaveProfileAsync(new PersonalityProfile
        {
            UserId = userId,
            Summary = "To be removed",
            LastUpdated = DateTimeOffset.UtcNow
        });

        // Act
        var deleted = await store.DeleteProfileAsync(userId);
        var retrieved = await store.GetProfileAsync(userId);

        // Assert
        deleted.ShouldBeTrue();
        retrieved.ShouldBeNull();
    }
}