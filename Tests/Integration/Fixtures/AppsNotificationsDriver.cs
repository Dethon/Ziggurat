using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Push;
using McpServerApps.Egress;
using McpServerApps.Serving;
using McpServerApps.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;

namespace Tests.Integration.Fixtures;

// A published app whose notifications a test drives over its origin as the client library does, on an
// apps server whose push sender, network, accounts sessions and WebChat's devices are stood in for.
public abstract class AppsNotificationsDriver
{
    protected const string Title = "Freezer";

    protected RecordingPushSender Push { get; } = new();
    protected ArrangedNetwork Network { get; } = new();
    protected StandInWebChatDevices Phones { get; } = new();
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

    protected static async Task<string> StatusAsync(AppsServer server, string host, string session) =>
        await SaidAsync(await server.NotifyAsync(host, AppNotifications.Operations.Status, [], session));

    // How things stand for the viewer, as status, enable and disable answer it.
    protected static async Task<string> SaidAsync(HttpResponseMessage answer)
    {
        var body = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!.AsObject().ShouldHaveSingleItem().Value!.GetValue<string>();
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
                registered.Replace(ServiceDescriptor.Singleton<IPushSubscriptionStore>(Phones));
                if (!shippedSender)
                {
                    registered.Replace(ServiceDescriptor.Singleton<IPushMessageSender>(Push));
                }

                services?.Invoke(registered);
            });
    }

    // WebChat's notifications turned on on this device by the session's person, on their own accounts
    // session, and then the app's by its page, which names nothing.
    protected Task<HttpResponseMessage> TurnOnAsync(AppsServer server, string host, string session, string device)
    {
        var signedIn = server.Sessions.Find(session, AppOrigin.Parse(host, server.Settings.AppsDomain)!).ShouldNotBeNull();
        Phones.Add(signedIn.Person, Endpoint(device), signedIn.Proof.ShouldBeOfType<ViewerProof.Assertion>().SessionId);
        return server.NotifyAsync(host, AppNotifications.Operations.Enable, [], session);
    }

    protected static Task<HttpResponseMessage> TurnOffAsync(AppsServer server, string host, string session) =>
        server.NotifyAsync(host, AppNotifications.Operations.Disable, [], session);

    protected static string Endpoint(string device) => $"https://push.example.org/{device}";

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