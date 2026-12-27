using System.Text.Json.Nodes;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Files;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Files;

// Parts that name no transfer, as an agent older than the name sends them: each is written where it belongs as it comes.
// Those that name one are ArrivingFilesTests'.
public class BlobWriteToolTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("blobwrite-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private async Task<JsonNode> WriteAsync(string path, byte[] bytes, long offset = 0, bool overwrite = false) =>
        (await new BlobWriteTool(_root, Arriving.Aside).RunAsync(
            new BlobPart(path, Convert.ToBase64String(bytes), offset, overwrite), CancellationToken.None)).ToNode();

    private string In(params string[] segments) => Path.Combine([_root, .. segments]);

    [Fact]
    public async Task TheFirstPart_CreatesTheFile()
    {
        var result = await WriteAsync("out.bin", [1, 2, 3, 4]);

        File.ReadAllBytes(In("out.bin")).ShouldBe([1, 2, 3, 4]);
        result["bytesWritten"]!.GetValue<int>().ShouldBe(4);
        result["totalBytes"]!.GetValue<long>().ShouldBe(4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileThere_IsReplacedOnlyWhenToldTo(bool overwrite)
    {
        File.WriteAllBytes(In("out.bin"), [1, 2, 3]);

        var result = await WriteAsync("out.bin", [9], overwrite: overwrite);

        result["errorCode"]?.GetValue<string>().ShouldBe(ToolError.Codes.AlreadyExists);
        (result["errorCode"] is null).ShouldBe(overwrite);
        File.ReadAllBytes(In("out.bin")).ShouldBe(overwrite ? [9] : [1, 2, 3]);
    }

    [Fact]
    public async Task TheDirectoriesOnTheWay_AreMade()
    {
        await WriteAsync("nested/dir/out.bin", [1]);

        File.Exists(In("nested", "dir", "out.bin")).ShouldBeTrue();
    }

    [Fact]
    public async Task ASiblingWhoseNameBeginsLikeTheRoots_IsOutside()
    {
        (await WriteAsync($"../{Path.GetFileName(_root)}-evil/out.bin", [1])).ShouldBeError(ToolError.Codes.InvalidArgument);

        Directory.Exists(_root + "-evil").ShouldBeFalse();
    }

    [Fact]
    public async Task ANegativeOffset_IsRefused() =>
        (await WriteAsync("out.bin", [1], offset: -1)).ShouldBeError(ToolError.Codes.InvalidArgument);

    // A chunked upload with overwrite=false is the normal cross-filesystem copy: the guard's
    // decision at offset 0 governs, and each later chunk continues exactly at the current end.
    [Fact]
    public async Task LaterParts_AppendAtTheCurrentEnd()
    {
        await WriteAsync("multi.bin", [1, 2, 3]);
        var last = await WriteAsync("multi.bin", [4, 5], offset: 3);

        File.ReadAllBytes(In("multi.bin")).ShouldBe([1, 2, 3, 4, 5]);
        last["totalBytes"]!.GetValue<long>().ShouldBe(5);
    }

    // A cold nonzero-offset call is not a continuation of anything: the file's end is not at the
    // offset, so with overwrite=false it must not touch the existing file.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APartThatContinuesNothing_IsRefused_AndLeavesWhatIsThere(bool there)
    {
        if (there)
        {
            File.WriteAllBytes(In("out.bin"), [1, 2, 3, 4]);
        }

        (await WriteAsync("out.bin", [9], offset: 2)).ShouldBeError(ToolError.Codes.InvalidArgument);

        (File.Exists(In("out.bin")) ? File.ReadAllBytes(In("out.bin")) : null).ShouldBe(there ? [1, 2, 3, 4] : null);
    }
}