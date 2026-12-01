using System.Net;
using System.Security.Cryptography;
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
    private static readonly TimeSpan _sinceItChanged = TimeSpan.FromMinutes(5);

    private const string Phone = "https://push.example.org/eval-phone";

    private readonly AppsRunnerContainer _runner = new();
    private readonly StandInWebChatDevices _phones = new();
    private readonly RecordingPushSender _push = new();
    private readonly int _agentPort = TestPort.GetAvailable();
    private WebApplication? _agent;

    public AppsServer Server { get; private set; } = null!;

    public static async Task<EvalApps> StartAsync()
    {
        var apps = new EvalApps();
        await apps._runner.InitializeAsync();
        apps.Server = await AppsServer.StartAsync(
            s => s with
            {
                AgentUrl = $"http://localhost:{apps._agentPort}",
                WebPush = Keys(),
                Background = s.Background with { Runner = apps._runner.Address.ToString() }
            },
            services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppSignIns>(sp =>
                {
                    var signIns = new StandInSignIns(sp.GetRequiredService<TimeProvider>());
                    signIns.GiveTo(Session, EvalRun.Account);
                    return signIns;
                }));
                services.Replace(ServiceDescriptor.Singleton<IPushSubscriptionStore>(apps._phones));
                services.Replace(ServiceDescriptor.Singleton<IPushMessageSender>(apps._push));
            });
        return apps;
    }

    // The agent's route for an app's reads, over the very services the turn's agent is built from.
    public async Task AnswerReadsAsync(IServiceProvider agent)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, _agentPort));
        builder.Services
            .AddSingleton(agent.GetRequiredService<McpCredentials>())
            .AddSingleton(agent.GetRequiredService<SharedServers>())
            .AddSingleton(agent.GetRequiredService<AppCallRunner>());
        _agent = builder.Build();
        _agent.MapAppCalls();
        await _agent.StartAsync();
    }

    // What the turn built, held to its watch, and every file of it.
    public async Task<(IReadOnlyDictionary<string, string> State, IReadOnlyDictionary<string, string> Files)> HoldAsync(
        AppWatch watch, FakeHomeAssistant home)
    {
        var built = await Server.Store.ListAsync(EvalRun.Tenant, CancellationToken.None);
        var published = built.Where(app => app.PublishedCommit is not null).ToList();
        var files = built.SelectMany(app => Text(Server.Store.Repository(app).WorkTree, $"/apps/{app.Slug}"))
            .ToDictionary(file => file.Key, file => file.Value);
        var page = string.Join('\n', files.Values);
        return (new Dictionary<string, string>
        {
            [BuiltAppState.Published] = published.Count.ToString(),
            [BuiltAppState.Told] = published is [var only] ? await ToldAsync(only, watch, home) : "no one app to run",
            [BuiltAppState.TurnsOn] = Said(page.Contains("notifications.enable", StringComparison.Ordinal)),
            [BuiltAppState.LeadsToWebChat] = Said(page.Contains("notifications.webChat", StringComparison.Ordinal))
        }, files);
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

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        if (_agent is not null)
        {
            await _agent.StopAsync();
            await _agent.DisposeAsync();
        }

        TestPort.Release(_agentPort);
        await _runner.DisposeAsync();
    }
}