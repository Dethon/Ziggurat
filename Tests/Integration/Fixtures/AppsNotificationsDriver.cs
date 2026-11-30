using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Push;
using McpServerApps.Egress;
using McpServerApps.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;

namespace Tests.Integration.Fixtures;

// A published app whose notifications a test drives over its origin as the client library does, on an
// apps server whose push sender, network and accounts sessions are stood in for.
public abstract class AppsNotificationsDriver
{
    protected const string Title = "Freezer";

    protected RecordingPushSender Push { get; } = new();
    protected ArrangedNetwork Network { get; } = new();
    protected StandInSignIns SignIns { get; private set; } = null!;

    protected static async Task ShouldBeAsync(HttpResponseMessage answer, HttpStatusCode status, string errorCode)
    {
        var body = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(status, body);
        var envelope = JsonNode.Parse(body)!;
        envelope["ok"]!.GetValue<bool>().ShouldBeFalse();
        envelope["errorCode"]!.GetValue<string>().ShouldBe(errorCode);
    }

    protected static Task<HttpResponseMessage> SendAsync(AppsServer server, string host, string session) =>
        server.NotifyAsync(host, AppNotifications.Operations.Notify, new JsonObject { ["title"] = Title }, session);

    protected static async Task<(bool Available, bool On)> StatusAsync(AppsServer server, string host, string session, string device)
    {
        var answer = await server.NotifyAsync(host, AppNotifications.Operations.Status, Device(device), session);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK);
        var status = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
        return (status["available"]!.GetValue<bool>(), status["on"]!.GetValue<bool>());
    }

    protected async Task<(AppsServer Server, string Id)> PublishedAsync(
        Func<AppsSettings, AppsSettings>? configure = null, bool shippedSender = false, Action<IServiceCollection>? services = null)
    {
        var server = await StartAsync(configure, shippedSender, services);
        var id = AppsServer.IdIn(await server.AppAsync(AppsServer.Her, "freezer", "Freezer"));
        await server.CreateAsync(AppsServer.Her, "/freezer/index.html", "<h1>Freezer</h1>");
        await server.ExecAsync(AppsServer.Her, "/freezer", "./publish");
        return (server, id);
    }

    protected Task<AppsServer> StartAsync(
        Func<AppsSettings, AppsSettings>? configure = null, bool shippedSender = false, Action<IServiceCollection>? services = null)
    {
        Network.Answer("push.example.org", IPAddress.Parse("93.184.215.14"));
        return AppsServer.StartAsync(
            s => (configure ?? (x => x))(s with { WebPush = Keys() }),
            registered =>
            {
                registered.Replace(ServiceDescriptor.Singleton<IAppSignIns>(sp =>
                    SignIns = new StandInSignIns(sp.GetRequiredService<TimeProvider>())));
                registered.Replace(ServiceDescriptor.Singleton<IEgressNetwork>(Network));
                if (!shippedSender)
                {
                    registered.Replace(ServiceDescriptor.Singleton<IPushMessageSender>(Push));
                }

                services?.Invoke(registered);
            });
    }

    protected static Task<HttpResponseMessage> TurnOnAsync(AppsServer server, string host, string session, string device) =>
        server.NotifyAsync(host, AppNotifications.Operations.Enable, Subscription(Endpoint(device)), session);

    protected static string Endpoint(string device) => $"https://push.example.org/{device}";

    protected static JsonObject Device(string device) => new() { ["endpoint"] = Endpoint(device) };

    // What a browser's push service makes: a P-256 point, uncompressed, and sixteen random bytes.
    protected static JsonObject Subscription(string endpoint)
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return new JsonObject
        {
            ["endpoint"] = endpoint,
            ["p256dh"] = Point(key.ExportParameters(false).Q),
            ["auth"] = Base64Url(RandomNumberGenerator.GetBytes(16))
        };
    }

    protected static WebPushConfig Keys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var made = key.ExportParameters(true);
        return new WebPushConfig
        {
            PublicKey = Point(made.Q), PrivateKey = Base64Url(made.D!), Subject = "mailto:test@example.org"
        };
    }

    protected static string Point(ECPoint point) => Base64Url([0x04, .. point.X!, .. point.Y!]);

    protected static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    protected static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories).ToList()
            .ForEach(directory => Directory.CreateDirectory(directory.Replace(from, to)));
        Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).ToList()
            .ForEach(file => File.Copy(file, file.Replace(from, to)));
    }
}