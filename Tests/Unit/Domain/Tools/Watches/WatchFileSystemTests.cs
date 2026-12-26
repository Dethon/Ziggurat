using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Watches;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Watches;

// Everything between a path under /watchers and the keeper of the watch, over a keeper that is nobody's in
// particular: what the home and Sugary each know of a watch is their own tests'.
public class WatchFileSystemTests
{
    private const string Low = """
        {"name":"Low","triggers":[{"trigger":"low"}],"effects":[{"kind":"prompt","prompt":"Say so"}]}
        """;

    private static readonly FileSystemCaller _onVoice = new(
        new ConversationContext("jonas", "conv-1", "fran", new ReplyTarget("voice", "conv-1", "kitchen-01")), null, "a-delegation");

    private readonly FakeKeeper _keeper = new();

    private FileSystemBackendBase Mount(FileSystemCaller? caller = null) => new FakeWatches(_keeper).For(caller ?? _onVoice);

    [Fact]
    public async Task AWatch_IsWrittenListedReadReplacedEditedAndRemoved()
    {
        var mount = Mount();

        var created = Ok(await mount.CreateAsync("low/watch.json", Low, false, true, CancellationToken.None));
        created.Status.ShouldBe("created");
        created.FilePath.ShouldBe("low/watch.json");
        Ok(await mount.GlobAsync("", "**/*", CancellationToken.None)).Entries.ShouldBe(["low/", "low/status.json", "low/watch.json"]);
        Ok(await mount.GlobAsync("", "*/", CancellationToken.None)).Entries.ShouldBe(["low/"]);
        Ok(await mount.ReadAsync("low/watch.json", null, null, CancellationToken.None)).Content
            .ShouldBe(NumberedLines(_keeper.Watches["low"].Spec.ToJson()));
        Ok(await mount.ReadAsync("low/status.json", null, null, CancellationToken.None)).Content.ShouldBe("1: {\n2:   \"spent\": false\n3: }");

        Ok(await mount.CreateAsync("low/watch.json", Low.Replace("Low", "Lower"), true, true, CancellationToken.None)).Status.ShouldBe("replaced");
        var edited = Ok(await mount.EditAsync("low/watch.json", [new TextEdit("\"Lower\"", "\"Lowest\"")], CancellationToken.None));
        edited.Status.ShouldBe("edited");
        edited.TotalOccurrencesReplaced.ShouldBe(1);
        _keeper.Watches["low"].Spec.Name.ShouldBe("Lowest");

        var removed = Ok(await mount.DeleteAsync("low", CancellationToken.None));
        removed.Message.ShouldBe("it was forgotten");
        _keeper.Watches.ShouldBeEmpty();
    }

    // The bytes are the file under the numbers, which is what a sandbox command writes back.
    [Fact]
    public async Task TheBytesOfAWatch_AreItsFileWithNoLineNumbers()
    {
        Ok(await Mount().CreateAsync("low/watch.json", Low, false, true, CancellationToken.None));

        var bytes = Ok(await Mount().ReadBlobAsync("low/watch.json", 0, 10_000, CancellationToken.None));

        System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(bytes.ContentBase64)).ShouldBe(_keeper.Watches["low"].Spec.ToJson());
        Error(await Mount().ReadBlobAsync("high/watch.json", 0, 10_000, CancellationToken.None)).ErrorCode.ShouldBe(ToolError.Codes.NotFound);
    }

    // What a file leaves out is the writer's on a new watch and the watch's own on a rewrite, whoever writes it:
    // where it answers, who it is for, and the agent that runs it. The keeper hears who is calling and what was
    // signed for them.
    [Fact]
    public async Task ARewrite_KeepsTheAgentTheDeliveryAndTheUserTheFileLeavesOut()
    {
        Ok(await Mount().CreateAsync("low/watch.json", Low.Replace("\"name\"", "\"userId\":\"fran\",\"name\""), false, true, CancellationToken.None));
        _keeper.Watches["low"].DeliverTo.ShouldBe(["voice:kitchen-01"]);
        _keeper.Writer.ShouldBe(_onVoice);

        var jack = new FileSystemCaller(new ConversationContext("jack", "conv-2", "laura", new ReplyTarget("telegram", "conv-2")), null);
        Ok(await Mount(jack).CreateAsync("low/watch.json", Low, true, true, CancellationToken.None));

        var kept = _keeper.Watches["low"];
        (kept.AgentId, kept.UserId, kept.DeliverTo!.Single()).ShouldBe(("jonas", "fran", "voice:kitchen-01"));
        _keeper.Writer.ShouldBe(jack);
    }

    [Fact]
    public async Task ANewWatchNamingNoUser_LeavesTheKeeperToNameTheWriter()
    {
        Ok(await Mount().CreateAsync("low/watch.json", Low, false, true, CancellationToken.None));

        _keeper.Watches["low"].UserId.ShouldBeNull();
    }

    [Fact]
    public async Task ACallWithNoAgentBehindIt_WritesNothing()
    {
        Error(await Mount(FileSystemCaller.Nobody).CreateAsync("low/watch.json", Low, false, true, CancellationToken.None))
            .ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);

        _keeper.Watches.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARefusedFile_NamesTheFieldAndTheSkillThatTeachesIt()
    {
        var refused = Error(await Mount().CreateAsync("low/watch.json", Low.Replace("name", "nme"), false, true, CancellationToken.None));

        refused.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        refused.Message.ShouldContain("unknown field 'nme'");
        refused.Hint.ShouldNotBeNull().ShouldContain("the fake-watches skill");
    }

    [Fact]
    public async Task WhatTheKeeperSaysOfAWatchItKept_IsTheWritesNote()
    {
        _keeper.Note = "kept, but not paused";

        Ok(await Mount().CreateAsync("low/watch.json", Low, false, true, CancellationToken.None)).Note.ShouldBe(_keeper.Note);
        Ok(await Mount().EditAsync("low/watch.json", [new TextEdit("\"Low\"", "\"Lower\"")], CancellationToken.None)).Note.ShouldBe(_keeper.Note);
    }

    [Fact]
    public async Task AWatchThatIsThere_IsReplacedOnlyWhenAskedTo()
    {
        Ok(await Mount().CreateAsync("low/watch.json", Low, false, true, CancellationToken.None));

        var refused = Error(await Mount().CreateAsync("low/watch.json", Low, false, true, CancellationToken.None));

        refused.ErrorCode.ShouldBe(ToolError.Codes.AlreadyExists);
        refused.Hint.ShouldNotBeNull().ShouldContain("overwrite=true");
    }

    // One the caller may not see is not there for them, but its id is taken, whatever overwrite says.
    [Fact]
    public async Task AWatchOutOfView_IsNotFound_AndItsIdIsTaken()
    {
        _keeper.Hidden = "low";
        var mount = Mount();

        Error(await mount.ReadAsync("low/watch.json", null, null, CancellationToken.None)).ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        Error(await mount.EditAsync("low/watch.json", [new TextEdit("a", "b")], CancellationToken.None)).ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        Error(await mount.DeleteAsync("low", CancellationToken.None)).ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        Error(await mount.CreateAsync("low/watch.json", Low, true, true, CancellationToken.None)).ErrorCode.ShouldBe(ToolError.Codes.AlreadyExists);
        Ok(await mount.InfoAsync("/low", CancellationToken.None)).ShouldBe(new FsInfoResult { Exists = false, Path = "/low", Hidden = true });
    }

    // The keeper's own refusal is the answer everywhere it is asked.
    [Fact]
    public async Task AKeeperThatRefuses_IsHeardOnEveryOperation()
    {
        _keeper.Refusal = ToolError.Result(ToolError.Codes.TransientDependency, "the keeper is away");
        var mount = Mount();

        ToolErrorResult[] refusals =
        [
            Error(await mount.GlobAsync("", "*", CancellationToken.None)),
            Error(await mount.InfoAsync("low", CancellationToken.None)),
            Error(await mount.ReadAsync("low/watch.json", null, null, CancellationToken.None)),
            Error(await mount.ReadBlobAsync("low/watch.json", 0, 10, CancellationToken.None)),
            Error(await mount.CreateAsync("low/watch.json", Low, false, true, CancellationToken.None)),
            Error(await mount.EditAsync("low/watch.json", [new TextEdit("a", "b")], CancellationToken.None)),
            Error(await mount.DeleteAsync("low", CancellationToken.None))
        ];

        refusals.ShouldAllBe(r => r == _keeper.Refusal);
    }

    [Theory]
    [InlineData("", true, true)]
    [InlineData("low", true, true)]
    [InlineData("low/watch.json", true, false)]
    [InlineData("low/status.json", true, false)]
    [InlineData("low/other.json", false, null)]
    [InlineData("high", false, null)]
    [InlineData("not an id/watch.json", false, null)]
    public async Task AStat_SaysWhatIsAtThePath(string path, bool exists, bool? isDirectory)
    {
        Ok(await Mount().CreateAsync("low/watch.json", Low, false, true, CancellationToken.None));

        Ok(await Mount().InfoAsync(path, CancellationToken.None))
            .ShouldBe(new FsInfoResult { Exists = exists, Path = path, IsDirectory = isDirectory });
    }

    [Theory]
    [InlineData("", ToolError.Codes.InvalidArgument)]
    [InlineData("low", ToolError.Codes.InvalidArgument)]
    [InlineData("low/other.json", ToolError.Codes.NotFound)]
    [InlineData("high/watch.json", ToolError.Codes.NotFound)]
    [InlineData("high/status.json", ToolError.Codes.NotFound)]
    [InlineData("not an id/watch.json", ToolError.Codes.NotFound)]
    public async Task AReadOfNoFile_IsRefused(string path, string code)
    {
        Ok(await Mount().CreateAsync("low/watch.json", Low, false, true, CancellationToken.None));

        Error(await Mount().ReadAsync(path, null, null, CancellationToken.None)).ErrorCode.ShouldBe(code);
    }

    // The one file written is a watch.json under a slug; every other path says so and asks the keeper nothing.
    [Theory]
    [InlineData("low/status.json", ToolError.Codes.UnsupportedOperation, "read-only: status.json is rendered from the fake's note")]
    [InlineData("low", ToolError.Codes.UnsupportedOperation, "the one writable file of a watch")]
    [InlineData("low/other.json", ToolError.Codes.UnsupportedOperation, "the one writable file of a watch")]
    [InlineData("not an id/watch.json", ToolError.Codes.InvalidArgument, "'not an id' is not a valid watch id")]
    public async Task ACreateAnywhereButAWatchFile_IsRefused(string path, string code, string says)
    {
        _keeper.Refusal = ToolError.Result(ToolError.Codes.InternalError, "asked");

        var refused = Error(await Mount().CreateAsync(path, Low, true, true, CancellationToken.None));

        refused.ErrorCode.ShouldBe(code);
        refused.Message.ShouldContain(says);
    }

    [Theory]
    [InlineData("low/status.json")]
    [InlineData("low/other.json")]
    [InlineData("")]
    public async Task ADeleteOfWhatIsNoWatch_IsRefused(string path)
    {
        Ok(await Mount().CreateAsync("low/watch.json", Low, false, true, CancellationToken.None));

        Error(await Mount().DeleteAsync(path, CancellationToken.None)).ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);
        _keeper.Watches.Keys.ShouldBe(["low"]);
    }

    private static string NumberedLines(string text) =>
        string.Join("\n", text.Split('\n').Select((line, index) => $"{index + 1}: {line}"));

    private static T Ok<T>(FsResult<T> result) where T : class =>
        result.ShouldBeOfType<FsResult<T>.Ok>(result is FsResult<T>.Err e ? e.Error.Message : null).Value;

    private static ToolErrorResult Error<T>(FsResult<T> result) where T : class =>
        result.ShouldBeOfType<FsResult<T>.Err>().Error;

    private sealed record FakeSpec : WatchSpec
    {
        public JsonArray Triggers { get; init; } = [];
        public JsonArray Effects { get; init; } = [];

        public override IReadOnlyList<string> Prompts => [];

        public static FakeSpec Parse(string content) => Read(content, (name, watch) => new FakeSpec
        {
            Name = name,
            Triggers = ListOf(watch, "triggers", "").DeepClone().AsArray(),
            Effects = ListOf(watch, "effects", "").DeepClone().AsArray()
        });

        protected override (JsonArray Triggers, JsonArray Conditions, JsonArray Effects) Lists() =>
            (Triggers.DeepClone().AsArray(), [], Effects.DeepClone().AsArray());
    }

    private sealed record FakeWatch(string Id, string AgentId, FakeSpec Spec) : IKeptWatch<FakeSpec>
    {
        public IReadOnlyList<string>? DeliverTo => Spec.DeliverTo;

        public string? UserId => Spec.UserId;
    }

    private sealed class FakeWatches(FakeKeeper keeper) : WatchFileSystem<FakeSpec, FakeWatch>(keeper)
    {
        public override string FilesystemName => "fake-watches";

        public override string DescribeMount => "A test's watches.";
    }

    private sealed class FakeKeeper : IWatchKeeper<FakeSpec, FakeWatch>
    {
        public Dictionary<string, FakeWatch> Watches { get; } = [];

        // An id somebody else keeps, out of every caller's view.
        public string? Hidden { get; set; }

        public ToolErrorResult? Refusal { get; set; }

        public string? Note { get; set; }

        public FileSystemCaller? Writer { get; private set; }

        public string Skill => "fake-watches";

        public string Original => "the fake's note";

        public FakeSpec Parse(string content) => FakeSpec.Parse(content);

        public Task<FsResult<IReadOnlyList<string>>> ListAsync(FileSystemCaller caller, CancellationToken ct) =>
            Answer<IReadOnlyList<string>>(() => [.. Watches.Keys]);

        public Task<FsResult<WatchFound<FakeWatch>>> FindAsync(FileSystemCaller caller, string id, CancellationToken ct) =>
            Answer<WatchFound<FakeWatch>>(() =>
                id == Hidden ? new WatchFound<FakeWatch>.OutOfView()
                : Watches.TryGetValue(id, out var watch) ? new WatchFound<FakeWatch>.Kept(watch)
                : new WatchFound<FakeWatch>.Free());

        public Task<FsResult<JsonObject>> StatusAsync(FileSystemCaller caller, FakeWatch watch, CancellationToken ct) =>
            Answer(() => new JsonObject { ["spent"] = false });

        public Task<FsResult<WatchWritten>> WriteAsync(
            FileSystemCaller caller, WatchWrite<FakeSpec, FakeWatch> write, CancellationToken ct) => Answer(() =>
        {
            Writer = caller;
            Watches[write.Id] = new FakeWatch(write.Id, write.AgentId, write.Spec);
            return new WatchWritten(Note);
        });

        public Task<FsResult<WatchRemoved>> RemoveAsync(FileSystemCaller caller, FakeWatch watch, CancellationToken ct) => Answer(() =>
        {
            Watches.Remove(watch.Id);
            return new WatchRemoved("it was forgotten");
        });

        private Task<FsResult<T>> Answer<T>(Func<T> answer) where T : class =>
            Task.FromResult<FsResult<T>>(Refusal is null ? new FsResult<T>.Ok(answer()) : new FsResult<T>.Err(Refusal));
    }
}