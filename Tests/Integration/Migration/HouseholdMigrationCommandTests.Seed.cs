using System.Text.Json;
using System.Text.RegularExpressions;
using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Domain.Metrics;
using Infrastructure.Memory;
using Infrastructure.StateManagers;
using McpServerSugary.Store;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using StackExchange.Redis;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Migration;

public partial class HouseholdMigrationCommandTests
{
    // The dashboard's lists as the collector kept them before households: one set for everybody.
    private async Task SeedLegacyRollUpsAsync(DateOnly day, int input, string error)
    {
        var db = redis.Connection.GetDatabase();
        var usage = new TokenUsageEvent
        {
            Sender = "fran", Model = "z-ai/glm-5", InputTokens = input, OutputTokens = 0, Cost = 0m, Timestamp = Noon(day)
        };
        await db.SortedSetAddAsync(
            LegacyKey("tokens", day), JsonSerializer.Serialize<MetricEvent>(usage, _metricJson),
            usage.Timestamp.ToUnixTimeMilliseconds());
        await db.KeyExpireAsync(LegacyKey("tokens", day), TimeSpan.FromDays(30));
        await db.HashIncrementAsync(LegacyKey("totals", day), "tokens:input", input);
        await db.KeyExpireAsync(LegacyKey("totals", day), TimeSpan.FromDays(30));
        await db.ListLeftPushAsync(
            MetricKeys.LegacyRecentErrors,
            JsonSerializer.Serialize<MetricEvent>(
                new ErrorEvent { Service = "agent", ErrorType = "Gone", Message = error, Timestamp = Noon(day) },
                _metricJson));
    }

    private static readonly JsonSerializerOptions _metricJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static string LegacyKey(string family, DateOnly day) => $"metrics:{family}:{day:yyyy-MM-dd}";

    // A day of the class's own, so two tests' roll-ups never fall on one key.
    private static DateOnly Day() => new DateOnly(2026, 1, 1).AddDays(Random.Shared.Next(0, 3000));

    private static DateTimeOffset Noon(DateOnly day) => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    // The home as the deployment held it on the deploy's day: every shared store in the shape from before
    // households, and what the people kept under the names the channels gave them. Two spaces, as the chat
    // client shipped them, each with a topic and a phone.
    private async Task<TheHome> SeedTheHomeAsync(MigrationRig rig, Person fran, Person ana)
    {
        var db = redis.Connection.GetDatabase();
        await SeedLegacyRollUpsAsync(Day(), input: 7, error: $"Printer jammed {_tag}");
        await Memories().StoreAsync(Memory(fran.Telegram, $"Likes game meat {_tag}", [1, 0, 0, 0]));
        await Memories().StoreAsync(Memory("household", $"The cat is called Mus {_tag}", [1, 1, 0, 0]));
        await new RedisPersonStateStore(redis.Connection, MigrationRig.StateKey).SaveAsync(fran.Name, new PersonState(
            """{"cookies":[{"name":"sid","value":"abc","domain":".github.com"}],"origins":[]}""",
            [new SiteLogin("github.com", ["github.com"], DateTimeOffset.UnixEpoch, null)]));
        var anasPhone = new PushSubscriptionDto($"https://push.example/ana-{_tag}", "p", "a");
        var fransPhone = new PushSubscriptionDto($"https://push.example/fran-{_tag}", "p", "a");
        await BeforeHouseholds.PhoneAsync(db, ana.WebChat, anasPhone);
        await BeforeHouseholds.PhoneAsync(db, fran.WebChat, fransPhone, "x");
        var bins = await BeforeHouseholds.ScheduleAsync(db,
            Schedule(new Principal("telegram", fran.Telegram)) with { NextRunAt = DateTime.UtcNow.AddMinutes(-1) });
        var nobodys = await BeforeHouseholds.ScheduleAsync(db, Schedule(null));
        await BeforeHouseholds.SearchIndexAsync(db);
        var threads = new RedisThreadStateStore(redis.Connection, new RetentionSettings(), TimeProvider.System);
        var dinner = await TopicAsync(threads, ana.WebChat, text: $"quince{_tag} jelly");
        var trip = await TopicAsync(threads, fran.Telegram, owned: t => t with { SpaceSlug = "x" });
        Directory.CreateDirectory(Path.Combine(rig.Voices, fran.Voice));
        await File.WriteAllBytesAsync(Path.Combine(rig.Voices, fran.Voice, "take-1.wav"), [1]);
        await using var sugary = await rig.Sugary.CreateDbContextAsync();
        sugary.Meals.Add(new Meal
        {
            UserId = Owners.Unassigned, TenantId = Owners.Unassigned, Id = Guid.NewGuid(), EatenAt = DateTimeOffset.UtcNow
        });
        await sugary.SaveChangesAsync();
        return new TheHome(bins, nobodys, dinner, trip, anasPhone, fransPhone);
    }

    private sealed record TheHome(
        Schedule Bins, Schedule Nobodys, TopicMetadata Dinner, TopicMetadata Trip, PushSubscriptionDto AnasPhone,
        PushSubscriptionDto FransPhone);

    // The count a run's last line gives: "12 changes made", "12 changes would be made".
    private static int Changes(string output, string made) =>
        int.Parse(Regex.Match(output, $@"(\d+) changes? {made}\.").Groups[1].Value);

    // Everything the run could touch, as it stands: every Redis key with its serialized value, the
    // accounts service's people and links, the voices folder and the owners of the Sugary log's rows.
    private async Task<string> SnapshotAsync(MigrationRig rig)
    {
        var server = redis.Connection.GetServer(redis.Connection.GetEndPoints()[0]);
        var db = redis.Connection.GetDatabase();
        var keys = new List<string>();
        await foreach (var key in server.KeysAsync(db.Database, "*"))
        {
            keys.Add(key.ToString());
        }

        var values = new List<string>();
        foreach (var key in keys.Order(StringComparer.Ordinal))
        {
            values.Add($"{key}={Convert.ToBase64String(await db.KeyDumpAsync(key) ?? [])}");
        }

        await using var accounts = await rig.Accounts
            .Service<IDbContextFactory<global::Accounts.Store.AccountsDbContext>>().CreateDbContextAsync();
        await using var sugary = await rig.Sugary.CreateDbContextAsync();
        return string.Join('\n', values.Concat(
        [
            $"people={await accounts.Users.CountAsync()}",
            $"links={await accounts.Links.CountAsync()}",
            $"identities={await accounts.LinkedIdentities.CountAsync()}",
            $"sections={string.Join(',', await accounts.HouseholdSections.OrderBy(s => s.Section).Select(s => s.Section + s.Document + s.UpdatedAt).ToListAsync())}",
            $"voices={string.Join(',', Directory.EnumerateFileSystemEntries(rig.Voices, "*", SearchOption.AllDirectories).Order())}",
            $"meals={string.Join(',', await sugary.Meals.IgnoreQueryFilters().Select(m => m.UserId).ToListAsync())}"
        ]));
    }

    private sealed record Person(string Name, long TelegramId, string Telegram, string WebChat, string Voice);

    private Person Fran() => new($"Fran-{_tag}", ++_telegram, $"dethon_{_tag}", $"Francisco-{_tag}", $"fran-{_tag}");

    private Person Ana() => new($"Ana-{_tag}", ++_telegram, $"ana_{_tag}", $"Ana-{_tag}", $"ana-{_tag}");

    private RedisStackMemoryStore Memories() => new(redis.Connection, TestEmbeddingOptions.At(Dimension));

    private static MemoryEntry Memory(string userId, string content, float[] embedding) => new()
    {
        Id = $"mem_{Guid.NewGuid():N}",
        UserId = userId,
        Category = MemoryCategory.Fact,
        Content = content,
        Importance = 0.8,
        Confidence = 0.9,
        CreatedAt = DateTimeOffset.UtcNow,
        LastAccessedAt = DateTimeOffset.UtcNow,
        Embedding = embedding
    };

    private Schedule Schedule(Principal? createdBy) => new()
    {
        Id = $"sched-{Guid.NewGuid():N}",
        AgentId = "jonas",
        Prompt = $"Remind me about the bins {_tag}",
        CronExpression = "0 21 * * 1",
        CreatedBy = createdBy,
        CreatedAt = DateTime.UtcNow,
        NextRunAt = DateTime.UtcNow.AddDays(1)
    };

    // A topic whose conversation began with a message the chat client stamped with whatever name its
    // picker sent, as every message did before accounts.
    private async Task<TopicMetadata> TopicAsync(
        RedisThreadStateStore threads, string firstSender, Func<TopicMetadata, TopicMetadata>? owned = null,
        string? text = null, string firstText = "What's for dinner?")
    {
        var now = DateTimeOffset.UtcNow;
        var topic = new TopicMetadata(
            Guid.NewGuid().ToString("N"), Random.Shared.NextInt64(1, long.MaxValue), Random.Shared.NextInt64(1, 1_000_000),
            "jonas", $"Topic {_tag}", now, now, "default");
        topic = owned?.Invoke(topic) ?? topic;
        await BeforeHouseholds.TopicAsync(redis.Connection.GetDatabase(), topic, text);
        var first = new ChatMessage(ChatRole.User, firstText);
        first.SetSenderId(firstSender);
        await threads.AppendMessagesAsync(
            new AgentKey($"{topic.ChatId}:{topic.ThreadId}", topic.AgentId).ToString(),
            [first, new ChatMessage(ChatRole.Assistant, "Pasta.")]);
        return topic;
    }

    // A conversation as a chat client person had it before accounts: their message, then the agent's
    // writes to /schedules, each answered by the schedule mount's own result, one second apart.
    private async Task ConversationWritingAsync(
        RedisThreadStateStore threads, string sender, DateTimeOffset at, params (string ScheduleId, string Status)[] writes)
    {
        var topic = await TopicAsync(threads, firstSender: sender);
        var key = new AgentKey($"{topic.ChatId}:{topic.ThreadId}", topic.AgentId).ToString();
        var asked = new ChatMessage(ChatRole.User, "Remind me every Monday");
        asked.SetSenderId(sender);
        var messages = new List<ChatMessage> { asked };
        foreach (var (id, status) in writes)
        {
            var path = $"/schedules/jonas/{id}/schedule.json";
            var callId = Guid.NewGuid().ToString("N");
            messages.Add(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent(callId, "domain__filesystem__file_create", new Dictionary<string, object?> { ["filePath"] = path })]));
            var result = new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent(callId, JsonSerializer.SerializeToElement(new { status, filePath = path }))]);
            result.SetTimestamp(at);
            messages.Add(result);
        }

        await threads.AppendMessagesAsync(key, [.. messages]);
    }

    private static object Entry(Person p, params string[] oldNames) => new
    {
        name = p.Name,
        telegram = p.Telegram,
        telegramId = p.TelegramId,
        webChat = p.WebChat,
        voice = p.Voice,
        oldNames
    };

    // Fran runs the deployment and owns the household; the Sugary log was Ana's.
    private static Task<(int Exit, string Output)> RunAsync(MigrationRig rig, Person fran, Person ana, params string[] extra) =>
        RunAsync(rig, fran, ana, input: null, extra);

    private static Task<(int Exit, string Output)> RunAsync(
        MigrationRig rig, Person fran, Person ana, string? input, params string[] extra) =>
        rig.RunAsync(
            new[] { Entry(fran), Entry(ana) }, input,
            ["--operator", fran.Name, "--owner", fran.Name, "--sugary", ana.Name, .. extra]);
}