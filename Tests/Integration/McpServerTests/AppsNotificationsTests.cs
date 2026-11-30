using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Push;
using McpServerApps.Egress;
using McpServerApps.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A built app notifying the person using it: their page turns notifications on for the device it is on, and
// what it sends reaches that person's devices alone, whoever built the app. Driven over the origin as the
// client library drives it, against the push sender's seam and a stand-in for the accounts service's word
// on each session.
public class AppsNotificationsTests
{
    private const string Title = "Freezer";

    private readonly RecordingPushSender _push = new();
    private readonly ArrangedNetwork _network = new();
    private StandInSignIns _signIns = null!;

    [Fact]
    public async Task WhatAPageSends_ReachesItsViewersDevicesAlone_WhoeverBuiltTheApp()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var his = server.SessionFor(AppsServer.Him, host);
        (await TurnOnAsync(server, host, his, "his-phone")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await TurnOnAsync(server, host, his, "his-laptop")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var sent = await server.NotifyAsync(host, AppNotifications.Operations.Notify,
            new JsonObject { ["title"] = Title, ["body"] = "It is at -8 °C", ["path"] = "/today?d=1", ["tag"] = "freezer" }, his);

        sent.StatusCode.ShouldBe(HttpStatusCode.OK);
        _push.Sent.Select(s => s.Endpoint).ShouldBe([Endpoint("his-phone"), Endpoint("his-laptop")], ignoreOrder: true);
        var expected = JsonNode.Parse("""{"title":"Freezer","body":"It is at -8 °C","path":"/today?d=1","tag":"freezer"}""");
        _push.Sent.ShouldAllBe(s => JsonNode.DeepEquals(s.Payload, expected));
    }

    // A device is turned off alone, by its own person, and the others still hear.
    [Fact]
    public async Task TurningOneDeviceOff_LeavesTheOthersOn_AndNobodyTurnsOffAnothersDevice()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var hers = server.SessionFor(AppsServer.Her, host);
        var his = server.SessionFor(AppsServer.Him, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        await TurnOnAsync(server, host, hers, "her-laptop");

        await server.NotifyAsync(host, AppNotifications.Operations.Disable, Device("her-phone"), his);
        (await StatusAsync(server, host, hers, "her-phone")).ShouldBe((true, true));
        (await StatusAsync(server, host, his, "her-phone")).ShouldBe((true, false));
        await server.NotifyAsync(host, AppNotifications.Operations.Disable, Device("her-phone"), hers);

        (await StatusAsync(server, host, hers, "her-phone")).ShouldBe((true, false));
        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
        _push.Sent.ShouldHaveSingleItem().Endpoint.ShouldBe(Endpoint("her-laptop"));
    }

    // One browser is whoever last turned notifications on there.
    [Fact]
    public async Task ASharedBrowser_IsWhoeverLastTurnedThemOnThere()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var hers = server.SessionFor(AppsServer.Her, host);
        var his = server.SessionFor(AppsServer.Him, host);
        await TurnOnAsync(server, host, hers, "kitchen-tablet");
        await TurnOnAsync(server, host, his, "kitchen-tablet");

        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.UnprocessableEntity, "not_found");
        _push.Sent.ShouldBeEmpty();
        (await SendAsync(server, host, his)).StatusCode.ShouldBe(HttpStatusCode.OK);
        _push.Sent.ShouldHaveSingleItem();
    }

    // Each device stands on the session it was turned on from, asked about at every send.
    [Fact]
    public async Task EachSend_AsksAboutEachDevicesOwnSession_AndTellsOnlyThoseThatStand()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var onPhone = server.SessionFor(AppsServer.Her, host, "session-phone");
        await TurnOnAsync(server, host, onPhone, "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host, "session-laptop"), "her-laptop");
        await SendAsync(server, host, onPhone);
        _push.Sent.Count.ShouldBe(2);
        _signIns.Renewed.ShouldBe(
            [(AppsServer.Her.UserId, "session-phone"), (AppsServer.Her.UserId, "session-laptop")], ignoreOrder: true);

        _signIns.End("session-laptop");
        (await SendAsync(server, host, onPhone)).StatusCode.ShouldBe(HttpStatusCode.OK);

        _push.Sent.Skip(2).ShouldHaveSingleItem().Endpoint.ShouldBe(Endpoint("her-phone"));
    }

    public enum Unvouched
    {
        Down,
        Suspended,
        SomebodyElse,
        SpacesDown,
        SpacesRefused
    }

    // What cannot be vouched for now is not sent, the author's own app included, whose page opens all the
    // same when its approval cannot be read; and it is sent again once it can be, with nothing turned on anew.
    [Theory]
    [InlineData(Unvouched.Down)]
    [InlineData(Unvouched.Suspended)]
    [InlineData(Unvouched.SomebodyElse)]
    [InlineData(Unvouched.SpacesDown)]
    [InlineData(Unvouched.SpacesRefused)]
    public async Task WhatCannotBeVouchedForNow_IsNotSent_EvenToItsAuthor(Unvouched how)
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        void set(bool on)
        {
            _signIns.Down = on && how == Unvouched.Down;
            _signIns.Suspended = on && how == Unvouched.Suspended;
            _signIns.Names = on && how == Unvouched.SomebodyElse ? AppsServer.Him : null;
            server.Spaces.Down = on && how == Unvouched.SpacesDown;
            server.Spaces.Refuses = on && how == Unvouched.SpacesRefused;
        }

        set(true);
        (await server.GetAsync(host, "/", hers, navigate: true)).StatusCode.ShouldBe(HttpStatusCode.OK, "her page still opens");
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.ServiceUnavailable, "transient_dependency");
        _push.Sent.ShouldBeEmpty();

        set(false);
        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // The endpoint is a string the page chose: kept only where this server would dial it.
    [Theory]
    [InlineData("http://push.example.org/x")]
    [InlineData("https://user:word@push.example.org/x")]
    [InlineData("https://127.0.0.1/x")]
    [InlineData("https://192.168.5.45/x")]
    [InlineData("https://[::1]/x")]
    [InlineData("https://2130706433/x")]
    [InlineData("https://redis:6379/x")]
    [InlineData("https://both.example.org/x")]
    [InlineData("/x")]
    [InlineData("")]
    public async Task AnEndpointThisServerWouldNotDial_IsRefused_AndNothingIsKept(string endpoint)
    {
        _network.Answer("redis", IPAddress.Parse("172.18.0.2"));
        _network.Answer("both.example.org", IPAddress.Parse("93.184.215.14"), IPAddress.Parse("10.0.0.7"));
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);

        var refused = await server.NotifyAsync(host, AppNotifications.Operations.Enable, Subscription(endpoint), hers);

        await ShouldBeAsync(refused, HttpStatusCode.BadRequest, "invalid_argument");
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.UnprocessableEntity, "not_found");
        _network.Dialled.ShouldBeEmpty();
    }

    // And judged again as it is sent to, by the shipped sender: one that turned private is never dialled.
    [Fact]
    public async Task AnEndpointThatTurnedPrivate_IsNeverDialled()
    {
        _network.Answer("turns.example.org", IPAddress.Parse("93.184.215.14"));
        _network.Answer("turns.example.org", IPAddress.Parse("192.168.5.45"));
        var (server, id) = await PublishedAsync(shippedSender: true);
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        (await server.NotifyAsync(host, AppNotifications.Operations.Enable, Subscription("https://turns.example.org/x"), hers))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.ServiceUnavailable, "transient_dependency");

        _network.Asked("turns.example.org").ShouldBe(2);
        _network.Dialled.ShouldBeEmpty();
    }

    // The shipped sender does dial an endpoint that stays public: the case above is the judgment's doing.
    [Fact]
    public async Task AnEndpointThatStaysPublic_IsDialled()
    {
        var (server, id) = await PublishedAsync(shippedSender: true);
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        await SendAsync(server, host, hers);

        _network.Dialled.ShouldBe([new IPEndPoint(IPAddress.Parse("93.184.215.14"), 443)]);
    }

    [Theory]
    [InlineData("p256dh", "AAAA")]
    [InlineData("p256dh", "not base64url!")]
    [InlineData("auth", "AAAA")]
    [InlineData("userId", "user-him")]
    public async Task ASubscriptionNoBrowserMakes_IsRefused(string field, string value)
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var made = Subscription(Endpoint("her-phone"));
        made[field] = value;

        await ShouldBeAsync(
            await server.NotifyAsync(host, AppNotifications.Operations.Enable, made, server.SessionFor(AppsServer.Her, host)),
            HttpStatusCode.BadRequest, "invalid_argument");
    }

    [Theory]
    [InlineData("""{"body":"no title"}""")]
    [InlineData("""{"title":" "}""")]
    [InlineData("""{"title":"a\nb"}""")]
    [InlineData("""{"title":"a","title":"b"}""")]
    [InlineData("""{"title":"a","userId":"user-him"}""")]
    [InlineData("""{"title":"a","icon":"https://evil.example/i.png"}""")]
    [InlineData("""{"title":"a","path":"https://evil.example/"}""")]
    [InlineData("""{"title":"a","path":"//evil.example/"}""")]
    [InlineData("""{"title":"a","path":"/\\evil.example/"}""")]
    [InlineData("""{"title":"a","path":"/\t/evil.example/"}""")]
    [InlineData("""{"title":"a","path":"today"}""")]
    [InlineData("""{"title":"a","tag":""}""")]
    [InlineData("""[]""")]
    [InlineData("""not json""")]
    public async Task ANotificationOfAnotherShape_IsRefused_AndNothingIsSent(string body)
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        var refused = await server.PostAsync(host, $"{AppNotifications.OriginPath}/{AppNotifications.Operations.Notify}", body, hers);

        await ShouldBeAsync(refused, HttpStatusCode.BadRequest, "invalid_argument");
        _push.Sent.ShouldBeEmpty();
    }

    // The longest of everything, in letters of three and four bytes and ones JSON writes as two or six: what
    // is accepted fits a push's one record of 4,096 bytes, 103 of them its encryption's.
    [Theory]
    [InlineData("冷", "冷", true)]
    [InlineData("😀", "😀", true)]
    [InlineData("\"", "\n", true)]
    [InlineData("\"", "\u0001", true)]
    public void TheLongestNotification_FitsOnePushRecord(string titleOf, string bodyOf, bool accepted)
    {
        string fill(string of, int length) => string.Concat(Enumerable.Repeat(of, length / of.Length));
        var longest = new AppNotification(fill(titleOf, AppNotification.MaxTitle), fill(bodyOf, AppNotification.MaxBody),
            "/" + fill("é", AppNotification.MaxPath - 1), fill(titleOf, AppNotification.MaxTag));

        longest.Problems().Any().ShouldBe(!accepted, string.Join(" ", longest.Problems()));
        Encoding.UTF8.GetByteCount(longest.Payload()).ShouldBeLessThanOrEqualTo(4096 - 103);
    }

    // Only a page of the origin itself, for its signed-in viewer, and only these operations: anything else
    // is the one 404, byte for byte.
    [Fact]
    public async Task AnybodyElsesPage_AndAnythingElse_IsTheOne404()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        var nowhere = $"freezer-zzzzzz.{AppsServer.AppsDomain}";
        var unknown = await (await server.NotifyAsync(nowhere, AppNotifications.Operations.Status, [], hers)).Content.ReadAsStringAsync();

        HttpResponseMessage[] refused =
        [
            await server.NotifyAsync(host, AppNotifications.Operations.Status, [], hers, $"https://other-abc123.{AppsServer.AppsDomain}"),
            await server.NotifyAsync(host, AppNotifications.Operations.Status, [], session: null),
            await server.NotifyAsync(host, AppNotifications.Operations.Status, [], server.SessionFor(AppsServer.Him, host)),
            await server.NotifyAsync(
                host, AppNotifications.Operations.Enable, Subscription(Endpoint("his-phone")), server.SessionFor(AppsServer.Him, host)),
            await server.NotifyAsync(host, "devices", [], hers),
            await server.NotifyAsync(host, "", [], hers),
            await server.GetAsync(host, $"{AppNotifications.OriginPath}/{AppNotifications.Operations.Status}", hers)
        ];

        refused.Select(answer => answer.StatusCode).ShouldAllBe(status => status == HttpStatusCode.NotFound);
        (await Task.WhenAll(refused.SkipLast(1).Select(answer => answer.Content.ReadAsStringAsync())))
            .ShouldAllBe(body => body == unknown);
        var served = await server.NotifyAsync(host, AppNotifications.Operations.Status, [], hers);
        served.StatusCode.ShouldBe(HttpStatusCode.OK);
        served.Headers.CacheControl.ShouldNotBeNull().NoStore.ShouldBeTrue();
    }

    [Fact]
    public async Task OnThePreview_NotificationsWaitForThePublishedApp()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var preview = server.Preview("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, preview);

        (await StatusAsync(server, preview, hers, "her-phone")).ShouldBe((false, false));
        foreach (var (operation, body) in Changing())
        {
            await ShouldBeAsync(await server.NotifyAsync(preview, operation, body, hers),
                HttpStatusCode.UnprocessableEntity, "unsupported_operation");
        }

        await ShouldHaveNothingOnAsync(server, id);
    }

    // Whatever a check's page asks for, it is refused before anything is judged, kept or sent.
    [Fact]
    public async Task ACheck_TurnsNothingOn_AndSendsNothing()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var preview = server.Preview("freezer", id);
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5));

        foreach (var (operation, body) in Changing())
        {
            await ShouldBeAsync(await server.NotifyAsync(preview, operation, body, check),
                HttpStatusCode.UnprocessableEntity, "permission_denied");
        }

        _network.Asked("push.example.org").ShouldBe(0);
        await ShouldHaveNothingOnAsync(server, id);
    }

    [Fact]
    public async Task WithoutPushKeys_NotificationsAreUnavailable()
    {
        var (server, id) = await PublishedAsync(s => s with { WebPush = new WebPushConfig() });
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);

        (await StatusAsync(server, host, hers, "her-phone")).ShouldBe((false, false));
        foreach (var (operation, body) in Changing())
        {
            await ShouldBeAsync(await server.NotifyAsync(host, operation, body, hers),
                HttpStatusCode.UnprocessableEntity, "unsupported_operation");
        }
    }

    // A browser subscribes with the deployment's public key, and is told the private one by nothing.
    [Fact]
    public async Task Prepare_AnswersThePublicKeyAlone()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);

        var prepared = await server.NotifyAsync(
            host, AppNotifications.Operations.Prepare, [], server.SessionFor(AppsServer.Her, host));

        var answer = JsonNode.Parse(await prepared.Content.ReadAsStringAsync())!.AsObject();
        answer.Select(field => field.Key).ShouldBe(["publicKey"]);
        answer["publicKey"]!.GetValue<string>().ShouldBe(server.Settings.WebPush.PublicKey);
    }

    // On the volume beside the repository: still on after a restart, in nothing anybody is shown or served,
    // and gone with the app.
    [Fact]
    public async Task WhoHasThemOn_OutlivesARestart_IsShownNowhere_AndGoesWithTheApp()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var app = (await server.Store.FindAsync(id, CancellationToken.None)).ShouldNotBeNull();
        var size = server.Store.SizeOf(app);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        var copy = Path.Combine(Path.GetTempPath(), "apps-tests", Guid.NewGuid().ToString("N"));
        CopyDirectory(server.Settings.StoragePath, copy);
        Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("her-phone"))
            .Select(file => Path.GetRelativePath(copy, file))
            .ShouldBe([Path.Combine(AppsServer.Her.TenantId, id, "devices")]);
        await using (var restarted = await StartAsync(s => s with { StoragePath = copy }))
        {
            (await SendAsync(restarted, host, restarted.SessionFor(AppsServer.Her, host))).StatusCode.ShouldBe(HttpStatusCode.OK);
            _push.Sent.ShouldHaveSingleItem().Endpoint.ShouldBe(Endpoint("her-phone"));
        }

        server.Store.SizeOf(app).ShouldBe(size);
        (await server.GlobAsync(AppsServer.Her, "**/*")).ShouldAllBe(entry => !entry.Contains("devices"));
        (await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/freezer" }, AppsServer.TurnOf(AppsServer.Her)))
            ["ok"]?.GetValue<bool>().ShouldNotBe(false);
        server.StoredDirectories(AppsServer.Her).ShouldBeEmpty();
    }

    // A push that fails names its endpoint, and the service's words may be anything: none of it, nor the
    // notification's, reaches a log or the app's errors, whatever level is kept.
    [Fact]
    public async Task NothingOfANotificationOrADevice_ReachesALogOrTheErrors()
    {
        var logs = new KeptLogs();
        _push.Fails = endpoint => new WebPushSendException($"Push to {endpoint} failed: secret-answer", HttpStatusCode.BadGateway);
        var (server, id) = await PublishedAsync(
            services: s => s.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-secret-phone");

        var failed = await server.NotifyAsync(host, AppNotifications.Operations.Notify,
            new JsonObject { ["title"] = "secret-title", ["body"] = "secret-body" }, hers);

        await ShouldBeAsync(failed, HttpStatusCode.ServiceUnavailable, "transient_dependency");
        (await failed.Content.ReadAsStringAsync()).ShouldNotContain("secret");
        logs.Lines.ShouldContain(line => line.Contains("answered 502"), "the failure itself is logged");
        logs.Lines.Where(line => line.Contains("secret")).ShouldBeEmpty();
        (await server.GlobAsync(AppsServer.Her, "freezer/*")).ShouldAllBe(entry => !entry.EndsWith("/errors"));
    }

    // A refused notification's report has room for its envelope and nothing it would have said; another
    // member's keeps the code alone.
    [Fact]
    public async Task ARefusedNotificationsReport_HoldsOnlyItsEnvelope_AndAnotherMembersOnlyItsCode()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var his = server.SessionFor(AppsServer.Him, host);
        static string report(string kind, string? title = null)
        {
            var notify = new JsonObject
            {
                ["envelope"] = new JsonObject { ["errorCode"] = "not_found", ["message"] = "his-words", ["hint"] = "his-hint" }
            };
            if (title is not null)
            {
                notify["title"] = title;
            }

            return new JsonObject { ["kind"] = kind, ["message"] = "his-words", ["route"] = "/", ["notify"] = notify }.ToJsonString();
        }

        var withWords = await server.ReportAsync(host, report("notify", title: "secret"), his);
        var asAnotherKind = await server.ReportAsync(host, report("error"), his);
        var kept = await server.ReportAsync(host, report("notify"), his);

        withWords.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        asAnotherKind.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        kept.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var errors = await server.ReadAsync(AppsServer.Her, "/freezer/errors");
        errors.ShouldContain("\"notify\"");
        errors.ShouldContain("not_found");
        errors.ShouldNotContain("his-");
        errors.ShouldNotContain("secret");
        errors.ShouldNotContain("\"name\"");
    }

    // Every operation that would change or send something, with a body it takes.
    private static IReadOnlyList<(string Operation, JsonObject Body)> Changing() =>
    [
        (AppNotifications.Operations.Prepare, []),
        (AppNotifications.Operations.Enable, Subscription(Endpoint("her-phone"))),
        (AppNotifications.Operations.Disable, Device("her-phone")),
        (AppNotifications.Operations.Notify, new JsonObject { ["title"] = Title })
    ];

    // Asked as her own published page asks, so what anything else left on would be found.
    private async Task ShouldHaveNothingOnAsync(AppsServer server, string id)
    {
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        (await StatusAsync(server, host, hers, "her-phone")).ShouldBe((true, false));
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.UnprocessableEntity, "not_found");
        _push.Sent.ShouldBeEmpty();
    }

    private static async Task ShouldBeAsync(HttpResponseMessage answer, HttpStatusCode status, string errorCode)
    {
        var body = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(status, body);
        var envelope = JsonNode.Parse(body)!;
        envelope["ok"]!.GetValue<bool>().ShouldBeFalse();
        envelope["errorCode"]!.GetValue<string>().ShouldBe(errorCode);
    }

    private static Task<HttpResponseMessage> SendAsync(AppsServer server, string host, string session) =>
        server.NotifyAsync(host, AppNotifications.Operations.Notify, new JsonObject { ["title"] = Title }, session);

    private static async Task<(bool Available, bool On)> StatusAsync(AppsServer server, string host, string session, string device)
    {
        var answer = await server.NotifyAsync(host, AppNotifications.Operations.Status, Device(device), session);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK);
        var status = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
        return (status["available"]!.GetValue<bool>(), status["on"]!.GetValue<bool>());
    }

    private async Task<(AppsServer Server, string Id)> PublishedAsync(
        Func<AppsSettings, AppsSettings>? configure = null, bool shippedSender = false, Action<IServiceCollection>? services = null)
    {
        var server = await StartAsync(configure, shippedSender, services);
        var id = AppsServer.IdIn(await server.AppAsync(AppsServer.Her, "freezer", "Freezer"));
        await server.CreateAsync(AppsServer.Her, "/freezer/index.html", "<h1>Freezer</h1>");
        await server.ExecAsync(AppsServer.Her, "/freezer", "./publish");
        return (server, id);
    }

    private Task<AppsServer> StartAsync(
        Func<AppsSettings, AppsSettings>? configure = null, bool shippedSender = false, Action<IServiceCollection>? services = null)
    {
        _network.Answer("push.example.org", IPAddress.Parse("93.184.215.14"));
        return AppsServer.StartAsync(
            s => (configure ?? (x => x))(s with { WebPush = Keys() }),
            registered =>
            {
                registered.Replace(ServiceDescriptor.Singleton<IAppSignIns>(sp =>
                    _signIns = new StandInSignIns(sp.GetRequiredService<TimeProvider>())));
                registered.Replace(ServiceDescriptor.Singleton<IEgressNetwork>(_network));
                if (!shippedSender)
                {
                    registered.Replace(ServiceDescriptor.Singleton<IPushMessageSender>(_push));
                }

                services?.Invoke(registered);
            });
    }

    private static Task<HttpResponseMessage> TurnOnAsync(AppsServer server, string host, string session, string device) =>
        server.NotifyAsync(host, AppNotifications.Operations.Enable, Subscription(Endpoint(device)), session);

    private static string Endpoint(string device) => $"https://push.example.org/{device}";

    private static JsonObject Device(string device) => new() { ["endpoint"] = Endpoint(device) };

    // What a browser's push service makes: a P-256 point, uncompressed, and sixteen random bytes.
    private static JsonObject Subscription(string endpoint)
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return new JsonObject
        {
            ["endpoint"] = endpoint,
            ["p256dh"] = Point(key.ExportParameters(false).Q),
            ["auth"] = Base64Url(RandomNumberGenerator.GetBytes(16))
        };
    }

    private static WebPushConfig Keys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var made = key.ExportParameters(true);
        return new WebPushConfig
        {
            PublicKey = Point(made.Q), PrivateKey = Base64Url(made.D!), Subject = "mailto:test@example.org"
        };
    }

    private static string Point(ECPoint point) => Base64Url([0x04, .. point.X!, .. point.Y!]);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories).ToList()
            .ForEach(directory => Directory.CreateDirectory(directory.Replace(from, to)));
        Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).ToList()
            .ForEach(file => File.Copy(file, file.Replace(from, to)));
    }

    // Every line any logger wrote, its exception's words included.
    private sealed class KeptLogs : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyList<string> Lines => [.. _lines];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose() { }
    }
}