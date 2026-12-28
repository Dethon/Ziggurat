using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Sugary;
using Domain.Tools;
using McpServerApps.Checks;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerSugary.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// What the tests of a check share: an apps server whose checks have all the time they need, the report a
// check leaves, and the stand-ins for the agent and the household behind it.
public abstract class AppChecksBase
{
    // Far past what a check takes, so a loaded machine never reads as a check stopped at its deadline:
    // only the deadline's own case runs to one.
    private protected static readonly TimeSpan _generous = TimeSpan.FromMinutes(2);

    private protected static Task<AppsServer> StartAsync(
        Func<AppsSettings, AppsSettings>? configure = null, Action<IServiceCollection>? services = null) =>
        AppsServer.StartAsync(s =>
        {
            var generous = s with { Checks = s.Checks with { Deadline = _generous } };
            return configure?.Invoke(generous) ?? generous;
        }, services);

    // Checks held open by HeldAgent: theirs alone on the given clock (the server's sessions and assertions keep the
    // machine's), and a held read let wait as long as a check may, since the agent's own 30 s answered it while
    // another check's browser was still starting on a loaded machine.
    private protected static Action<IServiceCollection> HeldChecksOn(TimeProvider clock) => s =>
    {
        s.AddSingleton(sp => ActivatorUtilities.CreateInstance<AppChecks>(sp, clock));
        s.AddHttpClient<AgentCalls>(client => client.Timeout = _generous);
    };

    // An app whose one assertion waits on a read of the household, which HeldAgent answers only when told.
    private protected static async Task HoldingAppAsync(AppsServer server, Account person)
    {
        await server.AppAsync(person, "glucose");
        await server.CreateAsync(person, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        await server.CreateAsync(person, "/glucose/checks/reads.js", "await apps.read('/sugary/README.md'); return 'read';");
    }

    // Her household's home and notes behind a real agent route, whose writes a check's call token mocks.
    private protected sealed class WritingHousehold : IAsyncDisposable
    {
        private WritingHousehold(HomeActionsServer home, TextFileServer notes, AppCallsAgent agent)
        {
            Home = home;
            Notes = notes;
            Agent = agent;
        }

        public HomeActionsServer Home { get; }
        public TextFileServer Notes { get; }
        public AppCallsAgent Agent { get; }

        public static async Task<WritingHousehold> StartAsync()
        {
            var home = await HomeActionsServer.StartAsync();
            var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["lists/shopping.md"] = "milk\n" });
            var households = new AgentHouseholds();
            households.Add(AppsServer.Her.TenantId, new AgentDefinition
            {
                Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [home.Endpoint, notes.Endpoint],
                EnabledFeatures = ["filesystem"], WhitelistPatterns = ["domain__filesystem__*"]
            });
            return new WritingHousehold(home, notes, await AppCallsAgent.StartAsync(households));
        }

        // An app that switches the kitchen light on as it loads and creates a list when its button is pressed,
        // saying what each answered; the press's work is `added`, for an assertion to wait on.
        public async Task ListsAppAsync(AppsServer server)
        {
            await server.AppAsync(AppsServer.Her, "lists");
            await server.CreateAsync(AppsServer.Her, "/lists/app.json",
                """{"name":"Lists","accentColor":"#e9601f","description":"Mine.","writes":["/ha/light.*/turn_*","/notes/lists/**"]}""",
                overwrite: true);
            await server.CreateAsync(AppsServer.Her, "/lists/index.html",
                """<!doctype html><html lang="en"><head><title>Lists</title><script type="module" src="/main.js"></script></head><body><button id="add">Add</button><p id="state">loading</p></body></html>""");
            await server.CreateAsync(AppsServer.Her, "/lists/main.js",
                """
                globalThis.loaded = (async () => {
                  const on = await apps.run('/ha/light.kitchen/turn_on', ['brightness=50']);
                  const state = document.getElementById('state');
                  state.textContent = `ran ${on.exitCode} ${on.mocked}`;
                  document.getElementById('add').addEventListener('click', () => {
                    globalThis.added = (async () => {
                      const created = await apps.create('/notes/lists/todo.md', 'eggs\n');
                      state.textContent = `created ${created.filePath} ${created.mocked}`;
                    })();
                  });
                })();
                """);
        }

        public async ValueTask DisposeAsync()
        {
            await Agent.DisposeAsync();
            await Notes.DisposeAsync();
            await Home.DisposeAsync();
        }
    }

    // The agent's read route, holding every read until released: what keeps a check running.
    private protected sealed class HeldAgent : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _held;

        private HeldAgent(WebApplication app, int port)
        {
            _app = app;
            Address = $"http://127.0.0.1:{port}";
        }

        public string Address { get; }

        public int Held => Volatile.Read(ref _held);

        public static async Task<HeldAgent> StartAsync()
        {
            HeldAgent? agent = null;
            var (port, app) = await TestPort.StartWebAsync(port =>
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, port));
                var built = builder.Build();
                built.MapPost($"{AppCalls.AgentPath}/{{operation}}", async () =>
                {
                    Interlocked.Increment(ref agent!._held);
                    await agent._released.Task;
                    return Results.Json(new { filePath = "/sugary/README.md", content = "1: Sugary" });
                });
                return built;
            });
            agent = new HeldAgent(app, port);
            return agent;
        }

        public void Release() => _released.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            Release();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    // What a page does, as its main.js or as a script ahead of everything else of the page.
    private protected sealed record CheckedPage(string Name, string Main, string First = "");

    private protected sealed record CheckedPages(JsonNode Ran, JsonNode Report, IReadOnlyDictionary<string, JsonNode> Pages)
    {
        public JsonNode this[string page] => Pages[page];
        public string Stdout => Ran["stdout"]!.GetValue<string>();
    }

    // Every check opens a browser of its own, which is most of what a case costs, and gives each viewport a page with
    // a session and storage of its own. So pages that ask nothing else of a check share one, each at a width of its
    // own (AppChecks takes four at most), and each is read from its own viewport of the report.
    private protected static async Task<CheckedPages> CheckPagesAsync(AppsServer server, string slug, params CheckedPage[] pages)
    {
        const string html =
            """<!doctype html><html lang="en"><script src="/first.js"></script><head><title>Pages</title><script type="module" src="/main.js"></script></head><body><h1>Pages</h1></body></html>""";
        string at(int page) => $"{801 + page}x600";
        string script(Func<CheckedPage, string> of) =>
            string.Join('\n', pages.Select((page, i) => $"if (innerWidth === {801 + i}) {{\n{of(page)}\n}}"));
        await server.CreateAsync(AppsServer.Her, $"/{slug}/index.html", html, overwrite: true);
        await server.CreateAsync(AppsServer.Her, $"/{slug}/first.js", script(page => page.First));
        await server.CreateAsync(AppsServer.Her, $"/{slug}/main.js", script(page => page.Main));
        var ran = await server.ExecAsync(AppsServer.Her, $"/{slug}", $"./check {string.Join(' ', pages.Select((_, i) => $"--viewport {at(i)}"))}");
        var report = await ReportAsync(server, slug);
        return new CheckedPages(ran, report, pages.Zip(report["viewports"]!.AsArray()).ToDictionary(p => p.First.Name, p => p.Second!));
    }

    private protected static async Task<JsonNode> ReportAsync(AppsServer server, string slug, Account? person = null) =>
        JsonNode.Parse(await BytesAsync(server, $"/{slug}/.checks/latest/report.json", person))!;

    // A file of the mount whole, as a copy streams it: the byte read, a chunk at a time.
    private protected static async Task<byte[]> BytesAsync(AppsServer server, string path, Account? person = null)
    {
        var bytes = new List<byte>();
        while (true)
        {
            var chunk = await server.CallAsync("fs_blob_read", new Dictionary<string, object?>
            {
                ["path"] = path, ["offset"] = bytes.Count, ["length"] = 256 * 1024
            }, AppsServer.TurnOf(person ?? AppsServer.Her));
            var read = Convert.FromBase64String(chunk["contentBase64"]?.GetValue<string>()
                                                ?? throw new InvalidOperationException(chunk.ToJsonString()));
            bytes.AddRange(read);
            if (chunk["eof"]!.GetValue<bool>() || read.Length == 0)
            {
                return [.. bytes];
            }
        }
    }

    private protected static async Task SaveMealAsync(SugaryServer server, Account person, string notes)
    {
        await using var db = server.Services.GetRequiredService<SugaryStore>().For(person);
        db.Meals.Add(new Meal
        {
            Id = Guid.NewGuid(), EatenAt = DateTimeOffset.Parse("2026-10-11T12:00:00Z"), Notes = notes, Outcome = MealOutcome.High,
            FirstEstimate = new Interval(30, 40, 55), Items = [], CarbsLow = 30, Carbs = 40, CarbsHigh = 55
        });
        await db.SaveChangesAsync();
    }
}