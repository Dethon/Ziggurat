using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Infrastructure.Clients.Push;
using McpServerApps.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// How far a built app may go on notifying somebody, and when it stops: within its limits, for as long as
// their session stands and they may open it. What only cannot be checked just now sends nothing and
// leaves everything on.
public class AppsNotificationsStopTests : AppsNotificationsDriver
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    [Fact]
    public async Task APageThatLoops_IsHeldToItsMinute_AndAnotherSessionIsNot()
    {
        await using var server = await ClockedAsync(n => n with { PerSessionPerMinute = 2 });
        var (host, hers) = await OnAsync(server);
        var another = server.SessionFor(AppsServer.Her, host);

        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var third = await SendAsync(server, host, hers);

        (await third.Content.ReadAsStringAsync()).ShouldContain("2 notifications a minute");
        await ShouldBeAsync(third, HttpStatusCode.TooManyRequests, "rate_limited");
        Push.Sent.Count.ShouldBe(2);
        (await SendAsync(server, host, another)).StatusCode.ShouldBe(HttpStatusCode.OK);
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // A person's day with one app, whatever they turn off and on, across a restart, and nobody else's.
    [Fact]
    public async Task AnAppsDayWithOnePerson_IsItsOwn_AndOutlivesTurningThemOffAndOn_AndARestart()
    {
        await using var server = await ClockedAsync(n => n with { PerViewerPerDay = 2 });
        var (host, hers) = await OnAsync(server);
        server.Spaces.Share(AppsServer.Her.TenantId, AppOrigin.Parse(host, AppsServer.AppsDomain)!.Id);
        var his = server.SessionFor(AppsServer.Him, host);
        await TurnOnAsync(server, host, his, "his-phone");
        await SendAsync(server, host, hers);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await SendAsync(server, host, hers);

        var third = await SendAsync(server, host, hers);

        var body = JsonNode.Parse(await third.Content.ReadAsStringAsync())!;
        body["message"]!.GetValue<string>().ShouldContain("2 notifications");
        DateTimeOffset.Parse(body["freesAt"]!.GetValue<string>())
            .ShouldBe(_clock.GetUtcNow() + TimeSpan.FromDays(1) - TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1));
        await ShouldBeAsync(third, HttpStatusCode.TooManyRequests, "quota_exceeded");
        await TurnOffAsync(server, host, hers);
        await TurnOnAsync(server, host, hers, "her-phone");
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.TooManyRequests, "quota_exceeded");
        (await SendAsync(server, host, his)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Push.Sent.Count.ShouldBe(3);

        var copy = Path.Combine(Path.GetTempPath(), "apps-tests", Guid.NewGuid().ToString("N"));
        CopyDirectory(server.Settings.StoragePath, copy);
        await using var restarted = await ClockedAsync(n => n with { PerViewerPerDay = 2 }, s => s with { StoragePath = copy }, publish: false);
        var afterwards = restarted.SessionFor(AppsServer.Her, host);
        await ShouldBeAsync(await SendAsync(restarted, host, afterwards), HttpStatusCode.TooManyRequests, "quota_exceeded");
        _clock.Advance(TimeSpan.FromDays(1));
        (await SendAsync(restarted, host, restarted.SessionFor(AppsServer.Her, host))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // What the server did not accept costs nothing; what it did counts, though no device took it, or an
    // app could try its push service without end.
    [Fact]
    public async Task OnlyAnAcceptedNotification_Counts_AndItFailsWhenNoDeviceTookIt()
    {
        await using var server = await ClockedAsync(n => n with { PerViewerPerDay = 1 });
        var host = await PublishAsync(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.UnprocessableEntity, "not_found");
        await TurnOnAsync(server, host, hers, "her-phone");
        await ShouldBeAsync(
            await server.NotifyAsync(host, AppNotifications.Operations.Notify, new JsonObject { ["title"] = "" }, hers),
            HttpStatusCode.BadRequest, "invalid_argument");
        SignIns.Down = true;
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.ServiceUnavailable, "transient_dependency");
        SignIns.Down = false;

        Push.Fails = _ => new WebPushSendException("busy", HttpStatusCode.TooManyRequests);
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.ServiceUnavailable, "transient_dependency");

        Push.Fails = null;
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.TooManyRequests, "quota_exceeded");
        Push.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task SendsTogether_TakeTheLastOfTheDayOnce()
    {
        await using var server = await ClockedAsync(n => n with { PerViewerPerDay = 3, PerSessionPerMinute = 100 });
        var (host, hers) = await OnAsync(server);

        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => SendAsync(server, host, hers)));

        answers.Count(a => a.StatusCode == HttpStatusCode.OK).ShouldBe(3);
        Push.Sent.Count.ShouldBe(3);
    }

    // A session that ended, or that now names somebody else, takes its own devices out of WebChat's and no others,
    // as WebChat itself would, and the app's notifications stay on.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeviceWhoseSessionNoLongerStands_IsForgotten_AndTheOthersStillHear(bool ended)
    {
        await using var server = await ClockedAsync();
        var host = await PublishAsync(server);
        var onPhone = server.SessionFor(AppsServer.Her, host, "session-phone");
        var onLaptop = server.SessionFor(AppsServer.Her, host, "session-laptop");
        await TurnOnAsync(server, host, onPhone, "her-phone");
        await TurnOnAsync(server, host, onLaptop, "her-laptop");
        if (ended)
        {
            SignIns.End("session-laptop");
        }
        else
        {
            SignIns.GiveTo("session-laptop", AppsServer.Him);
        }

        (await SendAsync(server, host, onPhone)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Push.Sent.ShouldHaveSingleItem().Endpoint.ShouldBe(Endpoint("her-phone"));
        Phones.Of(AppsServer.Her).ShouldBe([Endpoint("her-phone")]);
        (await StatusAsync(server, host, onPhone)).ShouldBe("on");
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task ADeviceThePushServiceSaysIsGone_IsForgotten_AndOneItOnlyRefusedIsNot(HttpStatusCode status, bool forgotten)
    {
        await using var server = await ClockedAsync();
        var (host, hers) = await OnAsync(server);
        await TurnOnAsync(server, host, hers, "her-laptop");
        Push.Fails = endpoint => endpoint == Endpoint("her-phone") ? new WebPushSendException("refused", status) : null;

        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Phones.Of(AppsServer.Her).Contains(Endpoint("her-phone")).ShouldBe(!forgotten);
        Phones.Of(AppsServer.Her).ShouldContain(Endpoint("her-laptop"));
        (await StatusAsync(server, host, hers)).ShouldBe("on");
    }

    public enum Taken
    {
        TurnedOff,
        DeviceRemoved,
        DeviceSomebodyElses,
        DeviceOnANewSession,
        DevicesUnreadable
    }

    // Judging takes its time, so who and where are asked again after it: what was turned off, removed or
    // taken over meanwhile is not told, and neither is one on a session nobody judged. Another device still is.
    [Theory]
    [InlineData(Taken.TurnedOff, 0)]
    [InlineData(Taken.DeviceRemoved, 1)]
    [InlineData(Taken.DeviceSomebodyElses, 1)]
    [InlineData(Taken.DeviceOnANewSession, 1)]
    [InlineData(Taken.DevicesUnreadable, 0)]
    public async Task WhatIsTurnedOffOrTakenWhileASendIsJudged_IsNotTold(Taken what, int told)
    {
        await using var server = await ClockedAsync();
        var (host, hers) = await OnAsync(server);
        await TurnOnAsync(server, host, hers, "her-laptop");
        SignIns.Renewing = async () =>
        {
            switch (what)
            {
                case Taken.TurnedOff:
                    await TurnOffAsync(server, host, hers);
                    break;
                case Taken.DeviceRemoved:
                    await Phones.RemoveAsync(AppsServer.Her.UserId, Endpoint("her-phone"));
                    break;
                case Taken.DeviceSomebodyElses:
                    Phones.Add(AppsServer.Him, Endpoint("her-phone"), "his-session");
                    break;
                case Taken.DeviceOnANewSession:
                    Phones.Add(AppsServer.Her, Endpoint("her-phone"), "a-newer-session");
                    break;
                case Taken.DevicesUnreadable:
                    Phones.Down = true;
                    break;
            }
        };

        await SendAsync(server, host, hers);

        Push.Sent.Select(s => s.Endpoint).ShouldBe(Enumerable.Repeat(Endpoint("her-laptop"), told));
        Phones.Down = false;
        (await StatusAsync(server, host, hers)).ShouldBe(what == Taken.TurnedOff ? "off" : "on");
    }

    // Its session was over when it was judged, and WebChat was signed in to there again before all the others
    // were: it is another device now, and the one judged is gone.
    [Fact]
    public async Task ADeviceAddedAgainWhileASendIsJudged_IsNotRemovedForItsOldSession()
    {
        await using var server = await ClockedAsync();
        var host = await PublishAsync(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-laptop");
        Phones.Add(AppsServer.Her, Endpoint("her-phone"), "an-ended-session");
        SignIns.End("an-ended-session");
        SignIns.Renewing = () =>
        {
            Phones.Add(AppsServer.Her, Endpoint("her-phone"), "a-newer-session");
            return Task.CompletedTask;
        };

        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);

        Phones.Of(AppsServer.Her).ShouldBe([Endpoint("her-laptop"), Endpoint("her-phone")], ignoreOrder: true);
        Push.Sent.ShouldHaveSingleItem().Endpoint.ShouldBe(Endpoint("her-laptop"));
    }

    public enum Meanwhile
    {
        Unshared,
        SessionEnded,
        FeatureOff,
        FeatureUnreadable,
        FeatureRefused,
        FeatureTimedOut,
        SpacesUnreadable,
        SpacesRefused,
        Suspended,
        NothingServed
    }

    // Asked for while all was well, and changed while it was being judged: nothing leaves. Only losing the
    // app turns its notifications off, and only a session that ended takes its device; a feature off for now, a read that failed or was refused, and
    // an app that serves nothing just now (as after a rollback that cannot read its manifest) do neither.
    [Theory]
    [InlineData(Meanwhile.Unshared, "off")]
    [InlineData(Meanwhile.SessionEnded, "webchat")]
    [InlineData(Meanwhile.FeatureOff, "on")]
    [InlineData(Meanwhile.FeatureUnreadable, "on")]
    [InlineData(Meanwhile.FeatureRefused, "on")]
    [InlineData(Meanwhile.FeatureTimedOut, "on")]
    [InlineData(Meanwhile.SpacesUnreadable, "on")]
    [InlineData(Meanwhile.SpacesRefused, "on")]
    [InlineData(Meanwhile.Suspended, "on")]
    [InlineData(Meanwhile.NothingServed, "on")]
    public async Task WhatChangesWhileASendIsJudged_SendsNothing_AndOnlyWhatEndedEndsAnything(Meanwhile what, string stands)
    {
        var stillOn = stands == "on";
        await using var server = await ClockedAsync();
        var host = await PublishAsync(server);
        var id = AppOrigin.Parse(host, AppsServer.AppsDomain)!.Id;
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var his = server.SessionFor(AppsServer.Him, host);
        await TurnOnAsync(server, host, his, "his-phone");
        var app = (await server.Store.FindAsync(id, CancellationToken.None)).ShouldNotBeNull();
        var judged = 0;
        SignIns.Renewing = async () =>
        {
            judged++;
            await SetAsync(server, app, what, true);
        };

        // What has ended leaves nobody to tell, or nowhere; anything else is for now, and never an answer of no shape.
        await ShouldBeAsync(await SendAsync(server, host, his),
            stillOn ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.UnprocessableEntity,
            stillOn ? "transient_dependency" : "not_found");

        judged.ShouldBe(1, "it changed once the send was asked for");
        Push.Sent.ShouldBeEmpty();
        SignIns.Renewing = null;
        await SetAsync(server, app, what, false);
        (await StatusAsync(server, host, his)).ShouldBe(stands);
        Phones.Of(AppsServer.Him).Count.ShouldBe(stands == "webchat" ? 0 : 1);
        if (stillOn)
        {
            (await SendAsync(server, host, his)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    // A member's own page cannot be opened while the sharing is in doubt, and nothing is turned off by that.
    [Theory]
    [InlineData(Meanwhile.SpacesUnreadable, HttpStatusCode.ServiceUnavailable)]
    [InlineData(Meanwhile.SpacesRefused, HttpStatusCode.NotFound)]
    public async Task AMembersPageInDoubt_TurnsNothingOff(Meanwhile what, HttpStatusCode meanwhile)
    {
        await using var server = await ClockedAsync();
        var host = await PublishAsync(server);
        var id = AppOrigin.Parse(host, AppsServer.AppsDomain)!.Id;
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var his = server.SessionFor(AppsServer.Him, host);
        await TurnOnAsync(server, host, his, "his-phone");
        var app = (await server.Store.FindAsync(id, CancellationToken.None)).ShouldNotBeNull();

        await SetAsync(server, app, what, true);
        (await SendAsync(server, host, his)).StatusCode.ShouldBe(meanwhile);
        await SetAsync(server, app, what, false);

        Push.Sent.ShouldBeEmpty();
        (await StatusAsync(server, host, his)).ShouldBe("on");
    }

    // With the feature off the author's page still opens, as today, and tells nobody anything.
    [Fact]
    public async Task WithTheFeatureOff_ThePageStillOpens_AndNothingIsSentOrTurnedOff()
    {
        await using var server = await ClockedAsync();
        var (host, hers) = await OnAsync(server);
        server.Feature.On = false;

        (await server.GetAsync(host, "/", hers, navigate: true)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.ServiceUnavailable, "transient_dependency");

        Push.Sent.ShouldBeEmpty();
        server.Feature.On = true;
        (await SendAsync(server, host, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private async Task SetAsync(AppsServer server, global::McpServerApps.Store.BuiltApp app, Meanwhile what, bool on)
    {
        switch (what)
        {
            case Meanwhile.Unshared when on:
                server.Spaces.Unshare(AppsServer.Her.TenantId);
                break;
            case Meanwhile.Unshared:
                server.Spaces.Share(AppsServer.Her.TenantId, app.Id);
                break;
            case Meanwhile.SessionEnded when on:
                SignIns.End("accounts-session-1");
                break;
            case Meanwhile.SessionEnded:
                SignIns.Restore("accounts-session-1");
                break;
            case Meanwhile.FeatureOff:
                server.Feature.On = !on;
                break;
            case Meanwhile.FeatureUnreadable:
                server.Feature.Down = on;
                break;
            case Meanwhile.FeatureRefused:
                server.Feature.Refuses = on;
                break;
            case Meanwhile.FeatureTimedOut:
                server.Feature.TimesOut = on;
                break;
            case Meanwhile.SpacesUnreadable:
                server.Spaces.Down = on;
                break;
            case Meanwhile.SpacesRefused:
                server.Spaces.Refuses = on;
                break;
            case Meanwhile.Suspended:
                SignIns.Suspended = on;
                break;
            case Meanwhile.NothingServed:
                await server.Store.SaveAsync(on ? app with { PublishedCommit = null } : app, CancellationToken.None);
                break;
        }
    }

    private async Task<(string Host, string Session)> OnAsync(AppsServer server)
    {
        var host = await PublishAsync(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        (await TurnOnAsync(server, host, hers, "her-phone")).StatusCode.ShouldBe(HttpStatusCode.OK);
        return (host, hers);
    }

    private static async Task<string> PublishAsync(AppsServer server)
    {
        var id = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single().Id;
        return server.Published("freezer", id);
    }

    private async Task<AppsServer> ClockedAsync(
        Func<AppNotificationSettings, AppNotificationSettings>? limits = null, Func<AppsSettings, AppsSettings>? configure = null,
        bool publish = true)
    {
        AppsSettings configured(AppsSettings s) =>
            (configure ?? (x => x))(s with { Notifications = (limits ?? (n => n))(s.Notifications) });
        void clocked(IServiceCollection services) => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
        return publish
            ? (await PublishedAsync(configured, services: clocked)).Server
            : await StartAsync(configured, services: clocked);
    }
}