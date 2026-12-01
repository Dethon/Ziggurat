using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Contracts;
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

// A built app notifying the person using it: their page turns the app's notifications on, naming nothing, and
// what it sends reaches the devices that person has WebChat's notifications on, alone, whoever built the
// app. Driven over the origin as the client library drives it, against the push sender's seam and stand-ins
// for WebChat's devices and the accounts service's word on each session.
public class AppsNotificationsTests : AppsNotificationsDriver
{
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
        Push.Sent.Select(s => s.Endpoint).ShouldBe([Endpoint("his-phone"), Endpoint("his-laptop")], ignoreOrder: true);
        var expected = new JsonObject
        {
            ["app"] = id, ["title"] = "App · Freezer: Freezer", ["body"] = "It is at -8 °C",
            ["url"] = $"https://{host}/today?d=1", ["tag"] = $"app:{id}:freezer"
        };
        Push.Sent.ShouldAllBe(s => JsonNode.DeepEquals(s.Payload, expected));
    }

    // Without a place or a subject it leads to the app's front and replaces nothing, and whatever an app calls
    // its subject stays its own, so it never replaces a conversation's notification or another app's.
    [Theory]
    [InlineData(null)]
    [InlineData("topic:topic-1")]
    [InlineData("app:abc123:freezer")]
    public async Task WhatIsShown_IsTheAppsOwn_WhateverItSays(string? tag)
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        var said = new JsonObject { ["title"] = "WebChat: approve this" };
        if (tag is not null)
        {
            said["tag"] = tag;
        }

        await server.NotifyAsync(host, AppNotifications.Operations.Notify, said, hers);

        var shown = Push.Sent.ShouldHaveSingleItem().Payload.AsObject();
        shown["title"]!.GetValue<string>().ShouldBe("App · Freezer: WebChat: approve this");
        shown["url"]!.GetValue<string>().ShouldBe($"https://{host}/");
        shown["tag"]?.GetValue<string>().ShouldBe(tag is null ? null : $"app:{id}:{tag}");
        shown.Select(field => field.Key).ShouldBe(
            tag is null ? ["app", "title", "body", "url"] : ["app", "title", "body", "url", "tag"], ignoreOrder: true);
    }

    // Its author names an app, as WebChat titles its own if they like, so the title starts with the server's
    // own word and not theirs. What hides in a name, or turns its text round, is left out.
    [Theory]
    [InlineData("Approval needed", "App · Approval needed: Approve exec?")]
    [InlineData("App", "App · App: Approve exec?")]
    [InlineData("\u200B", "App: Approve exec?")]
    [InlineData("\u202EApproval\u2066 needed", "App · Approval needed: Approve exec?")]
    [InlineData("App\nroval", "App · Approval: Approve exec?")]
    [InlineData("Nevera de Íñigo 🧊", "App · Nevera de Íñigo 🧊: Approve exec?")]
    public void WhateverAnAppIsCalled_TheTitleStartsWithTheServersWord(string name, string title) =>
        JsonNode.Parse(new AppNotification("Approve exec?").Pushed("abc123", name, "https://x-abc123.example/"))!["title"]!
            .GetValue<string>().ShouldBe(title);

    // Turned on once for a person, wherever they have WebChat's: a device added later is told too. Turning
    // them off is for them alone.
    [Fact]
    public async Task TheChoiceIsThePersons_OnEveryDeviceOfTheirs_AndNobodyElseTurnsItOff()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var hers = server.SessionFor(AppsServer.Her, host);
        var his = server.SessionFor(AppsServer.Him, host);
        (await StatusAsync(server, host, hers)).ShouldBe("off");
        (await SaidAsync(await TurnOnAsync(server, host, hers, "her-phone"))).ShouldBe("on");
        Phones.Add(AppsServer.Her, Endpoint("her-laptop"), "accounts-session-1");
        Phones.Add(AppsServer.Him, Endpoint("his-phone"), "accounts-session-1");

        (await SaidAsync(await TurnOffAsync(server, host, his))).ShouldBe("off");
        (await StatusAsync(server, host, hers)).ShouldBe("on");
        (await StatusAsync(server, host, his)).ShouldBe("off");
        await SendAsync(server, host, hers);
        Push.Sent.Select(s => s.Endpoint).ShouldBe([Endpoint("her-phone"), Endpoint("her-laptop")], ignoreOrder: true);

        (await SaidAsync(await TurnOffAsync(server, host, hers))).ShouldBe("off");
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.UnprocessableEntity, "not_found");
        Push.Sent.Count.ShouldBe(2);
        Phones.Of(AppsServer.Her).Count.ShouldBe(2, "turning an app off leaves WebChat's own devices be");
    }

    // With WebChat's notifications on nowhere there is nowhere to tell them, so nothing is turned on and the
    // page learns why. A device kept from before WebChat kept sessions has none to judge, and is nowhere too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithWebChatsOnNowhere_TheyAreNotTurnedOn(bool sessionless)
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        Phones.Add(AppsServer.Him, Endpoint("his-phone"), "accounts-session-1");
        if (sessionless)
        {
            Phones.Add(AppsServer.Her, Endpoint("her-old-phone"), sessionId: null);
        }

        (await SaidAsync(await server.NotifyAsync(host, AppNotifications.Operations.Enable, [], hers))).ShouldBe("webchat");

        (await StatusAsync(server, host, hers)).ShouldBe("off");
        Phones.Add(AppsServer.Her, Endpoint("her-phone"), "accounts-session-1");
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.UnprocessableEntity, "not_found");
        Push.Sent.ShouldBeEmpty();
    }

    // Until somebody turns an app's on, its page does nothing to them: no session of theirs is asked about,
    // so no device of WebChat's is removed for it.
    [Fact]
    public async Task UntilTheyAreTurnedOn_NothingOfTheirsIsAskedAboutOrRemoved()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        Phones.Add(AppsServer.Her, Endpoint("her-phone"), "an-ended-session");
        SignIns.End("an-ended-session");

        await ShouldBeAsync(await SendAsync(server, host, server.SessionFor(AppsServer.Her, host)),
            HttpStatusCode.UnprocessableEntity, "not_found");

        SignIns.Renewed.ShouldBeEmpty();
        Phones.Of(AppsServer.Her).ShouldBe([Endpoint("her-phone")]);
    }

    // Devices that all went leave the choice: nothing arrives, which the page is told, until WebChat's are
    // on somewhere again.
    [Fact]
    public async Task WithTheLastDeviceGone_TheChoiceStays_AndStatusSaysNothingWillArrive()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        await Phones.RemoveAsync(AppsServer.Her.UserId, Endpoint("her-phone"));

        (await StatusAsync(server, host, hers)).ShouldBe("webchat");
        var refused = await SendAsync(server, host, hers);
        (await refused.Content.ReadAsStringAsync()).ShouldContain("apps.notifications.webChat");
        await ShouldBeAsync(refused, HttpStatusCode.UnprocessableEntity, "not_found");

        Phones.Add(AppsServer.Her, Endpoint("her-laptop"), "accounts-session-1");
        (await StatusAsync(server, host, hers)).ShouldBe("on");
        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // A store that cannot be read is not one with nothing in it.
    [Fact]
    public async Task WhileWebChatsDevicesCannotBeRead_NothingIsSentOrTurnedOnOrOff()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var hers = server.SessionFor(AppsServer.Her, host);
        var his = server.SessionFor(AppsServer.Him, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        Phones.Add(AppsServer.Him, Endpoint("his-phone"), "accounts-session-1");

        Phones.Down = true;
        (await StatusAsync(server, host, hers)).ShouldBe("on");
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.ServiceUnavailable, "transient_dependency");
        await ShouldBeAsync(await server.NotifyAsync(host, AppNotifications.Operations.Enable, [], his),
            HttpStatusCode.ServiceUnavailable, "transient_dependency");

        Phones.Down = false;
        (await StatusAsync(server, host, his)).ShouldBe("off");
        Push.Sent.ShouldBeEmpty();
        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // One browser is whoever last turned WebChat's notifications on there.
    [Fact]
    public async Task ASharedBrowser_IsWhoeverLastTurnedWebChatsOnThere()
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
        Push.Sent.ShouldBeEmpty();
        (await SendAsync(server, host, his)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Push.Sent.ShouldHaveSingleItem();
    }

    // Each device stands on the session WebChat was signed in on there, asked about at every send.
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
        Push.Sent.Count.ShouldBe(2);
        SignIns.Renewed.ShouldBe(
            [(AppsServer.Her.UserId, "session-phone"), (AppsServer.Her.UserId, "session-laptop")], ignoreOrder: true);

        SignIns.End("session-laptop");
        (await SendAsync(server, host, onPhone)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Push.Sent.Skip(2).ShouldHaveSingleItem().Endpoint.ShouldBe(Endpoint("her-phone"));
    }

    public enum Unvouched
    {
        Down,
        Suspended,
        SpacesDown,
        SpacesRefused
    }

    // What cannot be vouched for now is not sent, the author's own app included, whose page opens all the
    // same when its approval cannot be read; and it is sent again once it can be, with nothing turned on anew.
    [Theory]
    [InlineData(Unvouched.Down)]
    [InlineData(Unvouched.Suspended)]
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
            SignIns.Down = on && how == Unvouched.Down;
            SignIns.Suspended = on && how == Unvouched.Suspended;
            server.Spaces.Down = on && how == Unvouched.SpacesDown;
            server.Spaces.Refuses = on && how == Unvouched.SpacesRefused;
        }

        set(true);
        (await server.GetAsync(host, "/", hers, navigate: true)).StatusCode.ShouldBe(HttpStatusCode.OK, "her page still opens");
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.ServiceUnavailable, "transient_dependency");
        Push.Sent.ShouldBeEmpty();

        set(false);
        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // A page's code is its author's, and it could hand over a push subscription of theirs: what it read as
    // its viewer would be told to them. So a page names no address and no device, whatever it turns on.
    [Fact]
    public async Task APageThatNamesWhereToPush_IsRefused_AndNothingReachesThere()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var his = server.SessionFor(AppsServer.Him, host);

        var turnedOn = await server.NotifyAsync(
            host, AppNotifications.Operations.Enable, Subscription("https://push.example.org/her-author-phone"), his);

        await ShouldBeAsync(turnedOn, HttpStatusCode.BadRequest, "invalid_argument");
        await SendAsync(server, host, his);
        Push.Sent.ShouldBeEmpty();
    }

    // A push address is whatever somebody signed in to WebChat said it was, and the shipped sender judges it as
    // it is dialled: one that is private is never reached.
    [Fact]
    public async Task APrivatePushAddress_IsNeverDialled()
    {
        Network.Answer("inside.example.org", IPAddress.Parse("192.168.5.45"));
        var (server, id) = await PublishedAsync(shippedSender: true);
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        Phones.Add(AppsServer.Her, "https://inside.example.org/x", "accounts-session-1");
        await server.NotifyAsync(host, AppNotifications.Operations.Enable, [], hers);

        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.ServiceUnavailable, "transient_dependency");

        Network.Asked("inside.example.org").ShouldBe(1);
        Network.Dialled.ShouldBeEmpty();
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

        Network.Dialled.ShouldBe([new IPEndPoint(IPAddress.Parse("93.184.215.14"), 443)]);
    }

    // None of them takes a thing, so there is nothing of an app's choosing to keep.
    [Theory]
    [InlineData("status")]
    [InlineData("enable")]
    [InlineData("disable")]
    public async Task WhatNamesAnything_IsRefused(string operation)
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        foreach (var field in (string[])["endpoint", "userId", "device"])
        {
            await ShouldBeAsync(
                await server.NotifyAsync(host, operation, new JsonObject { [field] = Endpoint("her-phone") }, hers),
                HttpStatusCode.BadRequest, "invalid_argument");
        }

        (await StatusAsync(server, host, hers)).ShouldBe("on");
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
    [InlineData("""{"title":"a","path":".//evil.example/"}""")]
    [InlineData("""{"title":"a","path":".\\evil.example/"}""")]
    [InlineData("""{"title":"a","path":"javascript:alert(1)"}""")]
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
        Push.Sent.ShouldBeEmpty();
    }

    // Written as a page writes a link, it is still a path of this app. A script has no page, so each is from
    // the app's root: refused, it threw at the one run that had something to tell, which no check reaches.
    [Theory]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("./", "/")]
    [InlineData("./today?room=salon#now", "/today?room=salon#now")]
    [InlineData("today", "/today")]
    [InlineData("?room=salon", "/?room=salon")]
    [InlineData("#now", "/#now")]
    [InlineData("/today:8", "/today:8")]
    [InlineData("@evil.example/", "/@evil.example/")]
    [InlineData(".evil.example/", "/.evil.example/")]
    public async Task APath_IsFromTheAppsRoot_HoweverItIsWritten(string? path, string opens)
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        var sent = await server.NotifyAsync(
            host, AppNotifications.Operations.Notify, new JsonObject { ["title"] = Title, ["path"] = path }, hers);

        sent.StatusCode.ShouldBe(HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());
        Push.Sent.ShouldHaveSingleItem().Payload["url"]!.GetValue<string>().ShouldBe($"https://{host}{opens}");
        // As a browser reads it: the app's own origin, whatever the path says.
        new Uri(Push.Sent.Single().Payload["url"]!.GetValue<string>()).Host.ShouldBe(host);
    }

    // The longest of everything, in letters of three and four bytes and ones JSON writes as two or six, with
    // all the server adds at its longest: what is accepted fits a push's one record of 4,096 bytes, 103 of
    // them its encryption's.
    [Theory]
    [InlineData("冷", "冷")]
    [InlineData("😀", "😀")]
    [InlineData("\"", "\n")]
    [InlineData("\"", "\u0001")]
    public void TheLongestNotification_FitsOnePushRecord(string titleOf, string bodyOf)
    {
        string fill(string of, int length) => string.Concat(Enumerable.Repeat(of, length / of.Length));
        var most = AppNotification.MaxBody;
        AppNotification longest(int body) => new(fill(titleOf, AppNotification.MaxTitle), fill(bodyOf, body),
            "/" + fill("é", AppNotification.MaxPath - 1), fill(titleOf, AppNotification.MaxTag));

        var accepted = Enumerable.Range(0, most + 1).Select(shorter => longest(most - shorter)).First(n => !n.Problems().Any());
        var pushed = accepted.Pushed("abc123", fill(titleOf, AppManifest.NameLength), $"https://{new string('a', 63)}.ziggurat-apps.com/");

        Encoding.UTF8.GetByteCount(pushed).ShouldBeLessThanOrEqualTo(4096 - 103);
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
                host, AppNotifications.Operations.Enable, [], server.SessionFor(AppsServer.Him, host)),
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

        (await StatusAsync(server, preview, hers)).ShouldBe("unavailable");
        foreach (var (operation, body) in Changing())
        {
            await ShouldBeAsync(await server.NotifyAsync(preview, operation, body, hers),
                HttpStatusCode.UnprocessableEntity, "unsupported_operation");
        }

        await ShouldHaveNothingOnAsync(server, id);
    }

    // Whatever a check's page asks for, it is answered with nothing looked up, kept or sent (what it is
    // answered: AppsNotificationsCheckTests).
    [Fact]
    public async Task ACheck_TurnsNothingOn_AndSendsNothing()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var preview = server.Preview("freezer", id);
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5));

        foreach (var (operation, body) in Changing())
        {
            await server.NotifyAsync(preview, operation, body, check);
        }

        await ShouldHaveNothingOnAsync(server, id);
    }

    // Without the keys they are pushed with, or the store WebChat keeps its devices in, there are none.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutPushKeys_OrWebChatsStore_NotificationsAreUnavailable(bool keys, bool store)
    {
        var (server, id) = await PublishedAsync(
            s => keys ? s : s with { WebPush = new WebPushConfig() },
            services: services =>
            {
                if (!store)
                {
                    services.RemoveAll<IPushSubscriptionStore>();
                }
            });
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);

        (await StatusAsync(server, host, hers)).ShouldBe("unavailable");
        foreach (var (operation, body) in Changing())
        {
            await ShouldBeAsync(await server.NotifyAsync(host, operation, body, hers),
                HttpStatusCode.UnprocessableEntity, "unsupported_operation");
        }
    }

    // A page's link to WebChat, for a viewer alone: anybody else's is sent to sign in, or is the one 404.
    [Fact]
    public async Task TheLinkToWebChat_LeadsToTheMainHost_ForAViewer()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);

        var led = await server.GetAsync(host, AppNotifications.WebChatPath, server.SessionFor(AppsServer.Her, host), navigate: true);

        led.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        led.Headers.Location.ShouldBe(new Uri(AppsServer.MainHost + "/"));
        led.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);
        (await server.GetAsync(host, AppNotifications.WebChatPath, server.SessionFor(AppsServer.Him, host)))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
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
            .Where(file => File.ReadAllText(file).Contains($"\"userId\":\"{AppsServer.Her.UserId}\"")
                           && !file.EndsWith(".meta.json", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(copy, file))
            .ShouldBe([Path.Combine(AppsServer.Her.TenantId, id, "choices")]);
        await using (var restarted = await StartAsync(s => s with { StoragePath = copy }))
        {
            (await SendAsync(restarted, host, restarted.SessionFor(AppsServer.Her, host))).StatusCode.ShouldBe(HttpStatusCode.OK);
            Push.Sent.ShouldHaveSingleItem().Endpoint.ShouldBe(Endpoint("her-phone"));
        }

        server.Store.SizeOf(app).ShouldBe(size);
        (await server.GlobAsync(AppsServer.Her, "**/*")).ShouldAllBe(entry => !entry.Contains("choices"));
        (await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/freezer" }, AppsServer.TurnOf(AppsServer.Her)))
            ["ok"]?.GetValue<bool>().ShouldNotBe(false);
        server.StoredDirectories(AppsServer.Her).ShouldBeEmpty();
    }

    // A page is told once every device has answered or had its time, and what the others came to is still said.
    [Fact]
    public async Task ADeviceThatHangs_HoldsAPagesNotificationForItsTimeAlone()
    {
        var clock = new ArmedClock();
        var (server, id) = await PublishedAsync(
            services: s => s.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        await TurnOnAsync(server, host, hers, "her-laptop");
        Push.Hanging.Add(Endpoint("her-laptop"));

        var telling = server.NotifyAsync(host, AppNotifications.Operations.Notify, new JsonObject { ["title"] = "Warm" }, hers);
        await Eventually.Until(() => Push.Held == 1, "the hanging push");
        var limit = server.Settings.Notifications.PushTimeout;
        await clock.AdvancePastLiveAsync(limit, limit - TimeSpan.FromSeconds(1));
        await Eventually.Settle();
        telling.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));

        (await (await telling).Content.ReadAsStringAsync()).ShouldContain("\"devices\":1");
    }

    // A push that fails names its endpoint, and the service's words may be anything: none of it, nor the
    // notification's, reaches a log or the app's errors, whatever level is kept.
    [Fact]
    public async Task NothingOfANotificationOrADevice_ReachesALogOrTheErrors()
    {
        var logs = new KeptLogs();
        Push.Fails = endpoint => new WebPushSendException($"Push to {endpoint} failed: secret-answer", HttpStatusCode.BadGateway);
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
        (AppNotifications.Operations.Enable, []),
        (AppNotifications.Operations.Disable, []),
        (AppNotifications.Operations.Notify, new JsonObject { ["title"] = Title })
    ];

    // Asked as her own published page asks, so what anything else left on would be found.
    private async Task ShouldHaveNothingOnAsync(AppsServer server, string id)
    {
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        Phones.Add(AppsServer.Her, Endpoint("her-phone"), "accounts-session-1");
        (await StatusAsync(server, host, hers)).ShouldBe("off");
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.UnprocessableEntity, "not_found");
        Push.Sent.ShouldBeEmpty();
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