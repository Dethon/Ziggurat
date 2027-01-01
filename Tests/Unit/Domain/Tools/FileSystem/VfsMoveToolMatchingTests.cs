using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Infrastructure.Clients;
using Shouldly;
using Tests.Unit.Domain.Tools.Files;

namespace Tests.Unit.Domain.Tools.FileSystem;

// Many things moved by one call: what of a directory matches a pattern goes into another, under its own name.
public sealed class VfsMoveToolMatchingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("matching-move-").FullName;
    private readonly VirtualFileSystemRegistry _registry = new();

    public VfsMoveToolMatchingTests()
    {
        foreach (var name in new[] { "vault", "sandbox" })
        {
            Directory.CreateDirectory(Path.Combine(_root, name));
            _registry.Mount(new FileSystemMount(name, $"/{name}", name), new DiskFileSystem(
                name, name, new LocalFileSystemClient(), new LibraryPathConfig(Path.Combine(_root, name)), Arriving.Aside).Held());
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task EachPattern_TakesWhatItMatches_IntoADirectoryMadeForIt()
    {
        Written("vault/Inbox/iberdrola enero.pdf", "vault/Inbox/endesa enero.pdf", "vault/Inbox/notas.md");

        var moved = await MoveAsync("/vault/Inbox", "/vault/Facturas/2026", "iberdrola*", "endesa*");

        moved["status"]!.GetValue<string>().ShouldBe("ok");
        moved["summary"]!["transferred"]!.GetValue<int>().ShouldBe(2);
        Held("vault").ShouldBe(["Facturas/2026/endesa enero.pdf", "Facturas/2026/iberdrola enero.pdf", "Inbox/notas.md"]);
    }

    [Fact]
    public async Task ADirectoryThatMatches_GoesWhole_AndWhatIsInItIsNotMovedOnItsOwn()
    {
        Written("vault/Inbox/viaje/billetes.pdf", "vault/Inbox/viaje/hotel/reserva.pdf", "vault/Inbox/suelto.pdf");

        var moved = await MoveAsync("/vault/Inbox", "/vault/Archivo", "**/*");

        moved["summary"]!["transferred"]!.GetValue<int>().ShouldBe(2);
        Held("vault").ShouldBe(["Archivo/suelto.pdf", "Archivo/viaje/billetes.pdf", "Archivo/viaje/hotel/reserva.pdf"]);
    }

    // `*` names the directory they go into where that is beside them: it stays.
    [Fact]
    public async Task TheDestinationItself_IsNeverMoved_NorWhatIsInItAlready()
    {
        Written("vault/Inbox/a.md", "vault/Inbox/Hecho/b.md");

        var moved = await MoveAsync("/vault/Inbox", "/vault/Inbox/Hecho", "**/*.md", "*");

        moved["summary"]!["transferred"]!.GetValue<int>().ShouldBe(1);
        Held("vault").ShouldBe(["Inbox/Hecho/a.md", "Inbox/Hecho/b.md"]);
    }

    [Fact]
    public async Task WhatCannotGo_IsNamed_AndTheRestGoes()
    {
        Written("vault/Inbox/a.md", "vault/Inbox/b.md", "vault/Hecho/a.md");

        var moved = await MoveAsync("/vault/Inbox", "/vault/Hecho", "*.md");

        moved["status"]!.GetValue<string>().ShouldBe("partial");
        moved["summary"]!["transferred"]!.GetValue<int>().ShouldBe(1);
        moved["summary"]!["failed"]!.GetValue<int>().ShouldBe(1);
        var entry = moved["entries"]!.AsArray().ShouldHaveSingleItem()!;
        entry["source"]!.GetValue<string>().ShouldBe("/vault/Inbox/a.md");
        entry["error"]!.GetValue<string>().ShouldContain("already exists");
        Held("vault").ShouldBe(["Hecho/a.md", "Hecho/b.md", "Inbox/a.md"]);
    }

    [Fact]
    public async Task ToAnotherFilesystem_EachIsCarriedOver_AndLeavesItsOwn()
    {
        Written("vault/Inbox/a.csv", "vault/Inbox/datos/b.csv", "vault/Inbox/c.md");

        var moved = await MoveAsync("/vault/Inbox", "/sandbox/work", "*.csv", "datos");

        moved["status"]!.GetValue<string>().ShouldBe("ok");
        Held("vault").ShouldBe(["Inbox/c.md"]);
        Held("sandbox").ShouldBe(["work/a.csv", "work/datos/b.csv"]);
    }

    // A listing holds so many: the rest is for the same call again, which finds them where they were.
    [Fact]
    public async Task MoreThanOneListingHolds_IsSaid_AndTheSameCallAgainTakesTheRest()
    {
        Written([.. Enumerable.Range(0, GlobFilesTool.FileResultCap + 5).Select(n => $"vault/Inbox/{n:000}.md")]);

        var first = await MoveAsync("/vault/Inbox", "/vault/Hecho", "*.md");
        var second = await MoveAsync("/vault/Inbox", "/vault/Hecho", "*.md");

        first["summary"]!["transferred"]!.GetValue<int>().ShouldBe(GlobFilesTool.FileResultCap);
        first["note"]!.GetValue<string>().ShouldContain("again");
        second["summary"]!["transferred"]!.GetValue<int>().ShouldBe(5);
        second["note"].ShouldBeNull();
    }

    [Theory]
    [InlineData("*.pdf", ToolError.Codes.NotFound)]
    [InlineData(" ", ToolError.Codes.InvalidArgument)]
    [InlineData("../*", ToolError.Codes.InvalidArgument)]
    public async Task APatternThatNamesNothing_MovesNothing(string pattern, string code)
    {
        Written("vault/Inbox/a.md");

        var refused = await MoveAsync("/vault/Inbox", "/vault/Hecho", pattern);

        refused["errorCode"]!.GetValue<string>().ShouldBe(code);
        Held("vault").ShouldBe(["Inbox/a.md"]);
    }

    [Fact]
    public async Task IntoAFile_NothingGoes()
    {
        Written("vault/Inbox/a.md", "vault/Hecho");

        var refused = await MoveAsync("/vault/Inbox", "/vault/Hecho", "*.md");

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.AlreadyExists);
        Held("vault").ShouldBe(["Hecho", "Inbox/a.md"]);
    }

    [Fact]
    public async Task IntoADirectoryThatIsNotThere_NothingGoes_WhereNoneIsToBeMade()
    {
        Written("vault/Inbox/a.md");

        var refused = await new VfsMoveTool(_registry).RunAsync("/vault/Inbox", "/vault/Hecho", ["*.md"], createDirectories: false);

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound);
        Held("vault").ShouldBe(["Inbox/a.md"]);
    }

    // No pattern at all is the move of one thing, as ever: its destination is its new path.
    [Fact]
    public async Task WithAnEmptyList_TheSourceItselfIsMoved()
    {
        Written("vault/Inbox/a.md");

        (await MoveAsync("/vault/Inbox", "/vault/Entrada"))["status"]!.GetValue<string>().ShouldBe("ok");

        Held("vault").ShouldBe(["Entrada/a.md"]);
    }

    // A mount that moves many by itself is handed them whole: one change there, whose one undo is its own to tell.
    [Theory]
    [InlineData(new string[0], "from_domain = 'x.example'")]
    [InlineData(new[] { "2026-*", "~k3f9" }, null)]
    [InlineData(new[] { "2026-*" }, "not is_read")]
    public async Task OnAMountWithATableToMoveBy_TheMountMovesThemItself(string[] patterns, string? where)
    {
        var post = Post();

        var moved = await new VfsMoveTool(_registry).RunAsync("/post/a/in", "/post/a/Facturas", patterns, where, createDirectories: false);

        post.Asked.ShouldHaveSingleItem().ShouldBe($"/a/in > /a/Facturas [{string.Join(",", patterns)}] {where} False");
        moved["summary"]!["transferred"]!.GetValue<int>().ShouldBe(7);
        moved["summary"]!["failed"]!.GetValue<int>().ShouldBe(1);
        (moved["status"]!.GetValue<string>(), moved["note"]!.GetValue<string>()).ShouldBe(("partial", "Undo it with ./undo o1."));
        (moved["source"]!.GetValue<string>(), moved["destination"]!.GetValue<string>()).ShouldBe(("/post/a/in", "/post/a/Facturas"));
    }

    // Never left out of account: a condition nobody answers would move everything its patterns match.
    [Fact]
    public async Task AConditionWhereNoTableAnswersIt_MovesNothing_AndSaysWhereOneDoes()
    {
        Post();
        Written("vault/Inbox/a.md");

        var refused = await new VfsMoveTool(_registry).RunAsync("/vault/Inbox", "/vault/Hecho", ["*.md"], "size > 10");

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.UnsupportedOperation);
        refused["message"]!.GetValue<string>().ShouldContain("/vault");
        refused["hint"]!.GetValue<string>().ShouldContain("patterns");
        refused["hint"]!.GetValue<string>().ShouldContain("/post (`letters`)");
        Held("vault").ShouldBe(["Inbox/a.md"]);
    }

    [Fact]
    public async Task AConditionOnWhatLeavesItsMount_MovesNothing()
    {
        var post = Post();

        var refused = await new VfsMoveTool(_registry).RunAsync("/post/a/in", "/vault/Hecho", where: "not is_read");

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.UnsupportedOperation);
        refused["message"]!.GetValue<string>().ShouldContain("within /post");
        post.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABlankCondition_IsNone()
    {
        Written("vault/Inbox/a.md");

        (await new VfsMoveTool(_registry).RunAsync("/vault/Inbox", "/vault/Hecho", ["*.md"], " "))["status"]!.GetValue<string>().ShouldBe("ok");
    }

    private PostOffice Post()
    {
        var post = new PostOffice();
        _registry.Mount(new FileSystemMount("post", "/post", "Letters.") { MoveTable = post.MoveTable }, post.Held());
        return post;
    }

    private sealed class PostOffice : FileSystemBackendBase
    {
        public List<string> Asked { get; } = [];

        public override string FilesystemName => "post";
        public override string DescribeMount => "Letters.";
        public override string MoveTable => "letters";

        public override Task<FsResult<FsMoveMatchingResult>> MoveMatchingAsync(
            string sourcePath, string destinationPath, MoveSelection which, bool createDirectories, CancellationToken ct)
        {
            Asked.Add($"/{sourcePath.Trim('/')} > /{destinationPath.Trim('/')} [{string.Join(",", which.Patterns)}] {which.Where} {createDirectories}");
            return Task.FromResult<FsResult<FsMoveMatchingResult>>(new FsResult<FsMoveMatchingResult>.Ok(
                new FsMoveMatchingResult { Moved = 7, Failed = 1, Note = "Undo it with ./undo o1." }));
        }
    }

    private Task<JsonNode> MoveAsync(string source, string destination, params string[] patterns) =>
        new VfsMoveTool(_registry).RunAsync(source, destination, patterns);

    private void Written(params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(_root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }
    }

    private IReadOnlyList<string> Held(string mount) =>
    [
        .. Directory.EnumerateFiles(Path.Combine(_root, mount), "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(Path.Combine(_root, mount), file))
            .Order(StringComparer.Ordinal)
    ];
}