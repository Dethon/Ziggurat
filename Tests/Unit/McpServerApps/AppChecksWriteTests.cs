using Domain.Apps;
using McpServerApps.Checks;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// What a check makes of a /_vfs/<write> its preview's page was answered: a write made nowhere, or one refused
// with the tools' envelope (400 to 499), is a write of the report's; anything else is a failed request (null).
public class AppChecksWriteTests
{
    [Fact]
    public void AMockedRun_IsAWrite_WithItsPathAndWords()
    {
        var write = AppChecks.ReadWrite("run", 200, """{"path":"/ha/light.kitchen/turn_on","args":["brightness=50","two words"]}""",
            """{"stdout":"","stderr":"","exitCode":0,"mocked":true}""");

        write.ShouldNotBeNull();
        write.ShouldBe(new AppWriteEntry { Operation = "run", Path = "/ha/light.kitchen/turn_on", Args = write.Args, ExitCode = 0, Mocked = true });
        write.Args.ShouldBe(["brightness=50", "two words"]);
    }

    // A mocked run of an action not there ends as the real one would, and the entry says how.
    [Fact]
    public void AMockedRunOfAnActionNotThere_IsAWrite_ThatSaysItsExit() =>
        AppChecks.ReadWrite("run", 200, """{"path":"/ha/lock.front/explode"}""",
                """{"stdout":"","stderr":"command not found: explode","exitCode":127,"mocked":true}""")!
            .ExitCode.ShouldBe(127);

    // A run sent no words ran with none, as the agent reads it.
    [Fact]
    public void ARunNamingNoWords_IsAWriteOfNone() =>
        AppChecks.ReadWrite("run", 200, """{"path":"/ha/light.kitchen/turn_off"}""", """{"mocked":true}""")!.Args.ShouldBeEmpty();

    // Paths, never what the write would have put there.
    [Fact]
    public void AMockedMoveAndCreate_KeepTheirPaths_AndNothingTheyWrite()
    {
        var moved = AppChecks.ReadWrite("move", 200, """{"sourcePath":"/notes/a.md","destinationPath":"/notes/b.md"}""", """{"status":"ok","mocked":true}""");
        var created = AppChecks.ReadWrite("create", 200, """{"filePath":"/notes/a.md","content":"secret"}""", """{"status":"created","mocked":true}""");

        moved.ShouldBe(new AppWriteEntry { Operation = "move", Path = "/notes/a.md", Destination = "/notes/b.md", Mocked = true });
        created.ShouldBe(new AppWriteEntry { Operation = "create", Path = "/notes/a.md", Mocked = true });
    }

    // An answer that says nothing of being mocked (or was gone before it was read) is not called mocked.
    [Theory]
    [InlineData("""{"status":"success"}""")]
    [InlineData("""{"mocked":"yes"}""")]
    [InlineData("[]")]
    [InlineData(""""mocked"""")]
    [InlineData("not json")]
    [InlineData(null)]
    public void AnAnswerNotSayingMocked_IsAWriteNotCalledMocked(string? answer) =>
        AppChecks.ReadWrite("remove", 200, """{"path":"/notes/a.md"}""", answer)!.Mocked.ShouldBeNull();

    [Theory]
    [InlineData(422, "not_found")]
    [InlineData(429, "quota_exceeded")]
    public void AnEnvelope_IsARefusedWrite_WithItsCodeAndMessage(int status, string code)
    {
        var write = AppChecks.ReadWrite("edit", status, """{"filePath":"/notes/a.md","edits":[]}""",
            $$"""{"ok":false,"errorCode":"{{code}}","message":"No.","mocked":true}""");

        write.ShouldBe(new AppWriteEntry { Operation = "edit", Path = "/notes/a.md", ErrorCode = code, Message = "No." });
    }

    // The origin's 404 page, nobody answering (an envelope at 503 included), or a refusal that is no envelope.
    [Theory]
    [InlineData(404, "<!doctype html><title>Not found</title>")]
    [InlineData(503, """{"ok":false,"errorCode":"transient_dependency","message":"Nobody answered."}""")]
    [InlineData(422, """{"ok":true}""")]
    [InlineData(422, """{"ok":false,"errorCode":7,"message":"x"}""")]
    [InlineData(422, "[]")]
    [InlineData(422, null)]
    public void AnAnswerThatIsNoWrite_IsAFailedRequest(int status, string? answer) =>
        AppChecks.ReadWrite("create", status, """{"filePath":"/notes/a.md"}""", answer).ShouldBeNull();

    // An ask's answer on the preview names what its turn mocked: each entry is a write of the page's shape, under
    // the ask's status and text; an entry that is no write is left out, and an ask that wrote nothing lists nothing.
    [Fact]
    public void AnAsksMockedWrites_AreItsWrites_UnderItsStatusAndText()
    {
        var asked = AppChecks.ReadAskWrites(200, """{"text":"Copy the list"}""",
            """{"conversation":"c","text":"Done.","mockedWrites":[{"operation":"copy","path":"/notes/a.md","destination":"/notes/b.md","mocked":true},"""
            + """{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["on"],"mocked":true}]}""");

        asked.ShouldNotBeNull();
        asked.Status.ShouldBe(200);
        asked.Text.ShouldBe("Copy the list");
        asked.Writes.Select(w => (w.Operation, w.Path, w.Destination, string.Join(' ', w.Args ?? []), w.Mocked)).ShouldBe(
        [
            ("copy", "/notes/a.md", "/notes/b.md", "", true),
            ("run", "/ha/light.kitchen/turn_on", null, "on", true)
        ]);
    }

    [Theory]
    [InlineData("""{"conversation":"c","text":"Done."}""")]
    [InlineData("""{"conversation":"c","text":"Done.","mockedWrites":[]}""")]
    [InlineData("not json")]
    public void AnAskThatSaysNoWrites_ListsNothing(string answer) =>
        AppChecks.ReadAskWrites(200, """{"text":"Hi"}""", answer).ShouldBeNull();
}