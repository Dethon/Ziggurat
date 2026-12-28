using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Agent.App;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Security;
using Infrastructure.Agents;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Push;
using McpServerApps.Background;
using McpServerApps.Notifications;
using McpServerApps.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tests.Eval.Harness;
using Tests.Integration.AppsRunner;
using Tests.Integration.Fixtures;

namespace Tests.Eval.Fixtures;

// Built apps as the deployment runs them: the real server on a volume of the run's own, its checks in a
// local Chromium, and its background scripts in the real runner under the limits it ships with, reading
// through the agent's own route. What is stood in for is what an eval has none of: the accounts service
// that vouches for the person, WebChat's devices, and the push service, which keeps what it was sent.
public sealed class EvalApps : IAsyncDisposable
{
    private const string Session = "eval-session";
    private const string Phone = "https://push.example.org/eval-phone";

    private static readonly TimeSpan _sinceItChanged = TimeSpan.FromMinutes(5);

    private readonly AppsRunnerContainer _runner = new();
    private readonly StandInWebChatDevices _phones = new();
    private readonly RecordingPushSender _push = new();
    private WebApplication? _agent;
    private int _agentPort;
    private IServiceProvider? _agentServices;
    private AppsServer? _server;

    public AppsServer Server => _server ?? throw new InvalidOperationException("the apps server is not started");

    public static async Task<EvalApps> StartAsync(bool unhurried)
    {
        var apps = new EvalApps();
        try
        {
            await apps.StartAgentRouteAsync();
            await apps._runner.InitializeAsync();
            apps._server = await apps.StartServerAsync(unhurried);
            return apps;
        }
        catch
        {
            await apps.DisposeAsync();
            throw;
        }
    }

    // The agent's route for an app's reads, over the very services the turn's agent is built from. Those
    // name this server, so they come after it: nothing is read until they are here (AnswerReadsFrom).
    private async Task StartAgentRouteAsync() =>
        (_agentPort, _agent) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            builder.Services
                .AddTransient(_ => Agent<McpCredentials>())
                .AddTransient(_ => Agent<SharedServers>())
                .AddTransient(_ => Agent<AppCallRunner>());
            var built = builder.Build();
            built.MapAppCalls();
            return built;
        });

    private T Agent<T>() where T : notnull =>
        (_agentServices ?? throw new InvalidOperationException("the agent is not built yet")).GetRequiredService<T>();

    public void AnswerReadsFrom(IServiceProvider agent) => _agentServices = agent;

    private Task<AppsServer> StartServerAsync(bool unhurried) =>
        AppsServer.StartAsync(
            s => s with
            {
                AgentUrl = $"http://localhost:{_agentPort}",
                WebPush = Keys(),
                Background = (unhurried
                    ? s.Background with
                    {
                        Deadline = TimeSpan.FromSeconds(30),
                        CallTimeout = TimeSpan.FromSeconds(20),
                        PushTimeout = TimeSpan.FromSeconds(10)
                    }
                    : s.Background) with
                {
                    Runner = _runner.Address.ToString(),
                    // The runs are the harness's own (ToldAsync): one of the timer's would take the runner from
                    // one of them, or tell somebody in between.
                    Poll = TimeSpan.FromDays(1)
                }
            },
            services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppSignIns>(sp =>
                {
                    var signIns = new StandInSignIns(sp.GetRequiredService<TimeProvider>());
                    signIns.GiveTo(Session, EvalRun.Account);
                    return signIns;
                }));
                services.Replace(ServiceDescriptor.Singleton<IPushSubscriptionStore>(_phones));
                services.Replace(ServiceDescriptor.Singleton<IPushMessageSender>(_push));
            });

    // What the turn built, held to what its scenario asks of it, and every file of it.
    public async Task<(IReadOnlyDictionary<string, string> State, IReadOnlyDictionary<string, string> Files)> HoldAsync(
        AppBuild build, FakeHomeAssistant home)
    {
        var built = await Server.Store.ListAsync(EvalRun.Tenant, CancellationToken.None);
        var published = built.Where(app => app.PublishedCommit is not null).ToList();
        var files = built.SelectMany(app => Text(Server.Store.Repository(app).WorkTree, $"/apps/{app.Slug}"))
            .ToDictionary(file => file.Key, file => file.Value);
        var state = new Dictionary<string, string> { [BuiltAppState.Published] = published.Count.ToString() };
        if (build.Watch is { } watch)
        {
            var page = published is [var one] ? await PageAsync(one, files) : "";
            state[BuiltAppState.Told] = published is [var only] ? await ToldAsync(only, watch, home) : "no one app to run";
            state[BuiltAppState.TurnsOn] = Said(Regex.IsMatch(page, @"\bnotifications\b") && Regex.IsMatch(page, @"\benable\b"));
            state[BuiltAppState.LeadsToWebChat] = Said(Regex.IsMatch(page, @"\bwebChat\b"));
        }

        return (state, files);
    }

    // The markup and code its page may load: what is under the published manifest's root, without its checks or
    // its background script, where either may name what the page does not.
    private async Task<string> PageAsync(BuiltApp app, IReadOnlyDictionary<string, string> files)
    {
        if (await Server.Store.PublishedManifestAsync(app, CancellationToken.None) is not { } manifest)
        {
            return "";
        }

        var repository = $"/apps/{app.Slug}/";
        var served = manifest.Root.Length == 0 ? repository : $"{repository}{manifest.Root.Trim('/')}/";
        return string.Join('\n', files
            .Where(file => file.Key.StartsWith(served, StringComparison.Ordinal)
                           && !file.Key.StartsWith($"{repository}checks/", StringComparison.Ordinal)
                           && file.Key != $"{repository}{manifest.Background?.Script}"
                           && Path.GetExtension(file.Key) is (".html" or ".js" or ".mjs"))
            .Select(file => file.Value));
    }

    // As the timer runs it, one run per reading. A run that does not end as it should says how.
    private async Task<string> ToldAsync(BuiltApp app, AppWatch watch, FakeHomeAssistant home)
    {
        var runs = Server.Services.GetRequiredService<BackgroundRuns>();
        _phones.Add(EvalRun.Account, Phone, Session);
        await Server.Services.GetRequiredService<NotificationChoices>().TurnOnAsync(app, EvalRun.Account, CancellationToken.None);

        var told = new List<string>();
        foreach (var reading in watch.Readings)
        {
            // Changed since the run before, on the clock a script has, and steady by the time this one looks.
            home.Read(watch.EntityId, reading, DateTimeOffset.UtcNow - _sinceItChanged);
            var before = _push.Sent.Count;
            var run = await runs.RunAsync(app, EvalRun.Account, CancellationToken.None);
            told.Add(run is BackgroundRun.Made { End.Outcome: ScriptEnd.Done }
                ? (_push.Sent.Count - before).ToString()
                : run is BackgroundRun.Made { End: var end } ? $"{end.Outcome}" : run.GetType().Name);
        }

        return string.Join(',', told);
    }

    private static string Said(bool holds) => holds ? "yes" : "no";

    private static IEnumerable<KeyValuePair<string, string>> Text(string directory, string under) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(file => KeyValuePair.Create(file, Path.GetRelativePath(directory, file).Replace('\\', '/')))
            .Where(file => !file.Value.StartsWith(".git/", StringComparison.Ordinal)
                           && !file.Value.Contains("node_modules/", StringComparison.Ordinal))
            .Select(file => KeyValuePair.Create($"{under}/{file.Value}", File.ReadAllText(file.Key)));

    private static WebPushConfig Keys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var made = key.ExportParameters(true);
        return new WebPushConfig
        {
            PublicKey = System.Buffers.Text.Base64Url.EncodeToString([0x04, .. made.Q.X!, .. made.Q.Y!]),
            PrivateKey = System.Buffers.Text.Base64Url.EncodeToString(made.D!),
            Subject = "mailto:test@example.org"
        };
    }

    // Whatever had started.
    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        if (_agent is not null)
        {
            await _agent.StopAsync();
            await _agent.DisposeAsync();
            TestPort.Release(_agentPort);
        }

        await _runner.DisposeAsync();
    }
}