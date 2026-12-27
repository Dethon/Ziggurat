using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Security;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Domain.Tools.HomeAssistant.Vfs;
using Infrastructure.Agents;
using Infrastructure.Clients;
using Infrastructure.Utils;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.Unit.Domain.HomeAssistant.Vfs;
using static Tests.Unit.Domain.HomeAssistant.Vfs.FakeHaClient;

namespace Tests.Integration.McpServers;

// The byte tools as every agent and every outpost in service speaks them, character for character: an
// outpost is a binary on somebody's machine, updated when they please, and a household's own server is
// built on the kit it was made with. So the arguments, the answers and the refusals are written out here
// and never read off the code that makes them.
public sealed class BlobToolsOnTheWireTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("blob-wire-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed record ProbeSettings(string Name) : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // A disk, a mount whose files are rendered as they are read, and one that holds no bytes at all.
    private Task<RunningServer> StartAsync() => InMemoryMcpServer.StartAsync(services =>
    {
        var home = new FakeHaClient
        {
            States = { Entity("light.kitchen", "off", ("friendly_name", JsonValue.Create("Kitchen"))) },
            AreaTemplateJson = """{"areas":[]}"""
        };
        services.AddSingleton(new DiskFileSystem("disk", "A disk.", new LocalFileSystemClient(), new LibraryPathConfig(_root), Arriving.Aside));
        services.AddSingleton(new HaFileSystem(new HaCatalogProvider(() => home, new FakeTimeProvider()), () => home));
        services.AddSingleton<BytelessFileSystem>();
        services.AddToolServer(new ProbeSettings("probe"))
            .AddFileSystemTools<DiskFileSystem>()
            .AddFileSystemResource<DiskFileSystem>()
            .AddFileSystemTools<HaFileSystem>()
            .AddFileSystemTools<BytelessFileSystem>();
    });

    private sealed class BytelessFileSystem : FileSystemBackendBase
    {
        public override string FilesystemName => "byteless";

        public override string DescribeMount => "Text alone.";

        public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
            Task.FromResult<FsResult<FsInfoResult>>(new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = true, Path = path }));
    }

    private static async Task<string> CallAsync(RunningServer server, string tool, string arguments, bool refused = false)
    {
        var result = await server.Client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)
        });
        (result.IsError ?? false).ShouldBe(refused, InMemoryMcpServer.Text(result));
        return InMemoryMcpServer.Text(result);
    }

    [Theory]
    [InlineData("fs_blob_read",
        """{"type":"object","properties":{"path":{"type":"string"},"offset":{"type":"integer","default":0},"length":{"type":"integer","default":262144}},"required":["path"]}""")]
    [InlineData("fs_blob_write",
        """{"type":"object","properties":{"path":{"type":"string"},"contentBase64":{"type":"string"},"offset":{"type":"integer","default":0},"overwrite":{"type":"boolean","default":false},"createDirectories":{"type":"boolean","default":true},"transfer":{"type":["string","null"],"default":null},"last":{"type":"boolean","default":false}},"required":["path","contentBase64"]}""")]
    public async Task TheArguments(string tool, string schema)
    {
        await using var server = await StartAsync();

        (await server.Client.ListToolsAsync()).Single(t => t.Name == tool).JsonSchema.GetRawText().ShouldBe(schema);
    }

    [Fact]
    public async Task ADisksFile_IsReadByRangeAndWrittenByOffset()
    {
        await using var server = await StartAsync();

        (await CallAsync(server, "fs_blob_write", """{"path":"a/b.bin","contentBase64":"AQID","filesystem":"disk"}"""))
            .ShouldBe("""{"path":"a/b.bin","bytesWritten":3,"totalBytes":3}""");
        (await CallAsync(server, "fs_blob_write", """{"path":"a/b.bin","contentBase64":"BAU=","offset":3,"filesystem":"disk"}"""))
            .ShouldBe("""{"path":"a/b.bin","bytesWritten":2,"totalBytes":5}""");

        (await CallAsync(server, "fs_blob_read", """{"path":"a/b.bin","offset":1,"length":2,"filesystem":"disk"}"""))
            .ShouldBe("""{"contentBase64":"AgM=","eof":false,"totalBytes":5}""");
        (await CallAsync(server, "fs_blob_read", """{"path":"a/b.bin","offset":3,"filesystem":"disk"}"""))
            .ShouldBe("""{"contentBase64":"BAU=","eof":true,"totalBytes":5}""");
        (await CallAsync(server, "fs_blob_read", """{"path":"a/b.bin","offset":9,"filesystem":"disk"}"""))
            .ShouldBe("""{"contentBase64":"","eof":true,"totalBytes":5}""");
    }

    // An older agent names no transfer, and its parts are answered as above.
    [Fact]
    public async Task ANamedTransfer_IsAtItsPathWithItsLastPart()
    {
        await using var server = await StartAsync();
        var file = Path.Combine(_root, "b.bin");

        (await CallAsync(server, "fs_blob_write", """{"path":"b.bin","contentBase64":"AQID","transfer":"one","last":false,"filesystem":"disk"}"""))
            .ShouldBe("""{"path":"b.bin","bytesWritten":3,"totalBytes":3}""");
        File.Exists(file).ShouldBeFalse();
        (await CallAsync(server, "fs_blob_write", """{"path":"b.bin","contentBase64":"BAU=","offset":9,"transfer":"two","filesystem":"disk"}""", refused: true))
            .ShouldBe("""{"ok":false,"errorCode":"invalid_argument","message":"offset 9 does not continue this transfer to b.bin, of which 0 bytes are kept.","retryable":false,"hint":"Send the file again from its start: what nobody goes on with is dropped after an hour."}""");
        (await CallAsync(server, "fs_blob_write", """{"path":"b.bin","contentBase64":"BAU=","offset":3,"transfer":"one","last":true,"filesystem":"disk"}"""))
            .ShouldBe("""{"path":"b.bin","bytesWritten":2,"totalBytes":5}""");
        (await File.ReadAllBytesAsync(file)).ShouldBe([1, 2, 3, 4, 5]);
    }

    // What the mount says of itself, and not what every server from before it did.
    [Fact]
    public async Task ATransferCutShort_IsNotSaidToLeaveHalfOfTheFile()
    {
        await using var server = await StartAsync();
        await File.WriteAllBytesAsync(Path.Combine(_root, "there.bin"), [1]);
        var registry = new VirtualFileSystemRegistry();
        await Discovery.MountAsync(registry, server.Client);

        var cut = await Should.ThrowAsync<IOException>(() => registry.Resolve("/disk/there.bin").ShouldBeOfType<FsResult<FileSystemResolution>.Ok>().Value
            .Backend.WriteChunksAsync("there.bin", cutShort(), true, true, CancellationToken.None));

        cut.Message.ShouldBe("the source is gone");
        (await File.ReadAllBytesAsync(Path.Combine(_root, "there.bin"))).ShouldBe([1]);

        static async IAsyncEnumerable<ReadOnlyMemory<byte>> cutShort()
        {
            await Task.CompletedTask;
            yield return new byte[] { 1 };
            yield return new byte[] { 2 };
            throw new IOException("the source is gone");
        }
    }

    [Fact]
    public async Task ADisksRefusals()
    {
        await using var server = await StartAsync();
        await File.WriteAllBytesAsync(Path.Combine(_root, "there.bin"), [1]);

        (await CallAsync(server, "fs_blob_read", """{"path":"gone.bin","filesystem":"disk"}""", refused: true))
            .ShouldBe("""{"ok":false,"errorCode":"not_found","message":"Path not found: gone.bin","retryable":false}""");
        (await CallAsync(server, "fs_blob_write", """{"path":"there.bin","contentBase64":"AQ==","filesystem":"disk"}""", refused: true))
            .ShouldBe("""{"ok":false,"errorCode":"already_exists","message":"File already exists: there.bin","retryable":false}""");
        (await CallAsync(server, "fs_blob_write", """{"path":"new.bin","contentBase64":"AQ==","offset":4,"filesystem":"disk"}""", refused: true))
            .ShouldBe("""{"ok":false,"errorCode":"invalid_argument","message":"offset 4 does not continue new.bin (current length: no file); without overwrite, a nonzero-offset chunk must append exactly at the end of the file.","retryable":false}""");
    }

    // What `jq .` in the sandbox parses, whatever ranges it is fetched in.
    [Fact]
    public async Task ARenderedFile_IsReadByRange()
    {
        await using var server = await StartAsync();
        const string path = "entities/light/kitchen_(kitchen)/state.json";
        var whole = JsonNode.Parse(await CallAsync(server, "fs_blob_read", $$"""{"path":"{{path}}","filesystem":"ha"}"""))!;
        var file = Convert.FromBase64String(whole["contentBase64"]!.GetValue<string>());
        JsonNode.Parse(Encoding.UTF8.GetString(file))!["entity_id"]!.GetValue<string>().ShouldBe("light.kitchen");
        whole["eof"]!.GetValue<bool>().ShouldBeTrue();

        (await CallAsync(server, "fs_blob_read", $$"""{"path":"{{path}}","offset":4,"length":5,"filesystem":"ha"}"""))
            .ShouldBe($$"""{"contentBase64":"{{Convert.ToBase64String(file[4..9])}}","eof":false,"totalBytes":{{file.Length}}}""");
        (await CallAsync(server, "fs_blob_read", $$"""{"path":"{{path}}","offset":{{file.Length - 2}},"length":5,"filesystem":"ha"}"""))
            .ShouldBe($$"""{"contentBase64":"{{Convert.ToBase64String(file[^2..])}}","eof":true,"totalBytes":{{file.Length}}}""");
        (await CallAsync(server, "fs_blob_read", $$"""{"path":"{{path}}","offset":{{file.Length + 9}},"length":5,"filesystem":"ha"}"""))
            .ShouldBe($$"""{"contentBase64":"","eof":true,"totalBytes":{{file.Length}}}""");
    }

    // The server has the tool, brought by the disk, and the mount named has no bytes to serve through it.
    [Theory]
    [InlineData("fs_blob_read", "byteless", """{"path":"x","filesystem":"byteless"}""")]
    [InlineData("fs_blob_write", "byteless", """{"path":"x","contentBase64":"AQ==","filesystem":"byteless"}""")]
    [InlineData("fs_blob_write", "ha", """{"path":"x","contentBase64":"AQ==","filesystem":"ha"}""")]
    public async Task AMountWithNoBytes_IsUnsupported(string tool, string filesystem, string arguments)
    {
        await using var server = await StartAsync();

        (await CallAsync(server, tool, arguments, refused: true)).ShouldBe(
            $$"""{"ok":false,"errorCode":"unsupported_operation","message":"The {{filesystem}} filesystem does not support \u0027{{tool}}\u0027.","retryable":false,"hint":"Use an operation this target supports, or a target that supports this one."}""");
    }
}