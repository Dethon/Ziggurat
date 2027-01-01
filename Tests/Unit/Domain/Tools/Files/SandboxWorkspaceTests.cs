using System.Reflection;
using System.Text;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Infrastructure.Clients;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Files;

// The file tools never pass the launcher: they run in the server, which serves every conversation.
// So the mount as one caller sees it is where a conversation's files are kept its own — one
// `workspace` everybody spells alike, which is a different directory for each, beside the home they
// all share. Held here over a real disk, with the directory of every workspace listable, which the
// deployment's is not: the view must hold without that.
public sealed class SandboxWorkspaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sandbox-workspaces-").FullName;
    private readonly List<string> _wrote = [];
    private readonly List<string> _ran = [];
    private readonly List<CommandSession?> _sessions = [];
    private readonly SandboxFileSystem _sandbox;

    // Between a path's judgment and what is done there: the caller's first call makes its directory in between.
    private Action? _onWrote;

    public SandboxWorkspaceTests() => _sandbox = Over(In("tmps"));

    private SandboxFileSystem Over(string tmps)
    {
        var places = new SandboxDirectories(In("home"), In("workspace"), In("workspaces"), In("tmp"), tmps);
        new[] { places.Home, places.Workspace, places.Workspaces, places.Tmp, places.Tmps }.ToList()
            .ForEach(d => Directory.CreateDirectory(d));
        var runner = new Mock<ICommandRunner>();
        runner.Setup(r => r.Wrote(It.IsAny<string>())).Callback<string>(path =>
        {
            _wrote.Add(path);
            _onWrote?.Invoke();
        });
        runner.Setup(r => r.RunAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CommandSession?>(),
                It.IsAny<VfsBridgeGrant?>(), It.IsAny<CancellationToken>()))
            .Callback((string path, string _, int? _, CommandSession? session, VfsBridgeGrant? _, CancellationToken _) =>
            {
                _ran.Add(path);
                _sessions.Add(session);
            })
            .ReturnsAsync(FsError.NotFound<FsExecResult>("nothing ran"));
        return new SandboxFileSystem("sandbox", "a sandbox", new HomedClient(In("home")),
            new LibraryPathConfig(_root), runner.Object, places, Arriving.Aside);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private string In(params string[] segments) => Path.Combine([_root, .. segments]);

    private FileSystemBackendBase As(string conversation, SandboxFileSystem? sandbox = null) =>
        (sandbox ?? _sandbox).For(new FileSystemCaller(TestTurns.Of(conversation), null));

    private static string Key(string conversation) => ConversationKey.TryOf("jonas", conversation)!.Segment;

    [Fact]
    public void TheMount_PublishesTheOneWorkspaceEverybodySpells_AndTheHomeTheyShare()
    {
        _sandbox.Workspace.ShouldBe("workspace");
        _sandbox.Shared.ShouldBe("home");
    }

    [Fact]
    public async Task AFileInTheWorkspace_IsItsConversationsAlone_UnderTheSpellingEverybodyUses()
    {
        var created = await As("one").CreateAsync("workspace/notes.md", "mine", false, true, CancellationToken.None);

        created.TryGetValue(out var file, out _).ShouldBeTrue();
        file!.FilePath.ShouldBe("workspace/notes.md");
        File.ReadAllText(In("workspaces", Key("one"), "notes.md")).ShouldBe("mine");
        Read(await As("one").ReadAsync("workspace/notes.md", null, null, CancellationToken.None)).ShouldContain("mine");
        (await As("two").ReadAsync("workspace/notes.md", null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
    }

    // Made by the server's user and a command's to write in, so it is named to the runner as a file is.
    [Fact]
    public async Task ADirectoryInTheWorkspace_IsItsConversationsAlone_AndNamedToTheRunner()
    {
        (await As("one").MakeDirectoryAsync("workspace/a/b/", CancellationToken.None)).TryGetValue(out var made, out _).ShouldBeTrue();

        made!.Path.TrimEnd('/').ShouldBe("workspace/a/b");
        Directory.Exists(In("workspaces", Key("one"), "a", "b")).ShouldBeTrue();
        _wrote.Select(path => path.TrimEnd('/')).ShouldContain(In("workspaces", Key("one"), "a", "b"));
    }

    [Fact]
    public async Task AFileInTheHome_IsEveryConversations()
    {
        await As("one").CreateAsync("home/shared.md", "ours", false, true, CancellationToken.None);

        Read(await As("two").ReadAsync("home/shared.md", null, null, CancellationToken.None)).ShouldContain("ours");
    }

    // An absolute path is the container's own, where a command finds its workspace at the same name.
    [Fact]
    public async Task TheWorkspace_IsNamedByTheContainersPathToo()
    {
        await As("one").CreateAsync(In("workspace", "a.md"), "mine", false, true, CancellationToken.None);

        var info = await As("one").InfoAsync("workspace/a.md", CancellationToken.None);

        info.TryGetValue(out var found, out _).ShouldBeTrue();
        found!.Exists.ShouldBeTrue();
        found.Path.ShouldBe(In("workspace", "a.md"));
    }

    public static TheoryData<string> Operations =>
        [.. _reaching.Keys];

    // Another conversation's workspace is reached three ways, and every tool refuses each: by the
    // name it has on disk, through a link a command left in the home, and through one left in the
    // caller's own workspace. The server follows links as itself, so the judgment is on where the
    // path physically lands.
    [Theory]
    [MemberData(nameof(Operations))]
    public async Task AnothersWorkspace_IsRefusedToEveryTool_ByNameAndThroughALink(string operation)
    {
        await As("two").CreateAsync("workspace/secret.md", "theirs", false, true, CancellationToken.None);
        await As("one").CreateAsync("workspace/mine.md", "mine", false, true, CancellationToken.None);
        await As("one").CreateAsync("home/shared.md", "theirs, and everybody's", false, true, CancellationToken.None);
        // A link of theirs is theirs too, wherever it leads.
        File.CreateSymbolicLink(In("workspaces", Key("two"), "out.md"), In("home", "shared.md"));
        Directory.CreateSymbolicLink(In("home", "door"), In("workspaces", Key("two")));
        Directory.CreateSymbolicLink(In("workspaces", Key("one"), "door"), In("workspaces", Key("two")));

        foreach (var path in new[] { $"workspaces/{Key("two")}/secret.md", "home/door/secret.md", "workspace/door/secret.md", "workspace/door/out.md" })
        {
            var refused = await _reaching[operation](As("one"), path);

            refused.ShouldNotBeNull($"{operation} reached {path}");
            refused.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument, $"{operation} at {path}: {refused.Message}");
            refused.Message.ShouldContain("another conversation's own files");
            refused.Message.ShouldNotContain(Key("two"));
        }

        File.ReadAllText(In("workspaces", Key("two"), "secret.md")).ShouldBe("theirs");
        new FileInfo(In("workspaces", Key("two"), "out.md")).LinkTarget.ShouldBe(In("home", "shared.md"));
    }

    // A command makes the links, so what a file sent through them lands on is what was judged and nothing else.
    [Fact]
    public async Task AFileSentThroughALinkInALinkedDirectory_IsNeverWrittenIntoAnothersWorkspace()
    {
        await As("two").CreateAsync("workspace/notes.md", "theirs", false, true, CancellationToken.None);
        Directory.CreateDirectory(In("workspaces", Key("one"), "x", "y", "z"));
        Directory.CreateSymbolicLink(In("workspaces", Key("one"), "d"), "x/y/z");
        File.CreateSymbolicLink(In("workspaces", Key("one"), "x", "y", "z", "link"), $"../../{Key("two")}/notes.md");

        await As("one").WriteBlobAsync(
            new BlobPart("workspace/d/link", Convert.ToBase64String("mine"u8), Overwrite: true) { Transfer = "one", Last = true }, CancellationToken.None);

        (await File.ReadAllTextAsync(In("workspaces", Key("two"), "notes.md"))).ShouldBe("theirs");
        (await File.ReadAllTextAsync(In("workspaces", Key("one"), "x", Key("two"), "notes.md"))).ShouldBe("mine");
    }

    // However its name is spelled, what a move or a removal takes is the link, never what it leads to.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkNamedWithATrailingSlash_IsItselfWhatIsMovedOrDeleted(bool moves)
    {
        var one = As("one");
        await one.CreateAsync("home/real/notes.md", "kept", false, true, CancellationToken.None);
        Directory.CreateSymbolicLink(In("home", "link"), In("home", "real"));

        (moves
            ? Refusal(await one.MoveAsync("home/link/", "home/moved", false, true, CancellationToken.None))
            : Refusal(await one.DeleteAsync("home/link/", CancellationToken.None))).ShouldBeNull();

        File.ReadAllText(In("home", "real", "notes.md")).ShouldBe("kept");
        new DirectoryInfo(In("home", "link")).LinkTarget.ShouldBeNull();
        (new DirectoryInfo(In("home", "moved")).LinkTarget is not null).ShouldBe(moves);
    }

    // The deployment keeps everybody's /tmp beneath /run/sandbox, which is nobody's: taken whole, or written into, it
    // is every conversation's at once.
    [Theory]
    [InlineData("run")]
    [InlineData("run/sandbox")]
    [InlineData("home/door")]
    public async Task ADirectoryThatHoldsEverybodysTmp_IsNeitherTakenWholeNorWrittenInto(string holds)
    {
        var sandbox = Over(In("run", "sandbox", "tmp"));
        var (one, two) = (As("one", sandbox), As("two", sandbox));
        await two.CreateAsync("tmp/secret.md", "theirs", false, true, CancellationToken.None);
        await one.CreateAsync($"home/mine/{Path.GetRelativePath(holds is "run" ? "run" : "run/sandbox", "run/sandbox/tmp")}/{Key("two")}/secret.md",
            "mine", false, true, CancellationToken.None);
        Directory.CreateSymbolicLink(In("home", "door"), In("run", "sandbox"));

        ToolErrorResult?[] refused =
        [
            Refusal(await one.CopyAsync(holds, "home/all", false, true, CancellationToken.None)),
            Refusal(await one.CopyAsync("home/mine", holds, true, true, CancellationToken.None)),
            Refusal(await one.MoveAsync("home/mine", holds, true, true, CancellationToken.None)),
            .. holds is "home/door" ? [] : new[]
            {
                Refusal(await one.MoveAsync(holds, "home/all", false, true, CancellationToken.None)),
                Refusal(await one.DeleteAsync(holds, CancellationToken.None))
            }
        ];

        refused.ShouldAllBe(r => r != null && r.Message.Contains("another conversation's own files"));
        Directory.Exists(In("home", "all")).ShouldBeFalse();
        File.ReadAllText(In("run", "sandbox", "tmp", Key("two"), "secret.md")).ShouldBe("theirs");
    }

    // A command can point a link elsewhere once the path through it was judged: what is copied or moved is what was
    // judged, or nothing.
    [Theory]
    [InlineData("home/x", false)]
    [InlineData("home/d/secret.md", false)]
    [InlineData("home/d/secret.md", true)]
    public async Task ALinkPointedAtAnothersWorkspaceAfterItWasJudged_IsNotFollowed(string from, bool moves)
    {
        await As("two").CreateAsync("workspace/secret.md", "theirs", false, true, CancellationToken.None);
        Directory.CreateDirectory(In("home", "ours"));
        File.WriteAllText(In("home", "ours", "secret.md"), "ours");
        link("x", In("home", "ours", "secret.md"));
        link("d", In("home", "ours"));
        _onWrote = () =>
        {
            _onWrote = null;
            link("x", In("workspaces", Key("two"), "secret.md"));
            link("d", In("workspaces", Key("two")));
        };

        await (moves
            ? As("one").MoveAsync(from, "workspace/y", false, true, CancellationToken.None)
            : (Task)As("one").CopyAsync(from, "workspace/y", false, true, CancellationToken.None));

        _onWrote.ShouldBeNull();
        File.ReadAllText(In("workspaces", Key("two"), "secret.md")).ShouldBe("theirs");
        File.Exists(In("workspaces", Key("one"), "y")).ShouldBeFalse();

        void link(string name, string target)
        {
            File.Delete(In("home", name));
            File.CreateSymbolicLink(In("home", name), target);
        }
    }

    // A schedule's or watch's fire is a conversation of its own, and works where the conversation
    // that wrote it works: its file tools reach that workspace, and its command is run as the fire in
    // that workspace. A fire of something nobody recorded the writer of has its own.
    [Fact]
    public async Task AFire_WorksInTheWorkspaceOfTheConversationThatWroteIt()
    {
        await As("one").CreateAsync("workspace/notes.md", "for later", false, true, CancellationToken.None);
        var fire = _sandbox.For(new FileSystemCaller(
            TestTurns.Of("sched-9-1") with { WorkspaceOf = new ConversationRef("jonas", "one") }, null));

        var read = await fire.ReadAsync("workspace/notes.md", null, null, CancellationToken.None);
        await fire.ExecAsync("workspace", "ls", null, CancellationToken.None);
        var orphan = await As("sched-9-2").InfoAsync("workspace/notes.md", CancellationToken.None);

        Read(read).ShouldContain("for later");
        _sessions.ShouldHaveSingleItem().ShouldBe(new CommandSession(
            ConversationKey.TryOf("jonas", "sched-9-1")!, ConversationKey.TryOf("jonas", "one")!));
        orphan.ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value.Exists.ShouldBeFalse();
    }

    // /tmp is where a command leaves what it made, and the file tools are how the agent picks it up:
    // the same name for everybody, a directory of its own for each conversation. It is the session's,
    // so a fire has its own even where it shares its writer's workspace.
    [Fact]
    public async Task AFileInTmp_IsItsConversationsAlone_AndAFireHasItsOwn()
    {
        var created = await As("one").CreateAsync("tmp/chart.md", "mine", false, true, CancellationToken.None);
        var fire = _sandbox.For(new FileSystemCaller(
            TestTurns.Of("sched-9-1") with { WorkspaceOf = new ConversationRef("jonas", "one") }, null));

        created.TryGetValue(out var file, out _).ShouldBeTrue();
        file!.FilePath.ShouldBe("tmp/chart.md");
        File.ReadAllText(In("tmps", Key("one"), "chart.md")).ShouldBe("mine");
        _wrote.ShouldContain(In("tmps", Key("one")));
        Read(await As("one").ReadAsync(In("tmp", "chart.md"), null, null, CancellationToken.None)).ShouldContain("mine");
        (await As("two").InfoAsync("tmp/chart.md", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value.Exists.ShouldBeFalse();
        (await fire.InfoAsync("tmp/chart.md", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsInfoResult>.Ok>().Value.Exists.ShouldBeFalse();
    }

    // Another conversation's /tmp is its own as its workspace is: by the name it has on disk, and
    // through a link left in the caller's own workspace.
    [Fact]
    public async Task AnothersTmp_IsRefused_ByNameAndThroughALink()
    {
        await As("two").CreateAsync("tmp/secret.md", "theirs", false, true, CancellationToken.None);
        await As("one").CreateAsync("workspace/mine.md", "mine", false, true, CancellationToken.None);
        Directory.CreateSymbolicLink(In("workspaces", Key("one"), "door"), In("tmps", Key("two")));

        var byName = await As("one").ReadAsync($"tmps/{Key("two")}/secret.md", null, null, CancellationToken.None);
        var byLink = await As("one").ReadAsync("workspace/door/secret.md", null, null, CancellationToken.None);

        new[] { byName, byLink }.ShouldAllBe(r =>
            r is FsResult<FsReadResult>.Err && ((FsResult<FsReadResult>.Err)r).Error.Message.Contains("another conversation's own files"));
    }

    // The server has a /tmp of its own at the name every caller means its conversation's by: a walk
    // from the root shows none of it, nor any conversation's, and a walk of `tmp` shows the caller's.
    [Fact]
    public async Task AWalkFromTheRoot_ShowsNothingOfTheServersTmp_AndOneOfTmpShowsTheCallersOwn()
    {
        File.WriteAllText(In("tmp", "servers-own.md"), "the server's");
        await As("one").CreateAsync("tmp/mine.md", "mine", false, true, CancellationToken.None);
        await As("two").CreateAsync("tmp/theirs.md", "theirs", false, true, CancellationToken.None);

        var fromRoot = await As("one").GlobAsync("", "**/*.md", CancellationToken.None);
        var fromTmp = await As("one").GlobAsync("tmp", "**/*.md", CancellationToken.None);

        fromRoot.ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value.Entries
            .ShouldNotContain(e => e.Contains("servers-own") || e.Contains("mine.md") || e.Contains("theirs.md"));
        fromTmp.ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value.Entries.ShouldBe(["tmp/mine.md"]);
    }

    // A command's working directory is a path like any other. The launcher enters it as the
    // command's user, who cannot, so nothing is read either way; refused here it is refused by name,
    // and the caller's own workspace still goes down as the caller spelled it, for the launcher to
    // mount.
    [Fact]
    public async Task ACommand_IsNotStartedInAnothersWorkspace_AndIsHandedItsOwnAsSpelled()
    {
        await As("two").CreateAsync("workspace/secret.md", "theirs", false, true, CancellationToken.None);
        await As("one").CreateAsync("workspace/mine.md", "mine", false, true, CancellationToken.None);
        Directory.CreateSymbolicLink(In("home", "door"), In("workspaces", Key("two")));
        Directory.CreateSymbolicLink(In("workspaces", Key("one"), "door"), In("workspaces", Key("two")));

        var refused = await Task.WhenAll(new[] { $"workspaces/{Key("two")}", "home/door", "workspace/door", "/workspace/door/" }
            .Select(cwd => As("one").ExecAsync(cwd, "cat secret.md", null, CancellationToken.None)));
        await As("one").ExecAsync("workspace/sub", "ls", null, CancellationToken.None);

        refused.ShouldAllBe(r => r is FsResult<FsExecResult>.Err
                                 && ((FsResult<FsExecResult>.Err)r).Error.Message.Contains("another conversation's own files"));
        _ran.ShouldBe(["workspace/sub"]);
    }

    // The table above is the whole surface or it holds nothing: an operation the disk root gains
    // later is served past the view until the sandbox takes it, and this is what says so.
    [Fact]
    public void EveryOperationTheSandboxServes_IsOneTheViewTakes()
    {
        var operations = typeof(FileSystemBackendBase).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.IsVirtual && m.Name.EndsWith("Async", StringComparison.Ordinal))
            .Select(m => typeof(SandboxFileSystem).GetMethod(m.Name, [.. m.GetParameters().Select(p => p.ParameterType)])!)
            .Where(m => m.DeclaringType != typeof(FileSystemBackendBase))
            .ToList();

        operations.Where(m => m.DeclaringType != typeof(SandboxFileSystem)).Select(m => m.Name).ShouldBeEmpty();
        operations.Select(m => m.Name).Except(["ExecAsync"]).Order().ShouldBe(_reaching.Keys.Order());
    }

    // A walk from above the workspaces finds none of them, the caller's own included (it is walked
    // from `workspace`, where it is spelled as everybody spells it).
    [Fact]
    public async Task AWalkFromTheRoot_FindsNoWorkspace_AndOneFromTheWorkspaceSpellsItAsEverybodyDoes()
    {
        await As("two").CreateAsync("workspace/secret.md", "needle", false, true, CancellationToken.None);
        await As("one").CreateAsync("workspace/deep/mine.md", "needle", false, true, CancellationToken.None);
        await As("one").CreateAsync("home/shared.md", "needle", false, true, CancellationToken.None);

        var fromRoot = await As("one").GlobAsync("", "**/*.md", CancellationToken.None);
        var fromWorkspace = await As("one").GlobAsync("workspace", "**/*.md", CancellationToken.None);
        var searchedRoot = await As("one").SearchAsync("needle", false, null, "", null, 50, 0,
            VfsTextSearchOutputMode.FilesOnly, CancellationToken.None);
        var searchedWorkspace = await As("one").SearchAsync("needle", false, null, "workspace", null, 50, 0,
            VfsTextSearchOutputMode.FilesOnly, CancellationToken.None);

        Entries(fromRoot).ShouldBe(["home/shared.md"]);
        Entries(fromWorkspace).ShouldBe(["workspace/deep/mine.md"]);
        Files(searchedRoot).ShouldBe(["home/shared.md"]);
        Files(searchedWorkspace).ShouldBe(["workspace/deep/mine.md"]);
    }

    // What a conversation deletes from its workspace stays in it: the home's trash is everybody's.
    [Fact]
    public async Task AFileDeletedFromTheWorkspace_GoesToThatWorkspacesTrash_AndOneFromTheHomeToTheHomes()
    {
        await As("one").CreateAsync("workspace/mine.md", "mine", false, true, CancellationToken.None);
        await As("one").CreateAsync("home/shared.md", "ours", false, true, CancellationToken.None);

        var mine = await As("one").DeleteAsync("workspace/mine.md", CancellationToken.None);
        var shared = await As("one").DeleteAsync("home/shared.md", CancellationToken.None);

        mine.ShouldBeOfType<FsResult<FsRemoveResult>.Ok>().Value.OriginalPath.ShouldEndWith("workspace/mine.md");
        shared.ShouldBeOfType<FsResult<FsRemoveResult>.Ok>();
        Directory.GetFiles(In("workspaces", Key("one"), ".trash")).ShouldHaveSingleItem().ShouldEndWith("_mine.md");
        Directory.GetFiles(In("home", ".trash")).ShouldHaveSingleItem().ShouldEndWith("_shared.md");
    }

    // The server writes as a user of its own, so what it makes is named to the runner by where it is
    // on disk, the workspace's own directory first: a command must own its home.
    [Fact]
    public async Task AWriteToTheWorkspace_NamesTheDirectoryItMadeAndTheFile_WhereTheyAreOnDisk()
    {
        var one = As("one");
        await one.CreateAsync("workspace/a/x.md", "1", false, true, CancellationToken.None);
        await one.EditAsync("workspace/a/x.md", [new TextEdit("1", "2")], CancellationToken.None);
        await one.CopyAsync("workspace/a/x.md", "workspace/b/y.md", false, true, CancellationToken.None);
        await one.MoveAsync("workspace/b/y.md", "home/c/z.md", false, true, CancellationToken.None);
        await one.WriteBlobAsync(new BlobPart("workspace/d/blob.bin", Convert.ToBase64String([1, 2])), CancellationToken.None);
        await one.WriteBlobAsync(new BlobPart("home/e/blob.bin", Convert.ToBase64String([1, 2])), CancellationToken.None);

        _wrote.ShouldBe([
            In("workspaces", Key("one")),
            In("workspaces", Key("one"), "a", "x.md"),
            In("workspaces", Key("one"), "a", "x.md"),
            In("workspaces", Key("one"), "b", "y.md"),
            In("home", "c", "z.md"),
            In("workspaces", Key("one"), "d", "blob.bin"),
            In("home", "e", "blob.bin")
        ]);
    }

    // Handed to the command's user where it landed, and nothing before it has: no part of it is a file of anybody's yet.
    [Fact]
    public async Task AFileArrivingInParts_IsNamedOnce_WhenAllOfItHasCome()
    {
        await As("one").InfoAsync("workspace", CancellationToken.None);
        _wrote.Clear();

        await As("one").Held().WriteChunksAsync(
            "workspace/clip.mp4", new[] { "one", "two", "three" }.Select(part => new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(part))).ToAsyncEnumerable(),
            overwrite: true, createDirectories: true, CancellationToken.None);

        _wrote.ShouldBe([In("workspaces", Key("one"), "clip.mp4")]);
    }

    [Fact]
    public async Task ARefusalsHint_SpellsTheWorkspaceAsTheCallerDoesToo()
    {
        await As("one").CreateAsync("workspace/from/name", "a file", false, true, CancellationToken.None);
        await As("one").CreateAsync("workspace/to/name/file.txt", "in a directory", false, true, CancellationToken.None);

        var refused = (await As("one").CopyAsync("workspace/from", "workspace/to", true, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCopyResult>.Err>().Error;

        refused.Hint.ShouldNotBeNull().ShouldContain("'workspace/to/name'");
        refused.Hint.ShouldNotContain(Key("one"));
    }

    // The file tools run as a user of the server's own, so what a command keeps to its user is closed to them, and a
    // command that looks sees a file anybody could read.
    [SkippableTheory]
    [InlineData("workspace/kept.md")]
    [InlineData("home/kept.md")]
    [InlineData("tmp/kept.md")]
    public async Task AFileItsModeClosesToTheServer_IsRefusedWithWhatOpensIt(string path)
    {
        Skip.If(DiskModes.AreIgnored, "No modes hold this process");
        await As("one").CreateAsync(path, "kept", false, true, CancellationToken.None);

        var refusals = await DiskModes.WithAsync(_wrote[^1], UnixFileMode.None, async () => new[]
        {
            Refusal(await As("one").ReadAsync(path, null, null, CancellationToken.None)),
            Refusal(await As("one").ReadBlobAsync(path, 0, 16, CancellationToken.None)),
            Refusal(await As("one").SearchAsync("kept", false, path, null, null, 10, 0,
                VfsTextSearchOutputMode.Content, CancellationToken.None)),
            Refusal(await As("one").EditAsync(path, [new TextEdit("kept", "read")], CancellationToken.None)),
            Refusal(await As("one").CopyAsync(path, "home/copy.md", false, true, CancellationToken.None))
        });

        refusals.ShouldAllBe(refused => refused != null
            && refused.ErrorCode == ToolError.Codes.PermissionDenied && refused.Hint!.Contains("`chmod g+r`"));
    }

    // The disk says of what is in there that nothing is.
    [SkippableTheory]
    [MemberData(nameof(Operations))]
    public async Task WhatIsInADirectoryItsModeCloses_IsSaidToBeClosed_AndNotMissing(string operation)
    {
        Skip.If(DiskModes.AreIgnored, "No modes hold this process");
        await As("one").CreateAsync("workspace/private/kept.md", "kept", false, true, CancellationToken.None);
        await As("one").CreateAsync("workspace/mine.md", "mine", false, true, CancellationToken.None);

        var refused = await DiskModes.WithAsync(In("workspaces", Key("one"), "private"), UnixFileMode.None,
            () => _reaching[operation](As("one"), "workspace/private/kept.md"));

        refused.ShouldNotBeNull();
        refused.ErrorCode.ShouldBe(ToolError.Codes.PermissionDenied);
        refused.Hint.ShouldNotBeNull().ShouldContain("`chmod g+rx`");
        $"{refused.Message} {refused.Hint}".ShouldNotContain(Key("one"));
    }

    [Fact]
    public async Task AMoveBetweenTheWorkspaceAndTheHome_ReportsBothAsTheCallerSpelledThem()
    {
        await As("one").CreateAsync("workspace/draft.md", "done", false, true, CancellationToken.None);

        var moved = await As("one").MoveAsync("workspace/draft.md", "home/final.md", false, true, CancellationToken.None);

        var result = moved.ShouldBeOfType<FsResult<FsMoveResult>.Ok>().Value;
        result.Source.ShouldBe("workspace/draft.md");
        result.Destination.ShouldBe("home/final.md");
        File.ReadAllText(In("home", "final.md")).ShouldBe("done");
    }

    // The server's own instance acts for nobody, and nobody has a workspace or a say in the home.
    [Fact]
    public async Task TheMountAsNobody_ServesNoFile()
    {
        var refused = await _sandbox.InfoAsync("home", CancellationToken.None);

        refused.ShouldBeOfType<FsResult<FsInfoResult>.Err>().Error.ShouldBe(SandboxFileSystem.NoConversation);
    }

    private static string Read(FsResult<FsReadResult> read) => read.ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content;

    private static IReadOnlyList<string> Entries(FsResult<FsGlobResult> glob) =>
        glob.ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value.Entries;

    private static IReadOnlyList<string> Files(FsResult<FsSearchResult> search) =>
        [.. search.ShouldBeOfType<FsResult<FsSearchResult>.Ok>().Value.Results.Select(r => r.File)];

    // Each operation aimed at one path, answering the refusal it got, or null where it was served.
    private static readonly Dictionary<string, Func<FileSystemBackendBase, string, Task<ToolErrorResult?>>> _reaching = new()
    {
        ["ReadAsync"] = async (fs, path) => Refusal(await fs.ReadAsync(path, null, null, CancellationToken.None)),
        ["InfoAsync"] = async (fs, path) => Refusal(await fs.InfoAsync(path, CancellationToken.None)),
        ["CreateAsync"] = async (fs, path) => Refusal(await fs.CreateAsync(path, "x", true, true, CancellationToken.None)),
        ["MakeDirectoryAsync"] = async (fs, path) => Refusal(await fs.MakeDirectoryAsync(path, CancellationToken.None)),
        ["EditAsync"] = async (fs, path) =>
            Refusal(await fs.EditAsync(path, [new TextEdit("theirs", "ours")], CancellationToken.None)),
        ["GlobAsync"] = async (fs, path) =>
            Refusal(await fs.GlobAsync(Path.GetDirectoryName(path)!, "*", CancellationToken.None)),
        ["SearchAsync"] = async (fs, path) => Refusal(await fs.SearchAsync("theirs", false, path, null, null, 10, 0,
            VfsTextSearchOutputMode.Content, CancellationToken.None))
            ?? Refusal(await fs.SearchAsync("theirs", false, null, Path.GetDirectoryName(path), null, 10, 0,
                VfsTextSearchOutputMode.Content, CancellationToken.None)),
        ["MoveAsync"] = async (fs, path) => Refusal(await fs.MoveAsync(path, "home/taken.md", false, true, CancellationToken.None))
            ?? Refusal(await fs.MoveAsync("workspace/mine.md", path, false, true, CancellationToken.None)),
        ["DeleteAsync"] = async (fs, path) => Refusal(await fs.DeleteAsync(path, CancellationToken.None)),
        ["CopyAsync"] = async (fs, path) =>
            Refusal(await fs.CopyAsync(path, "home/taken.md", true, true, CancellationToken.None))
            ?? Refusal(await fs.CopyAsync("workspace/mine.md", path, true, true, CancellationToken.None)),
        ["ReadBlobAsync"] = async (fs, path) => Refusal(await fs.ReadBlobAsync(path, 0, 16, CancellationToken.None)),
        ["WriteBlobAsync"] = async (fs, path) =>
            Refusal(await fs.WriteBlobAsync(new BlobPart(path, Convert.ToBase64String([1]), Overwrite: true), CancellationToken.None))
    };

    private static ToolErrorResult? Refusal<T>(FsResult<T> result) where T : class =>
        result is FsResult<T>.Err refused ? refused.Error : null;

    // The home's trash is under the server's own home (compose sets it); here that is the test's.
    private sealed class HomedClient(string home) : LocalFileSystemClient
    {
        protected override string TrashDirectory => Path.Combine(home, TrashFolderName);
    }
}