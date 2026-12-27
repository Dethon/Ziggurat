using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Household;
using Domain.DTOs.Voice;
using Domain.Exceptions;
using Domain.Security.Signing;
using Domain.Tools;
using Domain.Tools.Timers.Vfs;
using Infrastructure.Timers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Unit.Domain.Tools.Satellites;

namespace Tests.Unit.Domain.Timers.Vfs;

public class TimerFileSystemJourneyTests
{
    private static readonly TimeZoneInfo _madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");

    private sealed class FakeDismisser : IAlertDismisser
    {
        public List<DismissedAlert> Ringing { get; } = [];
        public Task<IReadOnlyList<DismissedAlert>> DismissAllAsync(CancellationToken ct)
        {
            var result = Ringing.ToList();
            Ringing.Clear();
            return Task.FromResult<IReadOnlyList<DismissedAlert>>(result);
        }
    }

    private sealed class FailingDismisser(Exception failure) : IAlertDismisser
    {
        public static FailingDismisser Away() => new(new VoiceHubUnavailableException("connection refused"));

        public static FailingDismisser Answering(int status) =>
            new(new VoiceHubRejectedException(status, $"The voice hub answered {status}."));

        public Task<IReadOnlyList<DismissedAlert>> DismissAllAsync(CancellationToken ct) => throw failure;
    }

    private static FakeSatellites Kitchen() => new(new SatelliteDescriptor("kitchen-01", "Kitchen"));

    private sealed class NoAnnouncer : IInsistentAnnouncer
    {
        public Task<AnnounceResponse> StartAsync(AnnounceRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("the mount never rings; the fire loop does");
    }

    // Each household's own voice server, as the relay reaches it by naming the household; one not
    // listed is a household whose voice server is not connected.
    private sealed class FakeVoices : IHouseholdVoices
    {
        public Dictionary<string, (IAlertDismisser Dismisser, ISatelliteCatalog Satellites)> Households { get; } = [];

        public HouseholdVoice For(string tenantId) =>
            Households.TryGetValue(tenantId, out var voice)
                ? new HouseholdVoice(new NoAnnouncer(), voice.Dismisser, voice.Satellites)
                : new HouseholdVoice(new NoAnnouncer(), FailingDismisser.Away(), FakeSatellites.Away());
    }

    // What rings on people's channels, as the agent holds it.
    private sealed class FakeChannels : IChannelAlertDismisser
    {
        public List<ChannelAlertNotification> Ringing { get; } = [];

        public bool Away { get; set; }

        public void Ring(Account person, string text, AnnounceKind kind) => Ringing.Add(new ChannelAlertNotification
        {
            AlertId = ChannelAlertNotification.NewId(),
            TenantId = person.TenantId,
            People = [person],
            Text = text,
            Kind = kind,
            EndsAt = DateTimeOffset.MaxValue,
            ChannelsFrom = DateTimeOffset.MinValue
        });

        public Task<IReadOnlyList<DismissedAlert>?> DismissAsync(AlertDismissal asked, CancellationToken ct)
        {
            if (Away)
            {
                return Task.FromResult<IReadOnlyList<DismissedAlert>?>(null);
            }

            var stopped = Ringing.Where(asked.MayStop).ToList();
            stopped.ForEach(alert => Ringing.Remove(alert));
            return Task.FromResult<IReadOnlyList<DismissedAlert>?>(
                [.. stopped.Select(alert => new DismissedAlert(alert.Text, alert.Kind))]);
        }
    }

    private const string Home = "0a1b";
    private const string Neighbours = "0c2d";
    private static readonly Account _fran = new(Home, "f1");
    private static readonly Account _ana = new(Neighbours, "a1");

    // A call as the registrar hands it to the mount: the token's identity and the token's principal.
    private static FileSystemCaller PersonOf(Account account) =>
        new(new ConversationContext("jonas", "conv-1", account.UserId, new ReplyTarget("signalr", "conv-1"),
            Principal: new Principal("signalr", account.UserId, account),
            Identity: IdentityClaims.Person(account.UserId, account.TenantId, "signalr", [])), null);

    private static FileSystemCaller GuestOf(string household) =>
        new(new ConversationContext("nabu", "conv-2", "household", new ReplyTarget("voice", "conv-2"),
            Principal: new Principal("voice", IdentityClaims.GuestSubject),
            Identity: IdentityClaims.Guest(household, "voice")), null);

    private sealed record Mount(
        TimerFileSystem Server, InMemoryTimerStore Store, FakeTimeProvider Time, FakeVoices Voices, FakeChannels Channels)
    {
        public TimerFileSystem As(FileSystemCaller caller) => (TimerFileSystem)Server.For(caller);
    }

    private static Mount BuildMount()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 7, 2, 10, 0, 0, TimeSpan.Zero));
        time.SetLocalTimeZone(_madrid);
        var store = new InMemoryTimerStore();
        var voices = new FakeVoices();
        voices.Households[Home] = (new FakeDismisser(), Kitchen());
        voices.Households[Neighbours] = (new FakeDismisser(), Kitchen());
        var channels = new FakeChannels();
        return new Mount(new TimerFileSystem(store, time, voices, channels), store, time, voices, channels);
    }

    // Fran's view of the mount, which is what every journey below drives unless it says otherwise.
    private static (TimerFileSystem Fs, InMemoryTimerStore Store, FakeTimeProvider Time, FakeDismisser Dismisser) Build()
    {
        var mount = BuildMount();
        return (mount.As(PersonOf(_fran)), mount.Store, mount.Time, (FakeDismisser)mount.Voices.Households[Home].Dismisser);
    }

    private const string PastaSpec = """
        {"durationSeconds": 300, "text": "pasta is ready", "target": {"room": "Kitchen"}}
        """;

    // A timer directory holds one writable file, so a body written to /<id> can only mean it —
    // the same leniency the schedules mount has, for the same reason: the refusal only bought the
    // same call with the file name on.
    [Fact]
    public async Task Create_AtTheTimerDirectory_IsTheTimerFile()
    {
        var (fs, store, _, _) = Build();

        var created = await fs.CreateAsync("/pasta", PastaSpec, false, true, CancellationToken.None);

        created.ShouldBeOfType<FsResult<FsCreateResult>.Ok>().Value.FilePath.ShouldEndWith("/pasta/timer.json");
        (await store.GetAsync(Home, "pasta", CancellationToken.None)).ShouldNotBeNull();
    }

    // A household away from the server's zone reads when its timer fires on its own clock: the call's
    // household names its zone, as the schedules mount reads its schedules in it.
    [Fact]
    public async Task AStatus_ShowsWhenTheTimerFires_InTheCallingHouseholdsZone()
    {
        var mount = BuildMount();
        var fs = mount.As(PersonOf(_fran) with { Household = new ZonedHousehold(Home, "America/New_York") });
        await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);

        var status = (await fs.ReadAsync("/pasta/status.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value;

        status.Content.ShouldContain("-04:00"); // EDT on 2 July, not Madrid's +02:00
    }

    // The time a new timer rings is the mount's to say, on the household's wall clock with no offset to
    // add, so a reply that states it reads it rather than working it out: a model that had worked out
    // 17:07:48 in its reasoning still answered "sonará a las 19:07".
    [Fact]
    public async Task Creating_SaysWhenTheTimerRings_OnTheHouseholdsWallClock()
    {
        var mount = BuildMount();
        var fs = mount.As(PersonOf(_fran) with { Household = new ZonedHousehold(Home, "America/New_York") });

        var created = (await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Ok>().Value;

        // 10:00 UTC on 2 July is 06:00 in New York (EDT); five minutes on.
        created.Note.ShouldBe("It rings at 06:05:00, the household's time (America/New_York), in 300 seconds.");
    }

    // The answer names the household's zone, so a call that cannot read it fails; a timer armed by then would
    // ring all the same, and asking again, as such a failure says to, would be told it exists already.
    [Fact]
    public async Task ATimerWhoseHouseholdsZoneCannotBeRead_IsNotArmed()
    {
        var mount = BuildMount();
        var household = new ZonedHousehold(Home, "America/New_York") { Failure = AccountsAway.Failure() };
        var fs = mount.As(PersonOf(_fran) with { Household = household });

        await Should.ThrowAsync<AccountsUnavailableException>(
            () => fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None));
        var armed = await mount.Store.GetAsync(Home, "pasta", CancellationToken.None);
        household.Failure = null;
        var again = await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);

        armed.ShouldBeNull();
        again.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
    }

    private sealed class ZonedHousehold(string id, string zone) : ICallHousehold
    {
        public string Id => id;

        public Exception? Failure { get; set; }

        public Task<HouseholdSettings> SettingsAsync(CancellationToken ct) =>
            Failure is { } failure
                ? Task.FromException<HouseholdSettings>(failure)
                : Task.FromResult(new HouseholdSettings { Name = "Casa", TimeZone = zone });

        public Task<IdealistaKeys?> IdealistaKeysAsync(CancellationToken ct) => Task.FromResult<IdealistaKeys?>(null);

        public Task<BraveSearchKey?> BraveSearchKeyAsync(CancellationToken ct) => Task.FromResult<BraveSearchKey?>(null);

        public Task<HouseholdAgentNames> AgentNamesAsync(CancellationToken ct) =>
            Task.FromResult(new HouseholdAgentNames(null, []));

        public Task<SpacesSection> SpacesAsync(CancellationToken ct) => Task.FromResult(new SpacesSection());

        public Task<AppAsksSection> AppAsksAsync(CancellationToken ct) => Task.FromResult(new AppAsksSection());

        public Task<AppStorageSection> AppStorageAsync(CancellationToken ct) => Task.FromResult(new AppStorageSection());

        public Task<AppsFeature> AppsFeatureAsync(CancellationToken ct) => Task.FromResult(new AppsFeature(true));

        public Task<HouseholdSugaryPeople> SugaryPeopleAsync(CancellationToken ct) =>
            Task.FromResult(new HouseholdSugaryPeople([]));
    }

    [Fact]
    public async Task CreateReadStatusCancel_FullJourney()
    {
        var (fs, _, time, _) = Build();

        var created = await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);
        created.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();

        var glob = (await fs.GlobAsync("/", "**", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;
        glob.Entries.ShouldBe(["/dismiss", "/pasta/", "/pasta/status.json", "/pasta/timer.json", "/satellites.json"]);
        glob.Executables.ShouldBe(["/dismiss"]);

        var spec = (await fs.ReadAsync("/pasta/timer.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value;
        spec.Content.ShouldContain("\"durationSeconds\": 300");
        spec.Content.ShouldContain("pasta is ready");

        time.Advance(TimeSpan.FromSeconds(100));
        var status = (await fs.ReadAsync("/pasta/status.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value;
        status.Content.ShouldContain("\"remainingSeconds\": 200");
        status.Content.ShouldContain("+02:00"); // firesAt rendered in the operating zone (CEST)

        var deleted = await fs.DeleteAsync("/pasta", CancellationToken.None);
        deleted.ShouldBeOfType<FsResult<FsRemoveResult>.Ok>();
        (await fs.ReadAsync("/pasta/timer.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Err>();
    }

    [Fact]
    public async Task Create_InvalidDuration_IsRejected()
    {
        var (fs, _, _, _) = Build();

        var result = await fs.CreateAsync(
            "/bad/timer.json", """{"durationSeconds": 0, "target": {"room": "Kitchen"}}""", false, true, CancellationToken.None);

        var err = result.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
        err.Error.Message.ShouldContain("durationSeconds");
    }

    [Fact]
    public async Task Create_DurationAboveCeiling_IsRejectedTowardAlarmsCalendar()
    {
        var (fs, _, _, _) = Build();

        var result = await fs.CreateAsync(
            "/roast/timer.json",
            """{"durationSeconds": 14401, "target": {"room": "Kitchen"}}""",
            false, true, CancellationToken.None);

        var err = result.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
        err.Error.Message.ShouldContain("4 hours");
        err.Error.Message.ShouldContain("alarms calendar");
    }

    [Fact]
    public async Task Create_DurationAtCeiling_IsAccepted()
    {
        var (fs, _, _, _) = Build();

        var result = await fs.CreateAsync(
            "/roast/timer.json",
            """{"durationSeconds": 14400, "target": {"room": "Kitchen"}}""",
            false, true, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
    }

    // With no satellite named, a timer rings on its owner's channels — their chat client and their
    // Telegram — which is how a household with no satellites has timers at all.
    [Fact]
    public async Task Create_WithNoTarget_ArmsATimerThatRingsOnItsOwnersChannels()
    {
        var (fs, store, _, _) = Build();

        var result = await fs.CreateAsync(
            "/pasta/timer.json", """{"durationSeconds": 60, "text": "pasta is ready"}""", false, true, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
        var armed = (await store.GetAsync(Home, "pasta", CancellationToken.None)).ShouldNotBeNull();
        armed.Target.ShouldBeNull();
        armed.Owner.ShouldBe(_fran);
        armed.AgentId.ShouldBe("jonas");
    }

    // The household's guest has no channels of its own to ring on, so its timer needs a satellite.
    [Fact]
    public async Task Create_WithNoTarget_ForTheHouseholdsGuest_IsRefused()
    {
        var mount = BuildMount();

        var result = await mount.As(GuestOf(Home)).CreateAsync(
            "/pasta/timer.json", """{"durationSeconds": 60}""", false, true, CancellationToken.None);

        var err = result.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
        err.Error.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        err.Error.Message.ShouldContain("target");
        (await mount.Store.ListAsync(Home, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Create_ForTheHouseholdsGuest_RingsOnItsHouseholdsSatellite()
    {
        var mount = BuildMount();

        var result = await mount.As(GuestOf(Home)).CreateAsync(
            "/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
        var armed = (await mount.Store.GetAsync(Home, "pasta", CancellationToken.None)).ShouldNotBeNull();
        armed.Owner.ShouldBeNull();
        armed.Target.ShouldNotBeNull().Room.ShouldBe("Kitchen");
    }

    // A timer is its household's: another household's view does not list it, read it, find it or
    // cancel it, even with the very same id in its hand.
    [Fact]
    public async Task ATimer_IsListedReadAndCancelledOnlyByItsHousehold()
    {
        var mount = BuildMount();
        var fran = mount.As(PersonOf(_fran));
        var ana = mount.As(PersonOf(_ana));
        (await fran.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Ok>();

        (await ana.GlobAsync("/", "**", CancellationToken.None)).ShouldBeOfType<FsResult<FsGlobResult>.Ok>()
            .Value.Entries.ShouldBe(["/dismiss", "/satellites.json"]);
        (await ana.ReadAsync("/pasta/timer.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        (await ana.SearchAsync("pasta", false, null, null, null, 10, 0, VfsTextSearchOutputMode.Content,
            CancellationToken.None)).ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value.TotalMatches.ShouldBe(0);
        (await ana.DeleteAsync("/pasta", CancellationToken.None)).ShouldBeOfType<FsResult<FsRemoveResult>.Err>();
        (await mount.Store.GetAsync(Home, "pasta", CancellationToken.None)).ShouldNotBeNull();
    }

    // Ids are the model's to choose, so two households' "pasta" is the ordinary case, not a clash.
    [Fact]
    public async Task TwoHouseholds_EachArmATimerOfTheSameId()
    {
        var mount = BuildMount();
        var fran = mount.As(PersonOf(_fran));
        var ana = mount.As(PersonOf(_ana));

        (await fran.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
        (await ana.CreateAsync("/pasta/timer.json", PastaSpec.Replace("300", "600"), false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Ok>();

        (await fran.ReadAsync("/pasta/status.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content.ShouldContain("\"remainingSeconds\": 300");
        (await ana.ReadAsync("/pasta/status.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content.ShouldContain("\"remainingSeconds\": 600");
    }

    // A call the agent signed for nobody has no household, so there are no timers for it to see or
    // set: it is refused rather than shown somebody's.
    [Fact]
    public async Task ACallActingForNobody_IsRefused()
    {
        var mount = BuildMount();

        (await mount.Server.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        (await mount.Server.GlobAsync("/", "**", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        (await mount.Server.ExecAsync("/", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        (await mount.Store.ListAsync(Home, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Exec_Dismiss_SilencesOnlyTheCallersHousehold()
    {
        var mount = BuildMount();
        var homeRinging = (FakeDismisser)mount.Voices.Households[Home].Dismisser;
        var neighboursRinging = (FakeDismisser)mount.Voices.Households[Neighbours].Dismisser;
        homeRinging.Ringing.Add(new DismissedAlert("pasta", AnnounceKind.Timer));
        neighboursRinging.Ringing.Add(new DismissedAlert("tea", AnnounceKind.Timer));
        mount.Channels.Ring(_ana, "bread", AnnounceKind.Timer);

        var result = (await mount.As(PersonOf(_fran)).ExecAsync("/", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.Stdout.ShouldContain("timer \"pasta\"");
        result.Stdout.ShouldNotContain("tea");
        result.Stdout.ShouldNotContain("bread");
        neighboursRinging.Ringing.ShouldHaveSingleItem();
        mount.Channels.Ringing.ShouldHaveSingleItem();
    }

    // What rings on people's channels is stopped by the same ./dismiss as a satellite's ring: one call
    // silences everything that is the caller's to stop, wherever it rings.
    [Fact]
    public async Task Exec_Dismiss_StopsWhatThePersonHasRingingOnChannels()
    {
        var mount = BuildMount();
        mount.Channels.Ring(_fran, "bread is ready", AnnounceKind.Timer);

        var result = (await mount.As(PersonOf(_fran)).ExecAsync("/", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.Stdout.ShouldContain("timer \"bread is ready\"");
        mount.Channels.Ringing.ShouldBeEmpty();
    }

    // Stopped on the channels while the satellites could not be reached is half the task, and an alarm that never got
    // past them may be ringing there: the answer says what was stopped, that they ring on, and what to do about it. A
    // household with no voice server is answered the same, so it is told that it has nothing more to silence.
    [Theory]
    [InlineData(null, "voice hub is unreachable", "Run it again", "no satellites has nothing more to silence")]
    [InlineData(500, "voice hub answered 500", "Run it again", "in a moment")]
    [InlineData(401, "voice hub answered 401", "deployment's to fix", "refused until it is")]
    public async Task Exec_Dismiss_WithTheSatellitesOutOfReach_SaysWhatItStoppedAndThatTheyRingOn(
        int? status, string why, string advice, string more)
    {
        var mount = BuildMount();
        mount.Voices.Households[Home] = (status is { } answered ? FailingDismisser.Answering(answered) : FailingDismisser.Away(), Kitchen());
        mount.Channels.Ring(_fran, "Glucose is low", AnnounceKind.Alarm);

        var result = (await mount.As(PersonOf(_fran)).ExecAsync("/", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.ExitCode.ShouldBe(0);
        result.Stdout.ShouldContain("dismissed alarm \"Glucose is low\" on chat clients and Telegram");
        result.Stdout.ShouldContain(why);
        result.Stdout.ShouldContain("what rings on a satellite rings on");
        result.Stdout.ShouldContain(advice);
        result.Stdout.ShouldContain(more);
        result.Stdout.ShouldNotContain("nothing further to do");
        mount.Channels.Ringing.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(401, ToolError.Codes.Authentication, "deployment's to fix")]
    [InlineData(500, ToolError.Codes.TransientDependency, "again")]
    public async Task Exec_Dismiss_WithTheVoiceServerRefusing_SaysNothingOnASatelliteWasSilenced(int status, string code, string advice)
    {
        var mount = BuildMount();
        mount.Voices.Households[Home] = (FailingDismisser.Answering(status), Kitchen());

        var error = (await mount.As(PersonOf(_fran)).ExecAsync("/", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Err>().Error;

        error.ErrorCode.ShouldBe(code);
        error.Message.ShouldContain(status.ToString());
        error.Message.ShouldContain("nothing ringing on a satellite was dismissed");
        error.Hint.ShouldNotBeNull().ShouldContain(advice);
    }

    // A timer is the household's wherever it rings: another at home stops it on its owner's channels, and so does
    // whoever speaks at a satellite unknown.
    [Fact]
    public async Task Exec_Dismiss_ByAnybodyAtHome_StopsATimerOnItsOwnersChannels()
    {
        var mount = BuildMount();
        var laura = PersonOf(new Account(Home, "l1"));

        mount.Channels.Ring(_fran, "bread is ready", AnnounceKind.Timer);
        (await DismissAsync(mount, laura)).ShouldContain("dismissed timer \"bread is ready\"");
        mount.Channels.Ring(_fran, "tea is ready", AnnounceKind.Timer);
        (await DismissAsync(mount, GuestOf(Home))).ShouldContain("dismissed timer \"tea is ready\"");

        mount.Channels.Ringing.ShouldBeEmpty();
    }

    // An alarm on somebody's channels is theirs: nobody else at home stops it there, and none of them is told it
    // rings. What they are told is the same whether one does or not.
    [Fact]
    public async Task Exec_Dismiss_BySomebodyElseAtHome_LeavesAPersonsAlarmAlone_AndTellsNothingOfIt()
    {
        var mount = BuildMount();
        var laura = PersonOf(new Account(Home, "l1"));
        var (quietForLaura, quietForAGuest) = (await DismissAsync(mount, laura), await DismissAsync(mount, GuestOf(Home)));
        mount.Channels.Ring(_fran, "Glucose is low", AnnounceKind.Alarm);

        (await DismissAsync(mount, laura)).ShouldBe(quietForLaura);
        (await DismissAsync(mount, GuestOf(Home))).ShouldBe(quietForAGuest);

        mount.Channels.Ringing.ShouldHaveSingleItem();
        quietForLaura.ShouldContain("nothing is ringing on a satellite");
        quietForLaura.ShouldContain("neither a timer of the household's nor an alarm of this person's is ringing on a chat client or Telegram");
        quietForAGuest.ShouldContain("nothing is ringing on a satellite");
        quietForAGuest.ShouldContain("no timer of the household's is ringing on a chat client or Telegram");
        quietForAGuest.ShouldContain("an alarm there is its own person's to stop");
    }

    private static async Task<string> DismissAsync(Mount mount, FileSystemCaller caller) =>
        (await mount.As(caller).ExecAsync("/", "./dismiss", null, CancellationToken.None))
        .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.Stdout;

    // Not having been able to ask is not silence: the alarm may be ringing in the person's hand.
    [Fact]
    public async Task Exec_Dismiss_WithTheAgentAway_NeverSaysNothingRingsOnTheChannels()
    {
        var mount = BuildMount();
        mount.Channels.Away = true;

        var error = (await mount.As(PersonOf(_fran)).ExecAsync("/", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Err>().Error;
        mount.Voices.Households.Remove(Home);
        var neither = (await mount.As(PersonOf(_fran)).ExecAsync("/", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Err>().Error;
        var dismisser = new FakeDismisser();
        dismisser.Ringing.Add(new DismissedAlert("pasta", AnnounceKind.Timer));
        mount.Voices.Households[Home] = (dismisser, Kitchen());
        var dismissed = await DismissAsync(mount, PersonOf(_fran));

        error.ErrorCode.ShouldBe(ToolError.Codes.TransientDependency);
        error.Message.ShouldContain("could not be asked");
        neither.Message.ShouldContain("could not be asked");
        neither.Hint.ShouldNotBeNull().ShouldNotContain("nothing more to silence");
        dismissed.ShouldContain("timer \"pasta\"");
        dismissed.ShouldContain("could not be asked");
        dismissed.ShouldNotContain("nothing further to do");
    }

    // Where a timer can ring is the household's own: the satellites its voice server answers for,
    // read per call, since a prompt is fetched for nobody and shared by every household.
    [Fact]
    public async Task Read_Satellites_ListsTheCallersHouseholdsSatellites()
    {
        var mount = BuildMount();
        mount.Voices.Households[Neighbours] = (new FakeDismisser(), new FakeSatellites());

        var home = (await mount.As(PersonOf(_fran)).ReadAsync("/satellites.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content;
        var neighbours = (await mount.As(PersonOf(_ana)).ReadAsync("/satellites.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content;

        home.ShouldContain("kitchen-01");
        home.ShouldContain("Kitchen");
        neighbours.ShouldNotContain("kitchen-01");
    }

    // A household whose voice server is not connected has nowhere to ring but its people's channels.
    [Fact]
    public async Task Read_Satellites_WithTheVoiceServerOffline_ListsNone()
    {
        var mount = BuildMount();
        mount.Voices.Households.Remove(Neighbours);

        var content = (await mount.As(PersonOf(_ana)).ReadAsync("/satellites.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content;

        content.ShouldNotContain("kitchen-01");
        content.ShouldContain("not connected");
    }

    // A voice server that answers with an error is connected, and nothing is the matter with the file: the read says
    // which it is, and that a refused token is the deployment's to put right.
    [Theory]
    [InlineData(401, "refused")]
    [InlineData(500, "500")]
    public async Task Read_Satellites_WithTheVoiceServerRefusing_ListsNoneAndSaysWhy(int status, string why)
    {
        var mount = BuildMount();
        mount.Voices.Households[Home] = (new FakeDismisser(), FakeSatellites.Answering(status));

        var content = (await mount.As(PersonOf(_fran)).ReadAsync("/satellites.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content;

        content.ShouldContain("\"satellites\": []");
        content.ShouldContain(why);
        content.ShouldNotContain("not connected");
        content.ShouldContain("no target");
    }

    [Fact]
    public async Task Create_UnresolvableRoom_IsRejectedWithTheRoster()
    {
        var (fs, store, _, _) = Build();

        var result = await fs.CreateAsync(
            "/pasta/timer.json",
            """{"durationSeconds": 300, "target": {"room": "Basement"}}""",
            false, true, CancellationToken.None);

        // A target the announcer cannot resolve arms a timer that never rings: the fire path
        // swallows the failure and the timer is already gone by then. Reject at create instead,
        // and name the satellites so the agent can retry with a real one.
        var err = result.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
        err.Error.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        err.Error.Hint.ShouldNotBeNull().ShouldContain("kitchen-01 (room \"Kitchen\")");
        (await store.ListAsync(Home)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Create_BlankText_IsRejected()
    {
        var (fs, store, _, _) = Build();

        var result = await fs.CreateAsync(
            "/pasta/timer.json",
            """{"durationSeconds": 300, "text": "   ", "target": {"room": "Kitchen"}}""",
            false, true, CancellationToken.None);

        // A blank (non-null) text bypasses the `?? "<id> timer"` fallback and the announce endpoint
        // rejects it at fire time (400) -> the timer never rings. Reject at create so validation
        // matches the fire-time contract. (Omitting text is fine -- it auto-names.)
        var err = result.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
        err.Error.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        err.Error.Message.ShouldContain("text");
        (await store.ListAsync(Home)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Create_HubUnreachable_ReturnsRetryableUnavailableAndDoesNotArm()
    {
        var mount = BuildMount();
        mount.Voices.Households[Home] = (new FakeDismisser(), FakeSatellites.Away());
        var (fs, store) = (mount.As(PersonOf(_fran)), mount.Store);

        var result = await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);

        // Fail closed and say so: no unvalidated timer gets armed, and the agent learns this is
        // the hub being down (retryable), not a bad spec — instead of a raw exception envelope.
        var err = result.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
        err.Error.ErrorCode.ShouldBe(ToolError.Codes.TransientDependency);
        err.Error.Retryable.ShouldBeTrue();
        err.Error.Message.ShouldContain("voice hub");
        err.Error.Message.ShouldContain("not armed");
        (await store.ListAsync(Home)).ShouldBeEmpty();
    }

    // A hub that refuses the server's token refuses it again however often the timer is set, so it is not worth a
    // retry and is nothing the file can mend; any other error it answers with is its own trouble and may pass.
    [Theory]
    [InlineData(401, ToolError.Codes.Authentication, "deployment's to fix")]
    [InlineData(500, ToolError.Codes.TransientDependency, "Try again")]
    public async Task Create_HubAnsweringWithAnError_DoesNotArm_AndSaysWhoseItIs(int status, string code, string advice)
    {
        var mount = BuildMount();
        mount.Voices.Households[Home] = (new FakeDismisser(), FakeSatellites.Answering(status));

        var error = (await mount.As(PersonOf(_fran)).CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error;

        error.ErrorCode.ShouldBe(code);
        error.Message.ShouldContain(status.ToString());
        error.Message.ShouldContain("not armed");
        error.Hint.ShouldNotBeNull().ShouldContain(advice);
        error.Hint.ShouldContain("leave target out");
        (await mount.Store.ListAsync(Home, CancellationToken.None)).ShouldBeEmpty();
    }

    // Leaving the target out is no way round for the household's guest, who has no channels of their own.
    [Fact]
    public async Task Create_ForTheHouseholdsGuest_IsNeverToldToLeaveTheTargetOut()
    {
        var mount = BuildMount();

        var error = (await mount.As(GuestOf(Home)).CreateAsync(
                "/pasta/timer.json", """{"durationSeconds": 60, "target": {"room": "Basement"}}""", false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error;

        error.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        error.Hint.ShouldNotBeNull().ShouldNotContain("leave target out");
    }

    [Fact]
    public async Task Exec_Dismiss_HubUnreachable_ReturnsRetryableUnavailable()
    {
        var mount = BuildMount();
        mount.Voices.Households[Home] = (FailingDismisser.Away(), Kitchen());
        var fs = mount.As(PersonOf(_fran));

        var result = await fs.ExecAsync("/", "./dismiss", null, CancellationToken.None);

        var err = result.ShouldBeOfType<FsResult<FsExecResult>.Err>();
        err.Error.ErrorCode.ShouldBe(ToolError.Codes.TransientDependency);
        err.Error.Retryable.ShouldBeTrue();
        err.Error.Message.ShouldContain("voice hub");
    }

    [Fact]
    public async Task Create_DuplicateId_IsRejected()
    {
        var (fs, _, _, _) = Build();
        await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);

        var result = await fs.CreateAsync("/pasta/timer.json", PastaSpec, true, true, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
    }

    [Fact]
    public async Task Create_WrongPathShape_IsRejected()
    {
        var (fs, _, _, _) = Build();

        var result = await fs.CreateAsync("/pasta.json", PastaSpec, false, true, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
    }

    // A timer is immutable, so the mount does not implement edit at all: no override, nothing
    // advertised, and the base's unsupported envelope is the answer.
    [Fact]
    public async Task Edit_IsNotAnOperationThisMountHas()
    {
        var (fs, _, _, _) = Build();
        await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);

        var result = await fs.EditAsync("/pasta/timer.json",
            [new TextEdit("300", "600")], CancellationToken.None);

        var err = result.ShouldBeOfType<FsResult<FsEditResult>.Err>();
        err.Error.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);
        typeof(TimerFileSystem).GetMethod(nameof(TimerFileSystem.EditAsync))!
            .DeclaringType.ShouldNotBe(typeof(TimerFileSystem));
    }

    [Fact]
    public async Task Delete_TimerJsonFile_IsRejected_DirIsTheUnit()
    {
        var (fs, _, _, _) = Build();
        await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);

        (await fs.DeleteAsync("/pasta/timer.json", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsRemoveResult>.Err>();
    }

    // `./dismiss` is the spelling taught, because a real shell needs it once exec runs in the
    // sandbox; the bare name is what a model that reads the listing types, and it runs the same.
    [Theory]
    [InlineData("./dismiss")]
    [InlineData("dismiss")]
    public async Task Exec_DismissAtRoot_SilencesRingingAlertsAndReportsThem(string command)
    {
        var (fs, _, _, dismisser) = Build();
        dismisser.Ringing.Add(new DismissedAlert("Take out the trash", AnnounceKind.Alarm));
        dismisser.Ringing.Add(new DismissedAlert("pasta", AnnounceKind.Timer));

        var result = (await fs.ExecAsync("/", command, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.ExitCode.ShouldBe(0);
        result.Stdout.ShouldContain("alarm \"Take out the trash\"");
        result.Stdout.ShouldContain("timer \"pasta\"");
    }

    [Fact]
    public async Task Exec_OnDismissScriptPath_AlsoWorks()
    {
        var (fs, _, _, dismisser) = Build();
        dismisser.Ringing.Add(new DismissedAlert("pasta", AnnounceKind.Timer));

        var result = (await fs.ExecAsync("/dismiss", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.ExitCode.ShouldBe(0);
        result.Stdout.ShouldContain("timer \"pasta\"");
    }

    // The action lost its suffix: the old spelling names nothing, and the refusal lists what
    // does, so a model that learned `dismiss.sh` finds the new name in the same answer.
    [Theory]
    [InlineData("./dismiss.sh")]
    public async Task Exec_TheOldScriptName_IsNotFoundAndNamesTheAction(string command)
    {
        var (fs, _, _, dismisser) = Build();
        dismisser.Ringing.Add(new DismissedAlert("pasta", AnnounceKind.Timer));

        var result = (await fs.ExecAsync("/", command, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.ExitCode.ShouldBe(127);
        result.Stderr.ShouldContain("command not found: dismiss.sh");
        result.Stderr.ShouldContain("available: dismiss");
        dismisser.Ringing.ShouldNotBeEmpty();
    }

    // "nothing is ringing" is the same sentence whether the model has just silenced the alert
    // itself or never found it, and a model that cannot tell those apart goes looking for the
    // alarm somewhere else — glm-5.3-flash dismissed correctly, read the line, and then hunted
    // through /ha for the calendar event behind it. The line has to close the task.
    [Fact]
    public async Task Exec_DismissWithNothingRinging_SaysTheSilenceIsTheAnswer()
    {
        var (fs, _, _, _) = Build();

        var result = (await fs.ExecAsync("/", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.ExitCode.ShouldBe(0);
        result.Stdout.ShouldContain("nothing is ringing");
        result.Stdout.ShouldContain("nothing further to do");
    }

    [Fact]
    public async Task Exec_DismissThatSilencedSomething_SaysTheTaskIsDone()
    {
        var (fs, _, _, dismisser) = Build();
        dismisser.Ringing.Add(new DismissedAlert("pasta", AnnounceKind.Timer));

        var result = (await fs.ExecAsync("/", "./dismiss", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.Stdout.ShouldContain("timer \"pasta\"");
        result.Stdout.ShouldContain("nothing further to do");
    }

    // dismiss takes no arguments, and a model that reaches for a plausible one ("--all", to
    // be sure it covers every satellite) got a bare "command not found" naming the file it had
    // just typed. The refusal has to say the flag is the problem, not the script, or the next
    // guess is that the script is somewhere else.
    [Fact]
    public async Task Exec_DismissWithAnArgument_SaysTheScriptTakesNone()
    {
        var (fs, _, _, _) = Build();

        var result = (await fs.ExecAsync("/", "./dismiss --all", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.ExitCode.ShouldBe(127);
        result.Stderr.ShouldContain("takes no arguments");
        result.Stderr.ShouldContain("dismiss");
    }

    // An action file runs and is never opened, on every route: a read that answered a comment
    // taught it was a script to look inside, and a write would have nothing to mean.
    [Fact]
    public async Task Read_TheDismissAction_IsRefusedAsExecutableOnly()
    {
        var (fs, _, _, _) = Build();

        var error = (await fs.ReadAsync("/dismiss", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Err>().Error;

        error.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);
        error.Message.ShouldContain("executable-only");
        error.Hint.ShouldNotBeNull().ShouldContain("./dismiss");
    }

    [Fact]
    public async Task CreateOrDelete_TheDismissAction_IsRefusedAsExecutableOnly()
    {
        var (fs, store, _, _) = Build();

        (await fs.CreateAsync("/dismiss", PastaSpec, true, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error.Message.ShouldContain("executable-only");
        (await fs.DeleteAsync("/dismiss", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsRemoveResult>.Err>().Error.Message.ShouldContain("executable-only");
        (await store.ListAsync(Home, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Info_TheDismissAction_IsExecutable_AndNothingElseIs()
    {
        var (fs, _, _, _) = Build();
        await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);

        var action = (await fs.InfoAsync("/dismiss", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value;
        var spec = (await fs.InfoAsync("/pasta/timer.json", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value;

        action.Exists.ShouldBeTrue();
        action.IsDirectory.ShouldBe(false);
        action.Executable.ShouldBeTrue();
        spec.Executable.ShouldBeFalse();
    }

    [Fact]
    public async Task Search_FindsTimerSpecContent()
    {
        var (fs, _, _, _) = Build();
        await fs.CreateAsync("/pasta/timer.json", PastaSpec, false, true, CancellationToken.None);

        var result = (await fs.SearchAsync(
                "pasta is ready", false, null, null, null, 10, 0,
                VfsTextSearchOutputMode.Content, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value;

        result.TotalMatches.ShouldBe(1);
        result.Results[0].File.ShouldBe("/pasta/timer.json");
    }
}