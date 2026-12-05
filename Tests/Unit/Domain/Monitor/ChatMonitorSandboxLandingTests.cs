using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Extensions;
using Domain.Monitor;
using Domain.Tools.FileSystem;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Tests.Unit.Domain;

namespace Tests.Unit.Domain.Monitor;

// Where an agent has a sandbox, an attachment is not only something the model can look at but a
// real file it can work on. The upload store is never mounted, so the sandbox is the only
// filesystem where an attachment appears as a file to the model (ADR 0021).
public class ChatMonitorSandboxLandingTests
{
    private static readonly AttachmentReference _photo = new()
    {
        Id = "7-42/abc",
        FileName = "photo.png",
        MediaType = "image/png",
        SizeBytes = 4
    };

    private static readonly AttachmentReference _ledger = new()
    {
        Id = "7-42/ghi",
        FileName = "ledger.csv",
        MediaType = "text/csv",
        SizeBytes = 4
    };

    private static readonly AttachmentReference _sameNameAgain = new()
    {
        Id = "7-42/def",
        FileName = "photo.png",
        MediaType = "image/png",
        SizeBytes = 4
    };

    // The Telegram intake passes the Bot API's sender-supplied document name straight through, so
    // the landing seam is where a hostile name must stop: the sandbox jail's root is the container
    // root, and a name with "../" segments composes a write target containment cannot refuse.
    [Fact]
    public async Task AFileNameWithDotDotSegments_LandsInsideThePerMessageDirectory()
    {
        var sandbox = new RecordingSandbox();
        var agent = AgentWith(sandbox);

        await RunAsync(agent, _photo with
        {
            Id = "7-42/jkl",
            FileName = "../../../home/sandbox_user/.profile"
        });

        var written = sandbox.Writes.ShouldHaveSingleItem();
        written.Path.ShouldStartWith("/home/sandbox_user/uploads/7-42/");
        written.Path.ShouldNotContain("..");
        written.Path.ShouldEndWith("/.profile");
    }

    // The sandbox refuses a write that names no conversation, so the monitor lands a message's files as
    // the turn it is starting: the context it stamped on the message, handed to the mount.
    [Fact]
    public async Task AFile_IsLandedAsTheTurnsOwnConversation()
    {
        var sandbox = new RecordingSandbox();

        await RunAsync(AgentWith(sandbox), _photo);

        var caller = sandbox.Callers.ShouldHaveSingleItem().ShouldNotBeNull();
        (caller.AgentId, caller.ConversationId).ShouldBe(("jonas", "7:42"));
    }

    // A separator inside a filename would silently create subdirectories under the landing
    // directory — or escape it, spelled with backslashes — so only the last segment is a name.
    [Theory]
    [InlineData("reports/q3.pdf", "reports")]
    [InlineData(@"..\..\evil.sh", "\\")]
    public async Task AFileNameCarryingSeparators_LandsAsItsLastSegmentAlone(
        string hostileName, string neverInThePath)
    {
        var sandbox = new RecordingSandbox();
        var agent = AgentWith(sandbox);

        await RunAsync(agent, _photo with { Id = "7-42/jkl", FileName = hostileName });

        var written = sandbox.Writes.ShouldHaveSingleItem();
        written.Path.ShouldStartWith("/home/sandbox_user/uploads/7-42/");
        written.Path.ShouldEndWith($"/{hostileName.Split('/', '\\').Last()}");
        written.Path.ShouldNotContain(neverInThePath);
    }

    // A name that sanitization empties still lands as a file rather than failing or writing the
    // directory itself.
    [Fact]
    public async Task AFileNameThatIsNothingButSeparators_StillLandsUnderAName()
    {
        var sandbox = new RecordingSandbox();
        var agent = AgentWith(sandbox);

        await RunAsync(agent, _photo with { Id = "7-42/jkl", FileName = "///" });

        var written = sandbox.Writes.ShouldHaveSingleItem();
        written.Path.ShouldStartWith("/home/sandbox_user/uploads/7-42/");
        written.Path.ShouldEndWith("/attachment");
    }

    // The mount says where it can be written and landing puts the file there. The mount point is
    // the container root, which the image never made writable, so a target built from it lands
    // nothing at all (ADR 0025). The virtual path is recorded on the message rather than written
    // into its text: hydration is what names the path to the model, so the transcript a person
    // reads never grows an internal path.
    [Fact]
    public async Task TheTarget_SitsUnderTheWorkspaceTheMountDeclared_AndTheMessageCarriesItsVirtualPath()
    {
        var sandbox = new RecordingSandbox();
        var agent = AgentWith(sandbox);

        await RunAsync(agent, _photo);

        var written = sandbox.Writes.ShouldHaveSingleItem();
        written.Path.ShouldStartWith("/home/sandbox_user/uploads/7-42/");
        written.Bytes.ShouldBe([1, 2, 3, 4]);

        agent.ReceivedMessages.TryDequeue(out var messages).ShouldBeTrue();
        var message = messages!.Single();
        var path = message.GetSandboxPaths().ShouldHaveSingleItem();
        path.ShouldStartWith("/sandbox/home/sandbox_user/uploads/");
        path.ShouldContain("/uploads/7-42/");
        path.ShouldEndWith("/photo.png");

        string.Join("", message.Contents.OfType<TextContent>().Select(c => c.Text))
            .ShouldNotContain("/sandbox/");
    }

    // Falling back to the mount root is the silent failure this exists to remove, so a mount that
    // can run something but declares nowhere to write it lands nothing, and names every file it
    // could not place.
    [Fact]
    public async Task AnExecCapableMountThatDeclaresNoWorkspace_LandsNothing()
    {
        var sandbox = new RecordingSandbox();
        var agent = AgentWith(sandbox, workspace: null);

        await RunAsync(agent, _photo, _ledger);

        sandbox.Writes.ShouldBeEmpty();
        agent.ReceivedMessages.TryDequeue(out var messages).ShouldBeTrue();
        var message = messages!.Single();
        message.GetSandboxPaths().ShouldBeNull();
        message.GetLandingFailures().ShouldBe(["photo.png", "ledger.csv"]);
    }

    // The per-message directory is what removes collisions: sending scan.pdf twice in one
    // conversation does not lose the first one, and nothing is renamed.
    [Fact]
    public async Task TwoFilesWithTheSameNameInOneConversation_BothSurvive()
    {
        var sandbox = new RecordingSandbox();
        var agent = AgentWith(sandbox);

        await RunAsync(agent, [_photo], [_sameNameAgain]);

        sandbox.Writes.Count.ShouldBe(2);
        sandbox.Writes.Select(w => w.Path).Distinct().Count().ShouldBe(2);
        sandbox.Writes.ShouldAllBe(w => w.Path.EndsWith("/photo.png"));
    }

    // The per-message directory separates one message's files from another's. Within one message
    // two files can still share a name, and there the second gets a directory of its own rather
    // than overwriting the first — the model must not be told two files exist where one does.
    [Fact]
    public async Task TwoFilesWithTheSameNameInOneMessage_BothSurviveAndAreNamedApart()
    {
        var sandbox = new RecordingSandbox();
        var agent = AgentWith(sandbox);

        await RunAsync(agent, _photo, _sameNameAgain);

        sandbox.Writes.Count.ShouldBe(2);
        sandbox.Writes.Select(w => w.Path).Distinct().Count().ShouldBe(2);
        sandbox.Writes.ShouldAllBe(w => w.Path.EndsWith("/photo.png"));

        agent.ReceivedMessages.TryDequeue(out var messages).ShouldBeTrue();
        messages!.Single().GetSandboxPaths()!.Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task AFailedSandboxWrite_LeavesTheTurnIntactAndTheAttachmentStillReachesTheModel()
    {
        var sandbox = new RecordingSandbox { Throws = true };
        var agent = AgentWith(sandbox);

        await RunAsync(agent, _photo);

        agent.ReceivedMessages.TryDequeue(out var messages).ShouldBeTrue();
        var message = messages!.Single();
        message.GetAttachments().ShouldBe([_photo]);
        message.GetSandboxPaths().ShouldBeNull();
        // What did not land is named on the message, so the step that tells the model where the files
        // are can also tell it which ones are missing.
        message.GetLandingFailures().ShouldBe(["photo.png"]);
    }

    // A partly landed message is where a bare count would make the model guess which file it lost.
    [Fact]
    public async Task APartlyLandedMessage_NamesOnlyTheFilesThatFailedAndStillReportsTheOthers()
    {
        var sandbox = new RecordingSandbox { FailsFor = "ledger.csv" };
        var agent = AgentWith(sandbox);

        await RunAsync(agent, _photo, _ledger);

        agent.ReceivedMessages.TryDequeue(out var messages).ShouldBeTrue();
        var message = messages!.Single();
        message.GetSandboxPaths().ShouldHaveSingleItem().ShouldEndWith("/photo.png");
        message.GetLandingFailures().ShouldBe(["ledger.csv"]);
    }

    // The whole way an archive goes: landed like any file, then named to the model beside its path
    // and never fetched as bytes, since no model reads one.
    [Fact]
    public async Task AnArchive_IsLanded_AndReachesTheModelAsItsPathAlone()
    {
        var sandbox = new RecordingSandbox();
        var agent = AgentWith(sandbox);
        var archive = _ledger with { Id = "7-42/zip", FileName = "data.zip", MediaType = "application/zip" };

        await RunAsync(agent, archive);

        sandbox.Writes.ShouldHaveSingleItem().Path.ShouldEndWith("/data.zip");
        agent.ReceivedMessages.TryDequeue(out var messages).ShouldBeTrue();
        var landed = messages!.Single();
        var fetched = new List<string>();
        var sent = await AttachmentHydration.ApplyAsync(
            [landed], new RecordingSource(fetched), null, new ReadImageContext(null, null),
            AttachmentHydration.DefaultMaxPictures, AttachmentHydration.DefaultMaxPictureBytes, CancellationToken.None);

        fetched.ShouldBeEmpty();
        var request = sent.Single();
        request.Contents.OfType<DataContent>().ShouldBeEmpty();
        var text = string.Join("\n", request.Contents.OfType<TextContent>().Select(c => c.Text));
        text.ShouldContain("data.zip");
        text.ShouldContain(AttachmentLanding.Describe(landed.GetSandboxPaths()!, AttachmentLanding.ShownHere.None));
    }

    // Steers that go in together are one turn but each its own message: each lands under its own key, so
    // two of them sending a file of one name both keep it.
    [Fact]
    public async Task SteersThatGoInTogether_EachLandTheirFilesApart()
    {
        var sandbox = new RecordingSandbox();
        var agent = AgentWith(sandbox);
        var channel = new FakeChannelConnection
        {
            ChannelId = "signalr",
            Receipts = reply => reply.IsComplete && reply.TurnKey is not ("steer-1" or "steer-2")
                ? ReplyReceipt.None with { SteeredTogether = ["steer-1", "steer-2"] }
                : ReplyReceipt.None
        };
        var message = MonitorTestMocks.CreateChannelMessage(conversationId: "7:42", channelId: "signalr", agentId: "jonas");
        channel.WriteMessage(message with { Content = "look it up" });
        channel.WriteMessage(message with { Content = "this one", Steer = true, TurnKey = "steer-1", Attachments = [_photo] });
        channel.WriteMessage(message with { Content = "and this", Steer = true, TurnKey = "steer-2", Attachments = [_sameNameAgain] });
        channel.Attachments[_photo.Id] = [1, 2, 3, 4];
        channel.Attachments[_sameNameAgain.Id] = [1, 2, 3, 4];
        channel.Complete();

        await MonitorOver(channel, agent).Monitor(CancellationToken.None);

        sandbox.Writes.Count.ShouldBe(2);
        sandbox.Writes.Select(w => w.Path).Distinct().Count().ShouldBe(2);
        agent.ReceivedMessages.TryDequeue(out _).ShouldBeTrue();
        agent.ReceivedMessages.TryDequeue(out var together).ShouldBeTrue();
        together!.Select(m => m.Text).ShouldBe(["this one", "and this"]);
    }

    private static FakeAiAgent AgentWith(RecordingSandbox sandbox, string? workspace = "home/sandbox_user")
    {
        var agent = MonitorTestMocks.CreateAgent();
        agent.FileSystemRegistry = new StubRegistry(sandbox, workspace);
        return agent;
    }

    private static Task RunAsync(FakeAiAgent agent, params AttachmentReference[] attachments)
        => RunAsync(agent, [attachments]);

    private static async Task RunAsync(
        FakeAiAgent agent, params IReadOnlyList<AttachmentReference>[] messageAttachments)
    {
        var messages = messageAttachments
            .Select(attachments => MonitorTestMocks.CreateChannelMessage(
                conversationId: "7:42", channelId: "signalr", agentId: "jonas") with
            {
                Attachments = attachments
            })
            .ToArray();
        var channel = MonitorTestMocks.CreateChannel("signalr", messages);
        foreach (var attachment in messageAttachments.SelectMany(a => a))
        {
            channel.Attachments[attachment.Id] = [1, 2, 3, 4];
        }

        await MonitorOver(channel, agent).Monitor(CancellationToken.None);
    }

    private static ChatMonitor MonitorOver(FakeChannelConnection channel, FakeAiAgent agent) => new(
        [channel],
        MonitorTestMocks.CreateAgentFactory(agent),
        MonitorTestMocks.CreateThreadResolver(),
        new Mock<IMetricsPublisher>().Object,
        null,
        new Mock<ILogger<ChatMonitor>>().Object,
        TestAssertions.Verifier());

    private sealed class StubRegistry(RecordingSandbox sandbox, string? workspace) : IVirtualFileSystemRegistry
    {
        public void Mount(FileSystemMount mount, IFileSystemBackend backend) { }

        public FsResult<FileSystemResolution> Resolve(string virtualPath)
        {
            const string mountPoint = "/sandbox";
            return virtualPath.StartsWith(mountPoint, StringComparison.Ordinal)
                ? new FsResult<FileSystemResolution>.Ok(
                    new FileSystemResolution(sandbox, virtualPath[mountPoint.Length..], mountPoint))
                : FsError.NotFound<FileSystemResolution>(virtualPath);
        }

        public IReadOnlyList<FileSystemMount> GetMounts() =>
        [
            new FileSystemMount("sandbox", "/sandbox", "a sandbox")
            {
                Capabilities = [VfsExecTool.Name],
                Workspace = workspace,
                IsLandingTarget = true
            }
        ];
    }

    private sealed class RecordingSource(List<string> fetched) : IAttachmentSource
    {
        public Task<byte[]?> FetchAsync(
            string channelId, string? householdId, string attachmentId, ConversationContext? turn, CancellationToken ct)
        {
            fetched.Add(attachmentId);
            return Task.FromResult<byte[]?>([1, 2, 3, 4]);
        }
    }

    private sealed class RecordingSandbox : FileSystemBackendBase, ICallerBoundBackend
    {
        // Who each write was made as: the mount is asked for its view once per file.
        public List<ConversationContext?> Callers { get; } = [];

        public IFileSystemBackend As(ConversationContext? caller)
        {
            Callers.Add(caller);
            return this;
        }

        public bool Throws { get; init; }

        // One file of several failing, which is what makes a message partly landed.
        public string? FailsFor { get; init; }

        public List<(string Path, byte[] Bytes)> Writes { get; } = [];

        public override string FilesystemName => "sandbox";

        public override string DescribeMount => "a sandbox";

        public override async Task<long> WriteChunksAsync(
            string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
            bool overwrite, bool createDirectories, CancellationToken ct)
        {
            if (Throws || (FailsFor is not null && path.EndsWith(FailsFor, StringComparison.Ordinal)))
            {
                throw new IOException("the sandbox is not there");
            }

            var bytes = new List<byte>();
            await foreach (var chunk in chunks.WithCancellation(ct))
            {
                bytes.AddRange(chunk.ToArray());
            }

            Writes.Add((path, bytes.ToArray()));
            return bytes.Count;
        }
    }
}