using System.Text;
using System.Text.Json;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Extensions;
using Domain.Skills;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Unit.Domain.Skills;

namespace Tests.Unit.Domain.Conversations;

// A conversation as files its own model looks things up in, once a summary stands for the start of it.
public class ConversationFileSystemTests
{
    private static readonly TimeZoneInfo _zone = TimeZoneInfo.CreateCustomTimeZone("house", TimeSpan.FromHours(1), "house", "house");

    [Fact]
    public async Task EachTurn_IsAFile_OfWhatWasSaid_EachCallWithItsAnswer_AndTheReply()
    {
        var asked = Person("where is the invoice?");
        asked.SetSenderId("Alex");
        asked.SetTimestamp(new DateTimeOffset(2026, 12, 30, 9, 5, 0, TimeSpan.Zero));
        asked.SetAttachments([new AttachmentReference { Id = "a", FileName = "scan.pdf", MediaType = "application/pdf", SizeBytes = 3 }]);
        var mount = Of(
            new(ChatRole.System, "rules"), Person("hola"), new(ChatRole.Assistant, "Hi."), asked,
            new(ChatRole.Assistant, [new TextReasoningContent("hm"), new TextContent("Looking."), Call("c1", "look", ("path", "/vault"), ("deep", true))]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", Json("""{"content":"1: a\n2: b","matches":[{"line":3,"text":"é"}],"none":[]}"""))]),
            new(ChatRole.Assistant, "In /vault/invoice.pdf."));

        (await ListedAsync(mount)).ShouldBe(["/0001.md", "/0002.md"]);
        (await TextAsync(mount, "0001.md")).ShouldBe("hola\n\n[You]\nHi.");
        (await TextAsync(mount, "0002.md")).ShouldBe(
            """
            [Current time: 2026-12-30 10:05:00 +01:00] Message from Alex:
            where is the invoice?
            [Attached: scan.pdf]

            [You]
            Looking.

            [You called look]
            path: /vault
            deep: true

            [look answered]
            content:
            1: a
            2: b
            matches:
              - line: 3
                text: é
            none: []

            [You]
            In /vault/invoice.pdf.
            """.ReplaceLineEndings("\n"));
    }

    // What is already before the model, what it wrote of the conversation itself, and what nobody said.
    [Fact]
    public async Task WhatWouldOnlyRepeatItself_IsLeftOut()
    {
        var continues = Person("go on from where you stopped");
        continues.MarkContinuation();
        var compact = Person("/compact");
        compact.MarkCompaction();
        var mount = Of(
            [
                Person("turn it on"), .. SkillLoadTool.AsLoaded([TestSkills.Home], "preload-1a2b3c4d"), new(ChatRole.Assistant, "On"),
                continues, new(ChatRole.Assistant, "and bright."),
                compact, new(ChatRole.Assistant, "A summary of the lamp."),
                Person("which lamp?"),
                new(ChatRole.Assistant, [Call("s1", FileSystemToolFeature.Callable(VfsTextSearchTool.Name), ("query", "lamp"), ("path", "/conversation"))]),
                new(ChatRole.Tool, [new FunctionResultContent("s1", Json("""{"results":[{"file":"/conversation/0001.md","text":"lamp lamp"}]}"""))]),
                new(ChatRole.Assistant, "The one in the hall.")
            ]);

        (await ListedAsync(mount)).ShouldBe(["/0001.md", "/0002.md"]);
        var first = await TextAsync(mount, "0001.md");
        first.ShouldContain($"skillName: {TestSkills.Home.Name}");
        first.ShouldNotContain("Call the house.");
        first.ShouldNotContain("go on from where you stopped");
        first.ShouldEndWith("[You]\nOn\n\n[You]\nand bright.");
        var second = await TextAsync(mount, "0002.md");
        second.ShouldContain("query: lamp");
        second.ShouldNotContain("lamp lamp");
        second.ShouldEndWith("The one in the hall.");
    }

    // Some providers number their calls afresh in every reply.
    [Fact]
    public async Task ACallsAnswer_IsTheNextUnderItsId_AndACallNobodyAnsweredSaysSo()
    {
        var mount = Of(
            Person("go"),
            new(ChatRole.Assistant, [Call("call_0", "look", ("at", "first"))]), new(ChatRole.Tool, [new FunctionResultContent("call_0", "one")]),
            new(ChatRole.Assistant, [Call("call_0", "look", ("at", "second"))]), new(ChatRole.Tool, [new FunctionResultContent("call_0", "two")]),
            new(ChatRole.Assistant, [Call("call_1", "look", ("at", "third"))]));

        (await TextAsync(mount, "0001.md")).ShouldBe(
            "go\n\n[You called look]\nat: first\n\n[look answered]\none\n\n[You called look]\nat: second\n\n[look answered]\ntwo"
            + "\n\n[You called look]\nat: third\n\n[look has not answered]");
    }

    // A string a page cut through an emoji: read as it is, it throws at whoever looks.
    [Fact]
    public async Task HalfOfACharacter_IsNoReasonNotToReadTheRest()
    {
        var mount = Of(
            Person("go"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "write", new Dictionary<string, object?> { ["text"] = Json("\"cut \\ud83d\"") })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", Json("""{"said":"also \ud83d"}"""))]));

        var text = await TextAsync(mount, "0001.md");

        text.ShouldContain("text: cut \ufffd");
        text.ShouldContain("said: also \ufffd");
    }

    [Fact]
    public async Task ASearch_FindsTheLineOfAnAnswer_AndTheReadGoesOnFromThere()
    {
        var log = string.Join('\n', Enumerable.Range(1, 1_200).Select(n => n == 700 ? "error CS1002: ; expected" : $"line {n}"));
        var mount = Of(
            Person("build it"), new(ChatRole.Assistant, [Call("c1", "build")]), new(ChatRole.Tool, [new FunctionResultContent("c1", log)]),
            new(ChatRole.Assistant, "It failed."), Person("again"), new(ChatRole.Assistant, "Done."));

        var everywhere = Ok(await mount.SearchAsync("CS1002", false, null, "", null, 50, 0, VfsTextSearchOutputMode.Content, default));
        everywhere.FilesSearched.ShouldBe(2);
        var found = everywhere.Results.ShouldHaveSingleItem();
        found.File.ShouldBe("/0001.md");
        var line = found.Matches.ShouldHaveSingleItem().Line;

        var read = Ok(await mount.ReadAsync("0001.md", line, 1, default));
        read.Content.ShouldBe($"{line}: error CS1002: ; expected");
        var whole = Ok(await mount.ReadAsync("0001.md", null, null, default));
        whole.Content.Split('\n').Length.ShouldBe(500);
        whole.Truncated.ShouldBeTrue();
        whole.Suggestion.ShouldNotBeNull().ShouldContain("offset=501");

        Ok(await mount.SearchAsync("Done", false, "0001.md", null, null, 50, 0, VfsTextSearchOutputMode.Content, default)).TotalMatches.ShouldBe(0);
        Ok(await mount.SearchAsync("Done", false, null, "", "0002*", 50, 0, VfsTextSearchOutputMode.Content, default)).TotalMatches.ShouldBe(1);
    }

    [Fact]
    public async Task AFile_SaysItsSizeAndWhenItWasAsked_AndItsBytesAreItsText()
    {
        var asked = Person("año");
        asked.SetTimestamp(new DateTimeOffset(2026, 12, 30, 9, 5, 0, TimeSpan.Zero));
        var mount = Of(asked);

        var info = Ok(await mount.InfoAsync("0001.md", default));
        var bytes = await mount.BytesOfAsync("0001.md");

        (info.Exists, info.IsDirectory).ShouldBe((true, false));
        info.Size.ShouldBe(bytes.Length);
        info.LastModified.ShouldNotBeNull().ShouldStartWith("2026-12-30T09:05:00");
        Encoding.UTF8.GetString(bytes).ShouldEndWith("año");
        Ok(await mount.InfoAsync("", default)).IsDirectory.ShouldBe(true);
        Ok(await mount.InfoAsync("0002.md", default)).Exists.ShouldBeFalse();
    }

    [Fact]
    public async Task WhatIsNotThere_IsNotFound_AndNothingCanBeWritten()
    {
        var mount = Of(Person("hola"));

        Code(await mount.ReadAsync("0002.md", null, null, default)).ShouldBe(ToolError.Codes.NotFound);
        Code(await mount.ReadBlobAsync("0002.md", 0, 10, default)).ShouldBe(ToolError.Codes.NotFound);
        Code(await mount.SearchAsync("x", false, null, "0002.md", null, 50, 0, VfsTextSearchOutputMode.Content, default)).ShouldBe(ToolError.Codes.NotFound);
        FileSystemOperations.SupportedBy(typeof(ConversationFileSystem)).ShouldAllBe(operation => !operation.Changes);
    }

    private static ConversationFileSystem Of(params ChatMessage[] line) => new(() => Task.FromResult<IReadOnlyList<ChatMessage>>(line), _zone);

    private static async Task<IReadOnlyList<string>> ListedAsync(ConversationFileSystem mount) => Ok(await mount.GlobAsync("", "**/*", default)).Entries;

    private static async Task<string> TextAsync(ConversationFileSystem mount, string file) => Encoding.UTF8.GetString(await mount.BytesOfAsync(file));

    private static T Ok<T>(FsResult<T> result) where T : class => result.ShouldBeOfType<FsResult<T>.Ok>().Value;

    private static string Code<T>(FsResult<T> result) where T : class => result.ShouldBeOfType<FsResult<T>.Err>().Error.ErrorCode;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static ChatMessage Person(string text) => new(ChatRole.User, text);

    private static FunctionCallContent Call(string id, string name, params (string Name, object? Value)[] arguments) =>
        new(id, name, arguments.ToDictionary(a => a.Name, a => a.Value));
}