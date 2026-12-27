using System.Globalization;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Security.Signing;
using Domain.Tools;
using Domain.Tools.Scheduling.Vfs;
using Infrastructure.Validation;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Tests.Unit.Domain.Scheduling.Vfs;

// Journey-style tests that exercise ScheduleFileSystem end-to-end as a FileSystemToolFeature
// consumer would. Each fact covers a real-world scenario rather than a single backend method.
public class ScheduleFileSystemJourneyTests
{
    private const string ValidSpec = """{"prompt":"summarize news","cron":"0 8 * * *"}""";

    // The household every call here acts in, unless a test says otherwise.
    private const string Home = "home";

    private static readonly TimeZoneInfo _testZone =
        TimeZoneInfo.CreateCustomTimeZone("test-plus2", TimeSpan.FromHours(2), "test-plus2", "test-plus2");

    private static ScheduleFileSystem Build(
        FakeScheduleStore? store = null,
        params AgentCatalogEntry[] agents)
    {
        var catalog = new MutableAgentCatalog();
        var entries = agents.Length == 0
            ? new[] { new AgentCatalogEntry("jonas", "Jonas", "general") }
            : agents;
        catalog.Replace(entries);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(_testZone);
        return (ScheduleFileSystem)new ScheduleFileSystem(store ?? new FakeScheduleStore(), catalog, new CronValidator(), clock)
            .For(Caller("signalr", "fran"));
    }

    private static Schedule SeedSchedule(string id = "morning-news", string agentId = "jonas",
        string prompt = "summarize news", string cron = "0 8 * * *",
        DateTime? nextRunAt = null, DateTime? lastRunAt = null) =>
        new()
        {
            Id = id,
            TenantId = Home,
            AgentId = agentId,
            Prompt = prompt,
            CronExpression = cron,
            NextRunAt = nextRunAt,
            LastRunAt = lastRunAt,
            CreatedAt = DateTime.UtcNow
        };

    // A call as a server reads it: the principal the agent's call token names, the person's account
    // on the channel their turn came from.
    private static FileSystemCaller Caller(string channelId, string userId, string household = Home) =>
        new(new ConversationContext("jonas", "conv-1", userId, new ReplyTarget(channelId, "conv-1"),
            Principal: new Principal(channelId, userId, new Account(household, userId)),
            Identity: IdentityClaims.Person(userId, household, channelId, [])), null);

    private static Principal WriterOn(string channelId, string userId) => new(channelId, userId, new Account(Home, userId));

    // A schedule runs as whoever's own turn wrote it, recorded from that turn's context: the
    // `userId` in its JSON is the model's to write, and a fire that trusted it would let any turn
    // schedule a task as anyone.
    [Fact]
    public async Task Create_RecordsTheWritersPrincipal_NotTheUserIdItsJsonNames()
    {
        var store = new FakeScheduleStore();
        var fs = Build(store).For(Caller("telegram", "FranTG"));

        await fs.CreateAsync("/jonas/orders/schedule.json",
            """{"prompt":"check my orders","cron":"0 8 * * *","userId":"ana"}""", false, true, CancellationToken.None);

        var schedule = (await store.GetAsync(Home, "orders", CancellationToken.None)).ShouldNotBeNull();
        schedule.CreatedBy.ShouldBe(WriterOn("telegram", "FranTG"));
        schedule.UserId.ShouldBe("ana");
    }

    // A schedule is kept under the household of the call that wrote it, and the user id a call's
    // context carries is the channel's unsigned word: a call the agent signed for nobody names no
    // household, so it writes no schedule, whatever that says.
    [Fact]
    public async Task Create_ByACallSignedForNobody_IsRefused_WhateverUserIdItsContextCarries()
    {
        var store = new FakeScheduleStore();
        var fs = Build(store).For(new FileSystemCaller(
            new ConversationContext("jonas", "conv-1", "FranTG", new ReplyTarget("telegram", "conv-1"),
                Identity: IdentityClaims.Nobody("telegram")), null));

        var created = await fs.CreateAsync("/jonas/orders/schedule.json",
            """{"prompt":"check my orders","cron":"0 8 * * *"}""", false, true, CancellationToken.None);

        created.ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        store.Items.ShouldBeEmpty();
    }

    // Each household's schedules are its own: another household's never list, read or answer to a
    // create under the same id.
    [Fact]
    public async Task Glob_ListsOnlyTheCallersHouseholdsSchedules()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule(), CancellationToken.None);
        await store.CreateAsync(SeedSchedule(id: "away-news") with { TenantId = "away" }, CancellationToken.None);
        var away = Build(store).For(Caller("signalr", "laura", household: "away"));

        var listed = (await away.GlobAsync("/", "**", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;
        var read = await away.ReadAsync("/jonas/morning-news/schedule.json", null, null, CancellationToken.None);
        var created = await away.CreateAsync("/jonas/morning-news/schedule.json", ValidSpec, false, true, CancellationToken.None);

        listed.Entries.ShouldContain("/jonas/away-news/");
        listed.Entries.ShouldNotContain(e => e.Contains("morning-news"));
        read.ShouldBeOfType<FsResult<FsReadResult>.Err>();
        created.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
        (await store.GetAsync(Home, "morning-news", CancellationToken.None))!.Prompt.ShouldBe("summarize news");
    }

    // A chat-client turn's principal names the person's account, and a schedule it writes runs as
    // that account: the creator it records is the stamped principal, account and all.
    [Fact]
    public async Task Create_OnAChatClientTurn_RecordsTheWritersAccount()
    {
        var store = new FakeScheduleStore();
        var principal = new Principal("signalr", "u-1", new Account(Home, "u-1"));
        var caller = new FileSystemCaller(
            new ConversationContext("jonas", "7:42", "Fran", new ReplyTarget("signalr", "7:42"), Principal: principal,
                Identity: IdentityClaims.Person("u-1", Home, "signalr", [])),
            null);

        await Build(store).For(caller).CreateAsync("/jonas/orders/schedule.json",
            """{"prompt":"check my orders","cron":"0 8 * * *"}""", false, true, CancellationToken.None);

        (await store.GetAsync(Home, "orders", CancellationToken.None))!.CreatedBy.ShouldBe(principal);
    }

    // Whoever last wrote the schedule is who it runs as: an edit or a move by another turn would
    // otherwise put new words in a task that still runs as the person who first wrote it.
    [Fact]
    public async Task Edit_RecordsTheEditorsPrincipal()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule() with { CreatedBy = new Principal("telegram", "FranTG") }, CancellationToken.None);
        var fs = Build(store).For(Caller("signalr", "Ana"));

        await fs.EditAsync("/jonas/morning-news/schedule.json",
            [new TextEdit("summarize news", "summarize sport")], CancellationToken.None);

        (await store.GetAsync(Home, "morning-news", CancellationToken.None))!.CreatedBy
            .ShouldBe(WriterOn("signalr", "Ana"));
    }

    [Fact]
    public async Task Move_RecordsTheMoversPrincipal()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule() with { CreatedBy = new Principal("telegram", "FranTG") }, CancellationToken.None);
        var fs = Build(store).For(Caller("signalr", "Ana"));

        await fs.MoveAsync("/jonas/morning-news", "/jonas/evening-news", false, true, CancellationToken.None);

        (await store.GetAsync(Home, "evening-news", CancellationToken.None))!.CreatedBy
            .ShouldBe(WriterOn("signalr", "Ana"));
    }

    // A write with no turn behind it names no household, so it keeps nothing.
    [Fact]
    public async Task Create_WithNoCaller_IsRefused()
    {
        var store = new FakeScheduleStore();

        var created = await Build(store).For(FileSystemCaller.Nobody)
            .CreateAsync("/jonas/morning-news/schedule.json", ValidSpec, false, true, CancellationToken.None);

        created.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
        store.Items.ShouldBeEmpty();
    }

    // The mount says the file is `/<agentId>/<id>/schedule.json`, and a model writes the body to
    // `/<agentId>/<id>` anyway: there is exactly one file a schedule directory can hold, so the
    // shorter spelling is not ambiguous — it is the same create, and refusing it only cost a
    // second call that said the same thing with the suffix on.
    [Fact]
    public async Task Create_AtTheScheduleDirectory_IsTheScheduleFile()
    {
        var store = new FakeScheduleStore();
        var fs = Build(store);

        var create = await fs.CreateAsync("/jonas/morning-news", ValidSpec, false, true, CancellationToken.None);

        var ok = create.ShouldBeOfType<FsResult<FsCreateResult>.Ok>().Value;
        ok.FilePath.ShouldEndWith("/jonas/morning-news/schedule.json");
        (await store.GetAsync(Home, "morning-news", CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Create_AtAnyOtherFileName_IsStillRefused_WithTheShape()
    {
        var fs = Build();

        var create = await fs.CreateAsync("/jonas/morning-news/notes.txt", ValidSpec, false, true, CancellationToken.None);

        var err = create.ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error;
        err.Message.ShouldContain("/<agentId>/<scheduleId>/schedule.json");
    }

    [Fact]
    public async Task Lifecycle_CreateGlobReadDelete_RoundTripsSchedule()
    {
        var store = new FakeScheduleStore();
        var fs = Build(store,
            new AgentCatalogEntry("jonas", "Jonas", "general"),
            new AgentCatalogEntry("jack", "Jack", "library"));

        var create = await fs.CreateAsync("/jonas/morning-news/schedule.json", ValidSpec, false, true, CancellationToken.None);
        create.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
        var saved = store.Items["morning-news"];
        saved.AgentId.ShouldBe("jonas");
        saved.CronExpression.ShouldBe("0 8 * * *");
        saved.NextRunAt.ShouldNotBeNull();

        // Glob root — every catalog agent shows up, even ones with no schedules. Directory
        // results are marked with a trailing slash, like every other filesystem, and `*` does not
        // recurse into them.
        var rootGlob = (await fs.GlobAsync("/", "*", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;
        rootGlob.Entries.ShouldContain("/jonas/");
        rootGlob.Entries.ShouldContain("/jack/");
        rootGlob.Entries.ShouldNotContain(e => e.Contains("morning-news"));

        var agentGlob = (await fs.GlobAsync("/jonas", "*", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;
        agentGlob.Entries.ShouldContain("/jonas/morning-news/");

        // Read schedule.json — spec is rendered without agentId (path already encodes it).
        var readSchedule = (await fs.ReadAsync("/jonas/morning-news/schedule.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value;
        readSchedule.Content.ShouldContain("summarize news");
        readSchedule.Content.ShouldNotContain("agentId");

        var readInfo = (await fs.ReadAsync("/jonas/agent_info.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value;
        readInfo.Content.ShouldContain("\"id\"");
        readInfo.Content.ShouldContain("Jonas");

        var info = (await fs.InfoAsync("/jonas", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value;
        info.Exists.ShouldBeTrue();
        info.IsDirectory.ShouldBe(true);

        var delete = await fs.DeleteAsync("/jonas/morning-news", CancellationToken.None);
        delete.ShouldBeOfType<FsResult<FsRemoveResult>.Ok>();
        store.Items.ContainsKey("morning-news").ShouldBeFalse();
    }

    [Fact]
    public async Task Glob_DoubleStar_RecursesIntoScheduleFiles()
    {
        var store = new FakeScheduleStore();
        var fs = Build(store, new AgentCatalogEntry("jonas", "Jonas", "general"));
        await fs.CreateAsync("/jonas/morning-news/schedule.json", ValidSpec, false, true, CancellationToken.None);

        var glob = (await fs.GlobAsync("/", "**/*.json", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;

        glob.Entries.ShouldContain("/jonas/agent_info.json");
        glob.Entries.ShouldContain("/jonas/morning-news/schedule.json");
        glob.Entries.ShouldContain("/jonas/morning-news/status.json");
        glob.Entries.ShouldNotContain("/jonas/morning-news/run_now");
        glob.Executables.ShouldBeNull();
    }

    [Fact]
    public async Task Glob_TrailingSlash_ReturnsDirectoriesOnly()
    {
        var store = new FakeScheduleStore();
        var fs = Build(store, new AgentCatalogEntry("jonas", "Jonas", "general"));
        await fs.CreateAsync("/jonas/morning-news/schedule.json", ValidSpec, false, true, CancellationToken.None);

        var glob = (await fs.GlobAsync("/jonas", "*/", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;

        glob.Entries.ShouldBe(["/jonas/morning-news/"]);
    }

    [Fact]
    public async Task Glob_BraceExpansion_MatchesEitherControlFile()
    {
        var store = new FakeScheduleStore();
        var fs = Build(store, new AgentCatalogEntry("jonas", "Jonas", "general"));
        await fs.CreateAsync("/jonas/morning-news/schedule.json", ValidSpec, false, true, CancellationToken.None);

        var glob = (await fs.GlobAsync("/jonas/morning-news", "{schedule.json,run_now}", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;

        glob.Entries.ShouldContain("/jonas/morning-news/schedule.json");
        glob.Entries.ShouldContain("/jonas/morning-news/run_now");
        glob.Entries.ShouldNotContain("/jonas/morning-news/status.json");
        glob.Executables.ShouldBe(["/jonas/morning-news/run_now"]);
    }

    [Fact]
    public async Task Glob_ScheduleDirectory_ListsItsControlFiles()
    {
        var store = new FakeScheduleStore();
        var fs = Build(store, new AgentCatalogEntry("jonas", "Jonas", "general"));
        await fs.CreateAsync("/jonas/morning-news/schedule.json", ValidSpec, false, true, CancellationToken.None);

        var glob = (await fs.GlobAsync("/jonas/morning-news", "*", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;

        glob.Entries.ShouldBe([
            "/jonas/morning-news/run_now",
            "/jonas/morning-news/schedule.json",
            "/jonas/morning-news/status.json"
        ]);
        glob.Executables.ShouldBe(["/jonas/morning-news/run_now"]);
    }

    [Fact]
    public async Task Info_TheRunNowAction_IsExecutable_AndTheSpecIsNot()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule());
        var fs = Build(store);

        var action = (await fs.InfoAsync("/jonas/morning-news/run_now", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value;
        var spec = (await fs.InfoAsync("/jonas/morning-news/schedule.json", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value;

        action.Exists.ShouldBeTrue();
        action.Executable.ShouldBeTrue();
        spec.Executable.ShouldBeFalse();
    }

    // An action file runs and is never opened. Its read used to answer a comment that told the
    // model how to run it, which taught that it was a script to look inside; every route that
    // opens it is now refused with the one call that works.
    [Fact]
    public async Task ReadEditDeleteOrMove_TheRunNowAction_IsRefusedAsExecutableOnly()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule());
        var fs = Build(store);
        const string action = "/jonas/morning-news/run_now";

        var refusals = new[]
        {
            (await fs.ReadAsync(action, null, null, CancellationToken.None)).ShouldBeOfType<FsResult<FsReadResult>.Err>().Error,
            (await fs.EditAsync(action, [new TextEdit("a", "b")], CancellationToken.None)).ShouldBeOfType<FsResult<FsEditResult>.Err>().Error,
            (await fs.CreateAsync(action, ValidSpec, true, true, CancellationToken.None)).ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error,
            (await fs.DeleteAsync(action, CancellationToken.None)).ShouldBeOfType<FsResult<FsRemoveResult>.Err>().Error,
            (await fs.MoveAsync(action, "/jonas/elsewhere", false, true, CancellationToken.None)).ShouldBeOfType<FsResult<FsMoveResult>.Err>().Error
        };

        refusals.ShouldAllBe(e => e.ErrorCode == ToolError.Codes.UnsupportedOperation
                                  && e.Message.Contains("executable-only")
                                  && e.Hint!.Contains("./run_now"));
        store.Items.ShouldContainKey("morning-news");
    }

    // A schedule that does not exist has no action file either: the refusal is a miss, not a
    // lesson about a file that is not there.
    [Fact]
    public async Task Read_TheRunNowActionOfAMissingSchedule_IsNotFound()
    {
        var fs = Build();

        (await fs.ReadAsync("/jonas/ghost/run_now", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
    }

    [Fact]
    public async Task UnknownAgent_ReadsAndCreatesAndInfo_AllFailGracefully()
    {
        var fs = Build();

        (await fs.CreateAsync("/ghost/x/schedule.json", ValidSpec, false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Err>();

        (await fs.ReadAsync("/ghost/x/schedule.json", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Err>();

        var info = (await fs.InfoAsync("/ghost", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value;
        info.Exists.ShouldBeFalse();
    }

    [Fact]
    public async Task Edit_PromptAndCron_UpdatesSpecAndRecomputesNextRunAtAppropriately()
    {
        var nextRun = new DateTime(2999, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule(prompt: "summarize news", nextRunAt: nextRun));
        var fs = Build(store);

        var promptEdit = await fs.EditAsync("/jonas/morning-news/schedule.json",
            [new TextEdit("summarize news", "summarize sports")], CancellationToken.None);
        promptEdit.ShouldBeOfType<FsResult<FsEditResult>.Ok>();
        store.Items["morning-news"].Prompt.ShouldBe("summarize sports");
        store.Items["morning-news"].NextRunAt.ShouldBe(nextRun);

        await fs.EditAsync("/jonas/morning-news/schedule.json",
            [new TextEdit("0 8 * * *", "0 9 * * *")], CancellationToken.None);
        store.Items["morning-news"].CronExpression.ShouldBe("0 9 * * *");
        store.Items["morning-news"].NextRunAt.ShouldNotBe(nextRun);
    }

    // The 30th of February is a well-formed cron that never comes: created all the same, it is a task its person waits
    // for and nobody says will not run.
    [Fact]
    public async Task ACronNoDateMatches_IsRefusedWrittenAndEdited_NamingTheField()
    {
        const string never = """{"prompt":"pay the rent","cron":"0 0 30 2 *"}""";
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule());
        var fs = Build(store);

        var created = await fs.CreateAsync("/jonas/rent/schedule.json", never, false, true, CancellationToken.None);
        var edited = await fs.EditAsync("/jonas/morning-news/schedule.json",
            [new TextEdit("0 8 * * *", "0 0 31 4,6 *")], CancellationToken.None);

        var refused = created.ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error;
        refused.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        refused.Message.ShouldBe("cron never runs: no date matches '0 0 30 2 *'");
        edited.ShouldBeOfType<FsResult<FsEditResult>.Err>().Error.Message
            .ShouldBe("cron never runs: no date matches '0 0 31 4,6 *'");
        store.Items.Keys.ShouldBe(["morning-news"]);
        store.Items["morning-news"].CronExpression.ShouldBe("0 8 * * *");
    }

    [Fact]
    public async Task ACronNoDateMatches_KeptAlready_IsReadEditedMendedAndDeleted()
    {
        const string file = "/jonas/morning-news/schedule.json";
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule(cron: "0 0 30 2 *"));
        var fs = Build(store);

        (await fs.ReadAsync(file, null, null, CancellationToken.None)).ShouldBeOfType<FsResult<FsReadResult>.Ok>()
            .Value.Content.ShouldContain("0 0 30 2 *");
        var reworded = await fs.EditAsync(file, [new TextEdit("summarize news", "summarize sports")], CancellationToken.None);
        store.Items["morning-news"].Prompt.ShouldBe("summarize sports");
        reworded.ShouldBeOfType<FsResult<FsEditResult>.Ok>().Value.Note
            .ShouldBe("It never runs: no date matches its cron '0 0 30 2 *'.");

        await fs.EditAsync(file, [new TextEdit("30 2", "28 2")], CancellationToken.None);
        store.Items["morning-news"].NextRunAt.ShouldNotBeNull();

        (await fs.DeleteAsync("/jonas/morning-news", CancellationToken.None)).ShouldBeOfType<FsResult<FsRemoveResult>.Ok>();
    }

    // The schedule's file is edited as every rendered record is (TextEdits.Apply): an old text that is not there is
    // the caller's error, named, and nothing is saved — never an edit answered as done that changed nothing — and
    // one there twice has its first occurrence replaced.
    [Fact]
    public async Task Edit_AnOldTextNotThere_IsRefusedNamingIt_AndOneThereTwiceReplacesTheFirst()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule(prompt: "water the plants and water the lawn"));
        var fs = Build(store);

        var missing = await fs.EditAsync("/jonas/morning-news/schedule.json",
            [new TextEdit("feed the cat", "feed the dog")], CancellationToken.None);
        var twice = await fs.EditAsync("/jonas/morning-news/schedule.json",
            [new TextEdit("water", "feed")], CancellationToken.None);

        var refused = missing.ShouldBeOfType<FsResult<FsEditResult>.Err>().Error;
        refused.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        refused.Message.ShouldContain("feed the cat");
        twice.ShouldBeOfType<FsResult<FsEditResult>.Ok>().Value.TotalOccurrencesReplaced.ShouldBe(1);
        store.Items["morning-news"].Prompt.ShouldBe("feed the plants and water the lawn");
    }

    [Fact]
    public async Task Edit_ReadOnlyOrInvalid_IsRejectedWithProperErrorCode()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule());
        var fs = Build(store);

        var invalid = await fs.EditAsync("/jonas/morning-news/schedule.json",
            [new TextEdit("\"prompt\": \"summarize news\"", "\"prompt\": \"\"")], CancellationToken.None);
        invalid.ShouldBeOfType<FsResult<FsEditResult>.Err>();

        var status = await fs.EditAsync("/jonas/morning-news/status.json",
            [new TextEdit("a", "b")], CancellationToken.None);
        status.ShouldBeOfType<FsResult<FsEditResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);

        var info = await fs.EditAsync("/jonas/agent_info.json",
            [new TextEdit("a", "b")], CancellationToken.None);
        info.ShouldBeOfType<FsResult<FsEditResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);

        var missing = await fs.EditAsync("/jonas/ghost/schedule.json",
            [new TextEdit("a", "b")], CancellationToken.None);
        missing.ShouldBeOfType<FsResult<FsEditResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
    }

    [Fact]
    public async Task Move_ReassignsAgent_OrFailsOnConflicts_AndRespectsReadOnlyDeletes()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule());
        await store.CreateAsync(SeedSchedule(id: "evening-news", prompt: "p", cron: "0 20 * * *"));
        var fs = Build(store,
            new AgentCatalogEntry("jonas", "Jonas", null),
            new AgentCatalogEntry("home", "Home", null));

        var move = await fs.MoveAsync("/jonas/morning-news", "/home/morning-news", false, true, CancellationToken.None);
        move.ShouldBeOfType<FsResult<FsMoveResult>.Ok>();
        store.Items["morning-news"].AgentId.ShouldBe("home");

        var conflict = await fs.MoveAsync("/home/morning-news", "/jonas/evening-news", false, true, CancellationToken.None);
        conflict.ShouldBeOfType<FsResult<FsMoveResult>.Err>();

        var deleteStatus = await fs.DeleteAsync("/jonas/evening-news/status.json", CancellationToken.None);
        deleteStatus.ShouldBeOfType<FsResult<FsRemoveResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);

        var deleteGhost = await fs.DeleteAsync("/jonas/ghost-schedule", CancellationToken.None);
        deleteGhost.ShouldBeOfType<FsResult<FsRemoveResult>.Err>();
    }

    [Fact]
    public async Task Create_RejectsDuplicateIdAndConflictingTriggers()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule());
        var fs = Build(store);

        var duplicate = await fs.CreateAsync("/jonas/morning-news/schedule.json", ValidSpec, false, true, CancellationToken.None);
        duplicate.ShouldBeOfType<FsResult<FsCreateResult>.Err>();

        var both = await fs.CreateAsync("/jonas/x/schedule.json",
            """{"prompt":"p","cron":"0 8 * * *","runAt":"2999-01-01T00:00:00Z"}""",
            false, true, CancellationToken.None);
        both.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
    }

    [Theory]
    [InlineData("2999-01-01T00:00:00", "2998-12-31T22:00:00")]    // bare → local +02:00 → UTC
    [InlineData("2999-01-01T14:30:00.5", "2999-01-01T12:30:00.5")] // bare with fractional seconds
    public async Task Create_BareRunAt_InterpretedInLocalZone(string runAtInput, string expectedUtc)
    {
        var store = new FakeScheduleStore();
        var fs = Build(store);

        var result = await fs.CreateAsync(
            "/jonas/wake/schedule.json",
            $$"""{"prompt":"p","runAt":"{{runAtInput}}"}""",
            false, true, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
        var saved = store.Items["wake"];
        saved.RunAt!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        saved.RunAt.ShouldBe(DateTime.SpecifyKind(
            DateTime.Parse(expectedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), DateTimeKind.Utc));
    }

    [Theory]
    [InlineData("2999-07-15T14:30:00Z", "2999-07-15T14:30:00Z")]       // UTC, unchanged
    [InlineData("2999-07-15T14:30:00+05:00", "2999-07-15T09:30:00Z")]  // ahead of UTC
    public async Task Create_ZonedRunAt_NormalizesToUtc(string runAtInput, string expectedUtc)
    {
        var store = new FakeScheduleStore();
        var fs = Build(store);
        var spec = $$"""{"prompt":"p","runAt":"{{runAtInput}}"}""";

        var result = await fs.CreateAsync("/jonas/once/schedule.json", spec, false, true, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsCreateResult>.Ok>();
        var expected = DateTime.Parse(expectedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var saved = store.Items["once"];
        saved.RunAt!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        saved.RunAt.ShouldBe(expected);
        saved.NextRunAt.ShouldBe(expected);
    }

    [Fact]
    public async Task Search_HonorsModesScopesRegexAndTruncation()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule(prompt: "summarize the news"));
        await store.CreateAsync(SeedSchedule(id: "weather", agentId: "jack",
            prompt: "the weather report", cron: "0 7 * * *"));
        var fs = Build(store,
            new AgentCatalogEntry("jonas", "Jonas", "general"),
            new AgentCatalogEntry("jack", "Jack", "library"));

        var content = (await fs.SearchAsync("news", false, null, null, null, 50, 1,
                VfsTextSearchOutputMode.Content, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value;
        var contentFile = content.Results.ShouldHaveSingleItem();
        contentFile.File.ShouldBe("/jonas/morning-news/schedule.json");
        var contentMatch = contentFile.Matches.ShouldNotBeNull().ShouldHaveSingleItem();
        contentMatch.Text.ShouldContain("summarize the news");
        contentMatch.Line.ShouldBeGreaterThan(0);
        contentFile.MatchCount.ShouldBeNull();

        var filesOnly = (await fs.SearchAsync("news", false, null, null, null, 50, 1,
                VfsTextSearchOutputMode.FilesOnly, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value;
        var filesOnlyFile = filesOnly.Results.ShouldHaveSingleItem();
        filesOnlyFile.MatchCount.ShouldBe(1);
        filesOnlyFile.Matches.ShouldBeNull();

        var echoed = (await fs.SearchAsync("news", true, null, "/jonas", null, 50, 1,
                VfsTextSearchOutputMode.Content, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value;
        echoed.Regex.ShouldBeTrue();
        echoed.Query.ShouldBe("news");
        echoed.Path.ShouldBe("/jonas");

        var scoped = (await fs.SearchAsync("the", false, null, "/jack", null, 50, 1,
                VfsTextSearchOutputMode.Content, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value;
        scoped.FilesSearched.ShouldBe(1);
        scoped.Results.ShouldHaveSingleItem().File.ShouldBe("/jack/weather/schedule.json");

        var regex = (await fs.SearchAsync("news|weather", true, null, null, null, 50, 1,
                VfsTextSearchOutputMode.Content, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value;
        regex.Results.Count.ShouldBe(2);

        var singletonStore = new FakeScheduleStore();
        await singletonStore.CreateAsync(SeedSchedule(id: "s", prompt: "p"));
        var singletonFs = Build(singletonStore);
        var truncated = (await singletonFs.SearchAsync("null", false, null, null, null, 1, 1,
                VfsTextSearchOutputMode.Content, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value;
        truncated.TotalMatches.ShouldBe(1);
        truncated.Truncated.ShouldBeTrue();
    }

    // `./run_now` is the spelling taught, because a real shell needs it once exec runs in the
    // sandbox; the bare name is the one a listing shows. Both fire the same schedule.
    [Theory]
    [InlineData("run_now")]
    public async Task Exec_RunNowWithOrWithoutTheDotSlash_TriggersTheSameFire(string command)
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule(id: "n", prompt: "p", nextRunAt: DateTime.UtcNow.AddDays(1)));
        var fs = Build(store);

        var result = (await fs.ExecAsync("/jonas/n", command, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.ExitCode.ShouldBe(0);
        (store.Items["n"].NextRunAt <= DateTime.UtcNow).ShouldBeTrue();
    }

    // The listing gives the action a path of its own, and a call that names it there runs it: the schedule's directory
    // is where it runs either way.
    [Fact]
    public async Task Exec_AtTheActionsOwnPath_RunsItAsFromItsDirectory()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule(id: "n", prompt: "p", nextRunAt: DateTime.UtcNow.AddDays(1)));
        var fs = Build(store);

        var ran = await fs.ExecAsync("/jonas/n/run_now", "./run_now", null, CancellationToken.None);
        var ghost = await fs.ExecAsync("/jonas/ghost/run_now", "./run_now", null, CancellationToken.None);

        ran.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        store.Items["n"].NextRunAt.ShouldBe(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        ghost.ShouldBeOfType<FsResult<FsExecResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
    }

    // The action lost its suffix, so the old name runs nothing and the refusal names the new one.
    [Theory]
    [InlineData("./run_now.sh")]
    public async Task Exec_TheOldScriptName_IsNotFoundAndNamesTheAction(string command)
    {
        var store = new FakeScheduleStore();
        var nextRun = DateTime.UtcNow.AddDays(1);
        await store.CreateAsync(SeedSchedule(id: "n", prompt: "p", nextRunAt: nextRun));
        var fs = Build(store);

        var result = (await fs.ExecAsync("/jonas/n", command, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        result.ExitCode.ShouldBe(127);
        result.Stderr.ShouldContain("command not found: run_now.sh");
        result.Stderr.ShouldContain("available: run_now");
        store.Items["n"].NextRunAt.ShouldBe(nextRun);
    }

    [Fact]
    public async Task Exec_RunNow_TriggersImmediateFire_AndUnknownCommandsOrSchedulesFail()
    {
        var future = DateTime.UtcNow.AddDays(1);
        var lastRun = DateTime.UtcNow.AddHours(-3);

        var neverRunStore = new FakeScheduleStore();
        await neverRunStore.CreateAsync(SeedSchedule(id: "n", prompt: "p", nextRunAt: future));
        var neverRunFs = Build(neverRunStore);

        var neverRun = await neverRunFs.ExecAsync("/jonas/n", "./run_now", null, CancellationToken.None);
        var neverRunResult = neverRun.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        neverRunResult.ExitCode.ShouldBe(0);
        (neverRunStore.Items["n"].NextRunAt <= DateTime.UtcNow).ShouldBeTrue();
        neverRunStore.Items["n"].LastRunAt.ShouldBeNull();

        // run_now preserves an existing LastRunAt (it represents the last actual fire, not this trigger).
        var alreadyRunStore = new FakeScheduleStore();
        await alreadyRunStore.CreateAsync(SeedSchedule(id: "n", prompt: "p", nextRunAt: future, lastRunAt: lastRun));
        var alreadyRunFs = Build(alreadyRunStore);
        await alreadyRunFs.ExecAsync("/jonas/n", "./run_now", null, CancellationToken.None);
        alreadyRunStore.Items["n"].LastRunAt.ShouldBe(lastRun);

        var unknownCommandStore = new FakeScheduleStore();
        await unknownCommandStore.CreateAsync(SeedSchedule(id: "n", prompt: "p"));
        var unknownCommandFs = Build(unknownCommandStore);
        var unknownCommand = await unknownCommandFs.ExecAsync("/jonas/n", "ls -la", null, CancellationToken.None);
        var unknownExec = unknownCommand.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        unknownExec.ExitCode.ShouldBe(127);
        unknownExec.Stderr.ShouldContain("available: run_now");

        var ghostFs = Build();
        (await ghostFs.ExecAsync("/jonas/ghost", "./run_now", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Err>();
    }

    // A non-disk mount reaches the brace-expansion cap through the shared prologue; the caller
    // gets the invalid-argument envelope, not a raw ArgumentException.
    [Fact]
    public async Task Glob_TooManyBraceAlternatives_ReturnsInvalidArgumentEnvelope()
    {
        var fs = Build();
        var group = "{a,b,c,d,e,f,g,h,i}";

        var result = await fs.GlobAsync("", string.Concat(group, group, group), CancellationToken.None);

        result.TryGetValue(out _, out var error).ShouldBeFalse();
        error!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
    }

    // Build() freezes the clock at 2026-01-01; run_now must stamp that instant, not the wall clock.
    [Fact]
    public async Task Exec_RunNow_StampsNextRunAtFromTheInjectedClock()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule(id: "n", prompt: "p", nextRunAt: DateTime.UtcNow.AddDays(1)));
        var fs = Build(store);

        await fs.ExecAsync("/jonas/n", "./run_now", null, CancellationToken.None);

        store.Items["n"].NextRunAt.ShouldBe(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    // A create and a timing edit say when the schedule next runs, on the household's wall clock, so
    // a reply that states it reads it: with the turn at 01:09 on a Tuesday, a model told of a weekday
    // 08:15 schedule only that it was created answered that the first run was tomorrow.
    [Fact]
    public async Task Create_SaysWhenItFirstRuns_OnTheHouseholdsWallClock()
    {
        var fs = Build();

        var created = await fs.CreateAsync("/jonas/weather/schedule.json",
            """{"prompt":"tell me the weather","cron":"15 8 * * 1-5"}""", false, true, CancellationToken.None);

        created.ShouldBeOfType<FsResult<FsCreateResult>.Ok>().Value.Note
            .ShouldBe("It next runs on Thursday 2026-01-01 at 08:15, the household's time (test-plus2).");
    }

    [Fact]
    public async Task Edit_ThatChangesTheTiming_SaysWhenItNextRuns()
    {
        var fs = Build();
        await fs.CreateAsync("/jonas/weather/schedule.json",
            """{"prompt":"tell me the weather","cron":"15 8 * * 1-5"}""", false, true, CancellationToken.None);

        var edited = await fs.EditAsync("/jonas/weather/schedule.json",
            [new TextEdit("15 8 * * 1-5", "30 1 * * 1-5")], CancellationToken.None);

        edited.ShouldBeOfType<FsResult<FsEditResult>.Ok>().Value.Note
            .ShouldBe("It next runs on Friday 2026-01-02 at 01:30, the household's time (test-plus2).");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"signalr\", \" \"")]
    public async Task Create_ANamelessChannelToDeliverTo_IsRefused(string deliverTo)
    {
        var store = new FakeScheduleStore();

        var result = await Build(store).CreateAsync(
            "/jonas/wake/schedule.json", $$"""{"prompt":"p","cron":"0 8 * * *","deliverTo":[{{deliverTo}}]}""",
            false, true, CancellationToken.None);

        var refused = result.ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error;
        refused.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        refused.Message.ShouldContain("deliverTo");
        store.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Create_BareRunAt_InDstGap_ReturnsInvalidArgumentError()
    {
        // Europe/Madrid spring-forward 2027: 02:00 local → 03:00 (gap), so 02:30 does not exist.
        var madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
        var gapTime = new DateTime(2027, 3, 28, 2, 30, 0, DateTimeKind.Unspecified);

        // Precondition: verify our tz database actually has a gap at this instant.
        madrid.IsInvalidTime(gapTime).ShouldBeTrue("2027-03-28T02:30 must fall in the Europe/Madrid DST gap");

        var store = new FakeScheduleStore();
        var catalog = new MutableAgentCatalog();
        catalog.Replace([new AgentCatalogEntry("jonas", "Jonas", "general")]);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(madrid);
        var fs = new ScheduleFileSystem(store, catalog, new CronValidator(), clock).For(Caller("signalr", "fran"));

        var result = await fs.CreateAsync(
            "/jonas/wake/schedule.json",
            """{"prompt":"p","runAt":"2027-03-28T02:30:00"}""",
            false, true, CancellationToken.None);

        var err = result.ShouldBeOfType<FsResult<FsCreateResult>.Err>();
        err.Error.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        err.Error.Message.ShouldContain("daylight-saving gap");
    }

    // A caller-supplied pattern that backtracks catastrophically must end the search as a timeout
    // envelope, not stall the turn. The match timeout is injected tiny so it trips deterministically.
    [Fact]
    public async Task Search_PathologicalRegex_ReturnsTimeoutEnvelope()
    {
        var store = new FakeScheduleStore();
        await store.CreateAsync(SeedSchedule(prompt: new string('a', 60)), CancellationToken.None);
        var catalog = new MutableAgentCatalog();
        catalog.Replace([new AgentCatalogEntry("jonas", "Jonas", "general")]);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(_testZone);
        var fs = new ScheduleFileSystem(store, catalog, new CronValidator(), clock,
            regexMatchTimeout: TimeSpan.FromMilliseconds(1)).For(Caller("signalr", "fran"));

        var result = await fs.SearchAsync(
            "(a+)+b", regex: true, null, null, null, 10, 0,
            VfsTextSearchOutputMode.Content, CancellationToken.None);

        var error = result.ShouldBeOfType<FsResult<FsSearchResult>.Err>().Error;
        error.ErrorCode.ShouldBe(ToolError.Codes.Timeout);
    }
}