using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Household;
using Domain.Security;
using Domain.Security.Signing;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Infrastructure.Clients.Accounts;

// A household's configuration as this host may read it (.claude/rules/household-config.md): asked of
// the accounts service with the host's own credential, kept for a short while per view and
// household, and dropped the moment the service announces a save of that household on Redis — so a
// key changed by the operator reaches every server within moments, and one whose announcement was
// missed (Redis away, a host with none) within the lifetime.
//
// An answer asked while a save of its household was announced may be older than the save, so it is
// handed back but not kept: what is kept was asked after the last announcement this host heard.
public sealed class HouseholdConfigurationClient(
    HttpClient http,
    string credential,
    Func<string>? agentToken,
    IConnectionMultiplexer? redis,
    TimeProvider clock,
    TimeSpan lifetime,
    ILogger<HouseholdConfigurationClient>? logger = null) : IHouseholdConfiguration, IHouseholdKeyReports, IChatGptPlanTokens,
    IHouseholdConfigSaves, IAsyncDisposable
{
    public const string ClientName = "accounts-household-config";

    // No household's id is empty, so a view across households keeps beside the per-household ones
    // in one table without a second, and a save that changes it drops it by this key alone.
    private const string EveryHousehold = "";

    private readonly ConcurrentDictionary<(string View, string Household), Kept> _kept = new();
    private readonly ConcurrentDictionary<string, long> _announced = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _subscribing = new(1, 1);
    private volatile bool _subscribed;
    private DateTimeOffset _nextSubscribeAttempt = DateTimeOffset.MinValue;

    // The agent's token for its own view: it proves the asker is the agent, acting for nobody.
    public static Func<string> AgentToken(CallTokens tokens) => () =>
        tokens.For(IdentityClaims.Nobody(HouseholdConfigProtocol.AgentTokenChannel), TokenAudiences.HouseholdConfiguration);

    public Task<AgentHouseholdConfig> ForAgentAsync(string householdId, CancellationToken ct) =>
        KeptAsync(HouseholdConfigProtocol.AgentView, householdId, async () =>
        {
            var token = agentToken?.Invoke()
                        ?? throw new InvalidOperationException("only the agent reads a household's agent view, with a token of its own");
            var answer = await AskAsync<AgentHouseholdConfig>(
                HouseholdConfigProtocol.AgentView, new HouseholdConfigQuery(householdId, token), ct);
            return householdId == HouseholdConfigProtocol.HomeHousehold
                ? answer.IsHome
                    ? answer
                    : throw new HouseholdConfigRefusedException(new HouseholdConfigRefused(
                        HouseholdConfigRefusal.Unproven, $"asked for the home, answered household {answer.HouseholdId}"))
                : Expected(householdId, answer.HouseholdId, answer);
        }, ct);

    public Task<HouseholdSettings> SettingsAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<HouseholdSettings>(HouseholdConfigProtocol.SettingsView, householdId, proof, ct);

    public Task<IdealistaKeys?> IdealistaKeysAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<IdealistaKeys?>(HouseholdConfigProtocol.IdealistaView, householdId, proof, ct);

    public Task<BraveSearchKey?> BraveSearchKeyAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<BraveSearchKey?>(HouseholdConfigProtocol.BraveSearchView, householdId, proof, ct);

    public Task<SpacesSection> SpacesAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<SpacesSection>(HouseholdConfigProtocol.SpacesView, householdId, proof, ct);

    public Task<AppAsksSection> AppAsksAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<AppAsksSection>(HouseholdConfigProtocol.AppAsksView, householdId, proof, ct);

    public Task<AppStorageSection> AppStorageAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<AppStorageSection>(HouseholdConfigProtocol.AppStorageView, householdId, proof, ct);

    public Task<AppsFeature> AppsFeatureAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<AppsFeature>(HouseholdConfigProtocol.AppsFeatureView, householdId, proof, ct);

    public Task<HouseholdAgentNames> AgentNamesAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<HouseholdAgentNames>(HouseholdConfigProtocol.AgentNamesView, householdId, proof, ct);

    public Task<HouseholdSugaryPeople> SugaryPeopleAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<HouseholdSugaryPeople>(HouseholdConfigProtocol.SugaryPeopleView, householdId, proof, ct);

    public Task<HouseholdMemberNames> MemberNamesAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        SectionAsync<HouseholdMemberNames>(HouseholdConfigProtocol.MemberNamesView, householdId, proof, ct);

    public Task<IReadOnlyList<HouseholdTelegramBot>> TelegramBotsAsync(CancellationToken ct) =>
        KeptAsync(HouseholdConfigProtocol.TelegramBotsView, EveryHousehold, async () =>
            (await AskAsync<HouseholdTelegramBots>(HouseholdConfigProtocol.TelegramBotsView, new HouseholdConfigQuery(), ct)).Bots, ct);

    // Sugary's, across households on its credential alone; kept as one entry, dropped by any household's
    // features saved or people changed.
    public Task<HouseholdsWithSugaryOff> SugaryOffAsync(CancellationToken ct) =>
        KeptAsync(HouseholdConfigProtocol.SugaryOffView, EveryHousehold, () =>
            AskAsync<HouseholdsWithSugaryOff>(HouseholdConfigProtocol.SugaryOffView, new HouseholdConfigQuery(), ct), ct);

    // Asked once a minute by the agent's Lemonade discovery and never kept: a box saved or removed is
    // in the next answer.
    public async Task<IReadOnlyList<HouseholdLemonadeBox>> LemonadeBoxesAsync(CancellationToken ct)
    {
        var token = agentToken?.Invoke()
                    ?? throw new InvalidOperationException("only the agent reads every household's Lemonade box, with a token of its own");
        return (await AskAsync<HouseholdLemonadeBoxes>(HouseholdConfigProtocol.LemonadeBoxesView, new HouseholdConfigQuery(CallToken: token), ct))
            .Boxes;
    }

    public async Task<IReadOnlyList<HouseholdMembers>> PeopleAsync(CancellationToken ct)
    {
        var token = agentToken?.Invoke()
                    ?? throw new InvalidOperationException("only the agent reads every household's people, with a token of its own");
        return (await AskAsync<HouseholdPeople>(HouseholdConfigProtocol.PeopleView, new HouseholdConfigQuery(CallToken: token), ct))
            .Households;
    }

    public async Task OpenRouterKeyRefusedAsync(string householdId, CancellationToken ct)
    {
        var token = agentToken?.Invoke()
                    ?? throw new InvalidOperationException("only the agent says a household's key failed in use, with a token of its own");
        using var response = await SendAsync(HouseholdConfigProtocol.OpenRouterKeyRefused, new HouseholdConfigQuery(householdId, token), ct);
    }

    // Never kept here: what is lent has a lifetime of its own, which its borrower goes by.
    public async Task<ChatGptPlanToken?> ChatGptPlanTokenAsync(string householdId, string? refused, CancellationToken ct)
    {
        var token = agentToken?.Invoke()
                    ?? throw new InvalidOperationException("only the agent borrows a household's ChatGPT plan, with a token of its own");
        try
        {
            using var response = await SendAsync(
                HouseholdConfigProtocol.ChatGptPlanToken, new ChatGptPlanTokenQuery(householdId, token, refused), ct);
            return await response.Content.ReadFromJsonAsync<ChatGptPlanToken>(JsonSerializerOptions.Web, ct);
        }
        catch (HouseholdConfigRefusedException ex) when (ex.Refusal.Reason == HouseholdConfigRefusal.NoChatGptPlan)
        {
            return null;
        }
    }

    public event Action<HouseholdConfigSaved>? Saved;

    public Task ListenAsync(CancellationToken ct) => SubscribeAsync(ct);

    // This client's handler alone: the multiplexer is the host's, and another listener on the channel
    // is somebody else's to remove.
    public async ValueTask DisposeAsync()
    {
        if (_subscribed && redis is not null)
        {
            await redis.GetSubscriber().UnsubscribeAsync(RedisChannel.Literal(HouseholdConfigProtocol.SavedChannel), Heard);
        }

        _subscribing.Dispose();
    }

    private Task<T> SectionAsync<T>(string view, string householdId, HouseholdProof proof, CancellationToken ct) =>
        KeptAsync(view, householdId, async () =>
        {
            var answer = await AskAsync<HouseholdConfigAnswer<T>>(
                view, new HouseholdConfigQuery(CallToken: proof.CallToken, Assertion: proof.Assertion, Delegation: proof.Delegation), ct);
            return Expected(householdId, answer.HouseholdId, answer.Section);
        }, ct);

    private async Task<T> KeptAsync<T>(string view, string household, Func<Task<T>> ask, CancellationToken ct)
    {
        await SubscribeAsync(ct);
        if (_kept.TryGetValue((view, household), out var kept) && kept.Until > clock.GetUtcNow())
        {
            return (T)kept.Value!;
        }

        var announced = Announced(household);
        var value = await ask();
        if (Announced(household) == announced)
        {
            _kept[(view, household)] = new Kept(value, clock.GetUtcNow() + lifetime);
        }

        return value;
    }

    // The service answers the household the proof named, and a server serving one household must
    // never be handed another's section under its name.
    private static T Expected<T>(string expected, string answered, T value) =>
        answered == expected
            ? value
            : throw new HouseholdConfigRefusedException(new HouseholdConfigRefused(HouseholdConfigRefusal.Unproven,
                $"the proof names household {answered}, not {expected}"));

    private async Task<T> AskAsync<T>(string view, HouseholdConfigQuery query, CancellationToken ct)
    {
        using var response = await SendAsync(view, query, ct);
        return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, ct))!;
    }

    // An answer that stood, or the refusal or outage it was as an exception.
    private async Task<HttpResponseMessage> SendAsync<TQuery>(string view, TQuery query, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, HouseholdConfigProtocol.PathOf(view).TrimStart('/'))
        {
            Content = JsonContent.Create(query)
        };
        request.Headers.TryAddWithoutValidation("Authorization", SharedSecret.Header(credential));
        var response = await http.SendAsync(request, ct);
        using var failed = response.IsSuccessStatusCode ? null : response;
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
        {
            throw new HouseholdConfigRefusedException(await RefusalAsync(response, ct)
                                                      ?? new HouseholdConfigRefused(HouseholdConfigRefusal.BadQuery, $"{(int)response.StatusCode}"));
        }

        if (!response.IsSuccessStatusCode)
        {
            var refused = await RefusalAsync(response, ct);
            throw new HttpRequestException(
                $"The accounts service could not answer the {view} view ({(int)response.StatusCode}){(refused is null ? "" : $": {refused.Detail}")}",
                null, response.StatusCode);
        }

        return response;
    }

    private static async Task<HouseholdConfigRefused?> RefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<HouseholdConfigRefused>(JsonSerializerOptions.Web, ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Before the first answer is kept, so no announcement falls between asking and listening. A Redis
    // that cannot be reached is tried again once a lifetime has gone by rather than on every ask;
    // until then, as on a host with no Redis at all, what is kept is dropped by its lifetime alone.
    private async Task SubscribeAsync(CancellationToken ct)
    {
        if (_subscribed || redis is null || clock.GetUtcNow() < _nextSubscribeAttempt)
        {
            return;
        }

        await _subscribing.WaitAsync(ct);
        try
        {
            if (_subscribed)
            {
                return;
            }

            await redis.GetSubscriber().SubscribeAsync(
                RedisChannel.Literal(HouseholdConfigProtocol.SavedChannel), Heard);
            _subscribed = true;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _nextSubscribeAttempt = clock.GetUtcNow() + lifetime;
            logger?.LogWarning(ex, "Could not listen for household configuration saves; nothing is kept until it can");
        }
        finally
        {
            _subscribing.Release();
        }
    }

    private void Heard(RedisChannel _, RedisValue message)
    {
        HouseholdConfigSaved? saved;
        try
        {
            saved = JsonSerializer.Deserialize<HouseholdConfigSaved>(message.ToString(), JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return;
        }

        if (saved is not { HouseholdId.Length: > 0 })
        {
            return;
        }

        Drop(saved.HouseholdId);
        // The views across households: the bots are in the keys, which households turn Sugary off in the
        // features, whom it is off for in the people.
        if (saved.Section is HouseholdSections.Keys or HouseholdSections.Features or HouseholdConfigProtocol.PeopleChanged)
        {
            Drop(EveryHousehold);
        }

        // After the drop, so a listener reading the household now reads the save.
        try
        {
            Saved?.Invoke(saved);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "A listener failed on the save of household {Household}'s {Section}",
                saved.HouseholdId, saved.Section);
        }
    }

    // The home asked by name is kept under its name, and a save names the home by its id, which this
    // host may not have been told: any household's save drops it, a re-ask on a save of another.
    private void Drop(string household)
    {
        foreach (var dropped in (string[])[household, HouseholdConfigProtocol.HomeHousehold])
        {
            _announced.AddOrUpdate(dropped, 1, (_, count) => count + 1);
            foreach (var key in _kept.Keys.Where(key => key.Household == dropped))
            {
                _kept.TryRemove(key, out _);
            }
        }
    }

    private long Announced(string household) => _announced.GetValueOrDefault(household);

    private sealed record Kept(object? Value, DateTimeOffset Until);
}