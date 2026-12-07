using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Channels;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Sugary;
using McpServerApps.Background;
using McpServerApps.Settings;
using McpServerApps.Store;
using McpServerSugary.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Xunit.Abstractions;

namespace Tests.Integration.AppsRunner;

// What the background script tests share: an apps server whose poller keeps the test's clock, over the real
// runner with a relay in front (RecordingRunner), reading as each person through the agent's real route from
// Sugary, whose log is each person's own, so who a script reads as shows. `/notes` is there to write to.
public abstract class AppsBackgroundDriver(AppsRunnerContainer container, ITestOutputHelper output)
    : AppsNotificationsDriver, IAsyncLifetime
{
    protected const int EveryMinutes = 5;
    protected static readonly TimeSpan _poll = TimeSpan.FromMinutes(1);
    protected static readonly TimeSpan _interval = TimeSpan.FromMinutes(EveryMinutes);

    // Tells its viewer what their own log says.
    protected const string TellsNotes =
        """
        const { rows } = await apps.query('/sugary', 'select notes from meals');
        await apps.notify({ title: 'Notes', body: rows.map((row) => row[0]).join(', ') });
        """;

    protected AppsRunnerContainer Container { get; } = container;
    protected ArmedClock Clock { get; } = new() { KeepsCreators = true };
    protected SugaryServer Sugary { get; private set; } = null!;
    protected TextFileServer Notes { get; private set; } = null!;
    protected AppCallsAgent Agent { get; private set; } = null!;
    protected RecordingRunner Runner { get; private set; } = null!;

    // What the servers say of their background runs, and whatever they warn of, written beside the test's
    // result: a due run that never ran (a standing not to be had now, a runner found busy) leaves no other trace.
    private protected CapturingLoggerProvider ServerLogs { get; } = new((category, level) =>
        level >= LogLevel.Warning || category.StartsWith(BackgroundLogs, StringComparison.Ordinal));

    // Down to Debug, where a run judged to be none says why and the poller what it planned.
    private const string BackgroundLogs = "McpServerApps.Background.";

    public async Task InitializeAsync()
    {
        Sugary = await SugaryServer.StartAsync(sugaryPeople: new HouseholdSugaryPeople(
        [
            new SugaryPerson(AppsServer.Her.UserId, "Her", ReadsEveryLog: false),
            new SugaryPerson(AppsServer.Him.UserId, "Him", ReadsEveryLog: false)
        ]));
        await SaveMealAsync(AppsServer.Her, "her lentils");
        await SaveMealAsync(AppsServer.Him, "his paella");
        Notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["kept.md"] = "as it was" });
        var households = new AgentHouseholds();
        households.Add(AppsServer.Her.TenantId, new AgentDefinition
        {
            Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [Sugary.Endpoint, Notes.Endpoint],
            EnabledFeatures = ["filesystem"],
            WhitelistPatterns = ["domain__filesystem__*"]
        });
        Agent = await AppCallsAgent.StartAsync(households, new SharedServers { Sugary = Sugary.Endpoint }, clock: Clock);
        Runner = await RecordingRunner.StartAsync(Container.Address);
    }

    public async Task DisposeAsync()
    {
        output.WriteLine($"{Runner.Runs} asked of the runner");
        foreach (var line in ServerLogs.Messages)
        {
            output.WriteLine(line);
        }

        await Runner.DisposeAsync();
        await Agent.DisposeAsync();
        await Notes.DisposeAsync();
        await Sugary.DisposeAsync();
        await HandOnTheRunnerFreeAsync();
    }

    // A run this test's server left going ends with its connection, which the launcher hears a moment later:
    // the lane's next test found the runner busy at its first poll, and with the poller on a test's clock
    // every later poll went by before it was free, so that test saw no run at all. Each hands it on free.
    private async Task HandOnTheRunnerFreeAsync() =>
        await Eventually.Until(
            async () => (await ScriptRun.ToItsEndAsync(Container.Address, "")).End["outcome"]?.GetValue<string>() == "done",
            "the lane's runner to take a script again");

    // Any interval holds one run of each, wherever in it theirs falls (an app's id, and so its place, is
    // new each time). The loop is at its wait again once everything due at the last one has run, so each
    // step's runs are over before the next: an advance runs the callback that ends the wait it was at
    // before it returns, so one live after that is the next.
    protected async Task PassAsync(TimeSpan span)
    {
        for (var passed = TimeSpan.Zero; passed < span; passed += _poll)
        {
            await PollerParkedAsync();
            Clock.Advance(_poll);
        }

        await PollerParkedAsync();
    }

    // Time passed a poll at a time until a run has got as far as the test waits for, and no further: a test
    // that then moves the clock itself has not also passed the rest of an interval, which with what it moved
    // reaches the app's next run, one nobody ends.
    protected async Task PassUntilAsync(Task reached, string what)
    {
        for (var passed = TimeSpan.Zero; passed < _interval && !reached.IsCompleted; passed += _poll)
        {
            await Eventually.Until(() => reached.IsCompleted || PollerParked(), $"{what}, or the poller to wait for its next poll");
            if (!reached.IsCompleted)
            {
                Clock.Advance(_poll);
            }
        }

        await Eventually.Until(() => reached.IsCompleted, what);
    }

    // The run a test left going is over once the poller waits again.
    protected Task RunOverAsync() => PollerParkedAsync();

    // The poller's own wait, known by who armed it: the agent shares the clock, so a wait of a poll's length is
    // not the poller's for being that long.
    private Task PollerParkedAsync() => Eventually.Until(PollerParked, "the poller to wait for its next poll");

    private bool PollerParked() =>
        Clock.LiveCreators(_poll).Any(by => by.Contains(nameof(BackgroundPoller), StringComparison.Ordinal));

    protected IReadOnlyList<(string Device, string Body)> Told() =>
        [.. Push.Sent.Select(sent => (sent.Endpoint[(sent.Endpoint.LastIndexOf('/') + 1)..], sent.Payload["body"]!.GetValue<string>()))];

    protected static string Share(AppsServer server, AppReach? approved = null)
    {
        var app = server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None).GetAwaiter().GetResult().Single();
        server.Spaces.Share(AppsServer.Her.TenantId, app.Id, approved: approved ?? new AppReach { Reads = ["/sugary"] });
        return server.Published("freezer", app.Id);
    }

    protected static async Task<BuiltApp> AppAsync(AppsServer server) =>
        (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();

    protected static async Task ShouldRunAsync(AppsServer server, string action) =>
        (await server.ExecAsync(AppsServer.Her, "/freezer", action))["exitCode"]!.GetValue<int>().ShouldBe(0);

    protected static async Task WriteAsync(
        AppsServer server, string script, bool withManifest = false, IReadOnlyList<string>? writes = null,
        IReadOnlyList<string>? connect = null, Action<JsonObject>? change = null)
    {
        if (withManifest)
        {
            var manifest = new JsonObject
            {
                ["name"] = "Freezer", ["accentColor"] = "#2f7d6d", ["description"] = "The freezer.",
                ["reads"] = new JsonArray("/sugary"),
                ["connect"] = new JsonArray([.. (connect ?? []).Select(c => (JsonNode)c)]),
                ["writes"] = new JsonArray([.. (writes ?? []).Select(w => (JsonNode)w)]),
                ["background"] = new JsonObject { ["script"] = "background.js", ["everyMinutes"] = EveryMinutes }
            };
            change?.Invoke(manifest);
            await server.CreateAsync(AppsServer.Her, "/freezer/app.json", manifest.ToJsonString(), overwrite: true);
        }

        await server.CreateAsync(AppsServer.Her, "/freezer/background.js", script, overwrite: true);
    }

    protected async Task<AppsServer> RunningAsync(
        string? script, Func<AppsSettings, AppsSettings>? configure = null, IReadOnlyList<string>? writes = null,
        Action<IServiceCollection>? services = null, IReadOnlyList<string>? connect = null,
        Action<JsonObject>? manifest = null, IReadOnlyDictionary<string, string>? files = null)
    {
        var (server, _) = await PublishedAsync(
            s =>
            {
                var running = s with
                {
                    AgentUrl = Agent.Address,
                    // The launcher holds a run to it in real time, which a machine busy with other tests may use
                    // up: a test of the limit sets its own, and what ships is held by AppsSkillTests.
                    Background = s.Background with { Runner = Runner.Address, Poll = _poll, Deadline = TimeSpan.FromSeconds(30) }
                };
                return configure?.Invoke(running) ?? running;
            },
            services: registered =>
            {
                registered.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
                registered.AddSingleton<ILoggerProvider>(ServerLogs);
                registered.AddLogging(logging => logging.AddFilter(BackgroundLogs, LogLevel.Debug));
                services?.Invoke(registered);
            });
        foreach (var (path, content) in files ?? new Dictionary<string, string>())
        {
            await server.CreateAsync(AppsServer.Her, $"/freezer/{path}", content);
        }

        if (script is not null)
        {
            await WriteAsync(server, script, withManifest: true, writes, connect, manifest);
            await ShouldRunAsync(server, "./publish");
        }

        return server;
    }

    protected async Task SaveMealAsync(Account person, string notes)
    {
        await using var db = Sugary.Services.GetRequiredService<SugaryStore>().For(person);
        db.Meals.Add(new Meal
        {
            Id = Guid.NewGuid(),
            EatenAt = DateTimeOffset.Parse("2026-10-11T12:00:00Z"),
            Notes = notes,
            Outcome = MealOutcome.High,
            FirstEstimate = new Interval(30, 40, 55),
            Items = [],
            CarbsLow = 30,
            Carbs = 40,
            CarbsHigh = 55
        });
        await db.SaveChangesAsync();
    }
}