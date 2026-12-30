using Domain.Apps;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// What the actions beside a publish say and do of a conversation's own files: history, restore, diff and rollback.
public sealed class AppsCopiesRestoredTests : AppsWorkingCopiesBase
{
    private static string NameOf(AppsConversation conversation) => WorkingCopyName.Of(conversation.Turn.Workspace);

    // What another conversation has not published is found from this one, or the person asking for it here is told
    // there is none.
    [Fact]
    public async Task History_NamesWhatOtherConversationsHaveNotPublished_AndNotItsOwn()
    {
        var before = await _other.RunAsync("glucose", "./history");
        await _one.WriteAsync("/glucose/one.js", "one");

        var others = await _other.RunAsync("glucose", "./history");
        var own = await _one.RunAsync("glucose", "./history");

        before.ShouldNotContain("other conversation");
        others.ShouldContain($"  {NameOf(_one)}  ");
        others.ShouldContain($"with jonas, made from {await ServedAsync()} (served)");
        own.ShouldBe(before);
    }

    [Fact]
    public async Task ARestoreOfAnotherConversationsName_BringsItsFilesHere_AndLeavesItsOwn()
    {
        await _one.WriteAsync("/glucose/one.js", "one");
        await _one.RemoveAsync("/glucose/old.js");
        await _other.WriteAsync("/glucose/other.js", "other");

        var restored = await _other.RunAsync("glucose", $"./restore {NameOf(_one)}");

        restored.ShouldContain(NameOf(_one));
        restored.ShouldContain("./restore ", customMessage: "what this conversation's files held is not lost");
        (await _other.ReadAsync("/glucose/one.js")).ShouldBe("one");
        (await _other.ReadAsync("/glucose/old.js")).ShouldBeNull();
        (await _other.ReadAsync("/glucose/other.js")).ShouldBeNull();
        (await _other.RunAsync("glucose", "./publish")).ShouldStartWith("published ");
        (await _one.ReadAsync("/glucose/one.js")).ShouldBe("one");
        // The very work it holds is served, so there is nothing to bring in and nothing to publish.
        (await _one.RunAsync("glucose", "./publish")).ShouldStartWith("nothing changed since ");
    }

    // Made from a version since replaced, they are as far behind here as they were there.
    [Fact]
    public async Task ARestoreOfFilesThatAreBehind_IsBehindHereToo()
    {
        await _one.WriteAsync("/glucose/one.js", "one");
        await _other.WriteAsync("/glucose/other.js", "other");
        await _other.RunAsync("glucose", "./publish");

        await _other.RunAsync("glucose", $"./restore {NameOf(_one)}");

        (await _other.RefusedAsync("glucose", "./publish")).ShouldContain("./update");
        await _other.RunAsync("glucose", "./update");
        (await _other.ReadAsync("/glucose/other.js")).ShouldBe("other");
        (await _other.ReadAsync("/glucose/one.js")).ShouldBe("one");
    }

    [Fact]
    public async Task ARestoreOfANameNobodyHas_IsRefused_AndSoIsItsOwn()
    {
        await _one.WriteAsync("/glucose/one.js", "one");

        (await _one.RefusedAsync("glucose", $"./restore {NameOf(_other)}")).ShouldContain("./history");
        (await _one.RefusedAsync("glucose", $"./restore {NameOf(_one)}")).ShouldContain("this conversation's own");

        (await _one.ReadAsync("/glucose/one.js")).ShouldBe("one");
    }

    // Back at the served version there is nothing of its own left, so it goes on seeing whatever is served.
    [Fact]
    public async Task ARestoreToTheServedVersion_EndsTheConversationsOwnFiles_BehindOrNot()
    {
        await _other.WriteAsync("/glucose/other.js", "other");
        await _one.WriteAsync("/glucose/one.js", "one");
        await _one.RunAsync("glucose", "./publish");

        var restored = await _other.RunAsync("glucose", "./restore");
        await _one.WriteAsync("/glucose/later.js", "later");
        await _one.RunAsync("glucose", "./publish");

        (await _other.ReadAsync("/glucose/other.js")).ShouldBeNull();
        (await _other.ReadAsync("/glucose/later.js")).ShouldBe("later");
        var kept = System.Text.RegularExpressions.Regex.Match(restored, "kept as ([0-9a-f]{7,})").Groups[1].Value;
        await _other.RunAsync("glucose", $"./restore {kept}");
        (await _other.ReadAsync("/glucose/other.js")).ShouldBe("other");
        (await _other.RefusedAsync("glucose", "./publish")).ShouldContain("./update");
    }

    // Held against what they were made from: against what is served they would differ by the other's work too.
    [Fact]
    public async Task ADiffOfFilesThatAreBehind_ListsWhatThisConversationChanged_AndSaysTheyAreBehind()
    {
        await _other.WriteAsync("/glucose/other.js", "other");
        await _one.WriteAsync("/glucose/one.js", "one");
        await _one.RunAsync("glucose", "./publish");

        var differs = await _other.RunAsync("glucose", "./diff");
        var history = await _other.RunAsync("glucose", "./history");

        differs.ShouldContain("other.js");
        differs.ShouldNotContain("one.js");
        differs.ShouldContain("./update");
        history.ShouldContain("./update");
        (await _other.RunAsync("glucose", $"./diff {await ServedAsync()}")).ShouldContain("one.js");
    }

    // A rollback is as much a new version served as a publish is: what was made from the one it left is brought to it,
    // the work it took back included.
    [Fact]
    public async Task ARollback_LeavesOtherConversationsBehind_AndAnUpdateTakesBackWhatItDid()
    {
        var first = await ServedAsync();
        await _one.WriteAsync("/glucose/broken.js", "broken");
        await _one.RunAsync("glucose", "./publish");
        await _other.WriteAsync("/glucose/other.js", "other");

        await _one.RunAsync("glucose", $"./rollback {first}");
        var refused = await _other.RefusedAsync("glucose", "./publish");
        await _other.RunAsync("glucose", "./update");

        refused.ShouldContain(first);
        (await _one.ReadAsync("/glucose/broken.js")).ShouldBeNull();
        (await _other.ReadAsync("/glucose/broken.js")).ShouldBeNull();
        (await _other.ReadAsync("/glucose/other.js")).ShouldBe("other");
        (await _other.RunAsync("glucose", "./publish")).ShouldStartWith("published ");
    }
}