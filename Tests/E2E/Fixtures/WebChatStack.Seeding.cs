using System.Collections.Concurrent;
using Accounts;
using Accounts.Configuration;
using Accounts.People;
using Accounts.Sessions;
using Accounts.Settings;
using Accounts.Store;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.E2E.Fixtures;

internal sealed partial class WebChatStack
{
    // The stack's people, built in this process with the service's own stores and copied in before it
    // starts: a command per person was the E2E run's floor and a fifth of its CPU. Each collection's
    // first users by index, and a pool a test that needs a person of its own takes from (PersonAsync).
    private const string SeededStorePath = "/tmp/accounts.db";

    // $APP_UID, which the service runs as, so the copied store is its own to write.
    private const uint AppUid = 1654;
    private const int SeededPerCollection = 12;
    private const int PooledPerRole = 32;
    private const int PooledElsewhere = 16;

    // Keys only the fake model sees.
    private const string DeploymentModelKey = "sk-or-v1-e2e-deployment";
    private const string ElsewhereModelKey = "sk-or-v1-e2e-elsewhere";

    private async Task<byte[]> SeedAccountsStoreAsync(CancellationToken ct)
    {
        // In memory where the host has it: some seven hundred fsyncs on a disk were two seconds of the
        // stack's start, and the file is copied into the container whole.
        var root = Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
        var directory = Path.Combine(root, "e2e-accounts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "accounts.db");
        try
        {
            var settings = new AccountsSettings
            {
                DatabasePath = path,
                HouseholdConfig = new HouseholdConfigSettings { MasterKey = _masterKey }
            };
            var clock = new AccountsClock(TimeProvider.System);
            await using (var services = new ServiceCollection().AddAccountsCore(settings, clock).BuildServiceProvider())
            {
                await AccountsDatabase.PrepareAsync(
                    services.GetRequiredService<IDbContextFactory<AccountsDbContext>>(), clock.Time, ct);
                var people = services.GetRequiredService<PersonStore>();
                var sessions = services.GetRequiredService<SessionStore>();

                async Task<Seeded> makeAsync(string name, Role role)
                {
                    var person = await people.CreateAsync(name, role, ct, usesSugary: true, usesWebChat: true);
                    var session = await sessions.IssueAsync(person.Id, credentialId: null, device: "mint-session", ct)
                        ?? throw new InvalidOperationException($"no session for {person.Id}");
                    return new Seeded(session.Token, new Account(person.TenantId, person.Id));
                }

                foreach (var index in Enumerable.Range(0, CollectionSlices)
                             .SelectMany(slice => Enumerable.Range(slice * UsersPerCollection, SeededPerCollection)))
                {
                    var seeded = await makeAsync(NameOf(index), Role.Member);
                    _sessions[index] = new Lazy<Task<Seeded>>(Task.FromResult(seeded));
                }

                _probe = await makeAsync("Probe", Role.Member);

                // As set-household-config saves them; nobody is listening yet to be told.
                var config = services.GetRequiredService<HouseholdConfigStore>();
                var agents = await config.SaveAsync(
                    _probe.Account.TenantId, HouseholdSections.AgentsSchema, HouseholdSections.AgentsSchema.Write(Agents), ct);
                var spaces = await config.SaveAsync(
                    _probe.Account.TenantId, HouseholdSections.SpacesSchema, HouseholdSections.SpacesSchema.Write(Spaces), ct);
                if (agents is not SectionSave.Saved || spaces is not SectionSave.Saved)
                {
                    throw new InvalidOperationException($"the seeded store refused a section: {agents}, {spaces}");
                }

                foreach (var role in new[] { Role.Owner, Role.Member })
                {
                    var queue = _pool.GetOrAdd((false, role), _ => new ConcurrentQueue<Seeded>());
                    foreach (var n in Enumerable.Range(0, PooledPerRole))
                    {
                        queue.Enqueue(await makeAsync($"Pooled {role} {n}", role));
                    }
                }

                // A second household, for the tests that change who its people are: the hub has every open
                // page of the household renew its connection, which would fail other collections' tests mid-renewal.
                var contexts = services.GetRequiredService<IDbContextFactory<AccountsDbContext>>();
                var elsewhere = Tokens.NewId();
                ElsewhereHousehold = elsewhere;
                await using (var db = await contexts.CreateDbContextAsync(ct))
                {
                    db.Tenants.Add(new Tenant { Id = elsewhere, Name = "Elsewhere", CreatedAt = clock.Time.GetUtcNow() });
                    await db.SaveChangesAsync(ct);
                }

                async Task<Seeded> makeElsewhereAsync(string name, Role role)
                {
                    var id = Tokens.NewId();
                    await using (var db = await contexts.CreateDbContextAsync(ct))
                    {
                        db.Users.Add(new User
                        {
                            Id = id, TenantId = elsewhere, DisplayName = name, Role = role, UsesSugary = true, UsesWebChat = true,
                            CreatedAt = clock.Time.GetUtcNow()
                        });
                        await db.SaveChangesAsync(ct);
                    }

                    var session = await sessions.IssueAsync(id, credentialId: null, device: "mint-session", ct)
                        ?? throw new InvalidOperationException($"no session for {id}");
                    return new Seeded(session.Token, new Account(elsewhere, id));
                }

                // A household that is not the home has no deployment key to fall back on. The app spaces
                // collection builds and shares its apps here.
                var elsewhereAgents = await config.SaveAsync(
                    elsewhere, HouseholdSections.AgentsSchema, HouseholdSections.AgentsSchema.Write(ElsewhereAgents), ct);
                var elsewhereKeys = await config.SaveAsync(
                    elsewhere, HouseholdSections.KeysSchema,
                    HouseholdSections.KeysSchema.Write(new KeysSection { OpenRouter = new OpenRouterKey(ElsewhereModelKey) }), ct);
                var elsewhereFeatures = await config.SaveAsync(
                    elsewhere, HouseholdSections.FeaturesSchema, new System.Text.Json.Nodes.JsonObject { ["apps"] = true }, ct);
                if (elsewhereAgents is not SectionSave.Saved || elsewhereKeys is not SectionSave.Saved
                                                             || elsewhereFeatures is not SectionSave.Saved)
                {
                    throw new InvalidOperationException(
                        $"the seeded store refused a section: {elsewhereAgents}, {elsewhereKeys}, {elsewhereFeatures}");
                }

                foreach (var role in new[] { Role.Owner, Role.Member })
                {
                    var queue = _pool.GetOrAdd((true, role), _ => new ConcurrentQueue<Seeded>());
                    foreach (var n in Enumerable.Range(0, PooledElsewhere))
                    {
                        queue.Enqueue(await makeElsewhereAsync($"Pooled {role} {n}", role));
                    }
                }
            }

            SqliteConnection.ClearAllPools();
            return await File.ReadAllBytesAsync(path, ct);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }
}