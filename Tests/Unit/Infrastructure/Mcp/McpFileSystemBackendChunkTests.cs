using System.Text.Json.Nodes;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Infrastructure.Agents.Mcp;
using Shouldly;

namespace Tests.Unit.Infrastructure.Mcp;

public class McpFileSystemBackendChunkTests
{
    [Fact]
    public async Task ReadChunksAsync_YieldsFirstChunkBeforeReadingRest()
    {
        // Simulates a ~10 MB file: 40 full 256 KiB chunks then EOF on the 41st call.
        var backend = new CountingBackend(totalChunks: 40);

        var enumerator = backend.ReadChunksAsync("any.bin", CancellationToken.None).GetAsyncEnumerator();
        try
        {
            (await enumerator.MoveNextAsync()).ShouldBeTrue();

            enumerator.Current.Length.ShouldBe(256 * 1024);
            backend.CallCount.ShouldBe(1);
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    // The far end answers a refusal as an envelope, and the chunk path has none to pass it on in.
    // Flattening it to a bare IOException lost the code, and the cross-mount copy then presented a
    // permanent refusal as internal_error / retryable — so the error travels as a typed exception.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChunkOperations_WhenTheServerRefuses_CarryTheEnvelopeThrough(bool reading)
    {
        var backend = new RefusingBackend();

        var thrown = await Should.ThrowAsync<FileSystemOperationException>(async () =>
        {
            if (reading)
            {
                await foreach (var _ in backend.ReadChunksAsync("any.bin", CancellationToken.None))
                {
                }
            }
            else
            {
                await backend.WriteChunksAsync("any.bin", Chunks(), true, true, CancellationToken.None);
            }
        });

        thrown.Error.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        thrown.Error.Retryable.ShouldBeFalse();
        thrown.Message.ShouldContain("Access denied");
    }

    // The mount keeps the file aside until the part that says it is the last, and tells two transfers to one name
    // apart by the name each gives itself; an empty file is one part, whether its source yields nothing or an empty chunk.
    [Theory]
    [InlineData(new[] { 3, 2, 4 }, new long[] { 0, 3, 5 })]
    [InlineData(new[] { 3 }, new long[] { 0 })]
    [InlineData(new[] { 0 }, new long[] { 0 })]
    [InlineData(new int[0], new long[] { 0 })]
    [InlineData(new[] { 3, 0 }, new long[] { 0 })]
    public async Task TheLastPartOfAWrite_AloneSaysItIs_AndEachNamesTheTransferItBelongsTo(int[] chunks, long[] offsets)
    {
        var backend = new RecordingBackend();

        var written = await backend.WriteChunksAsync("a.bin", Of(chunks), overwrite: true, createDirectories: false, CancellationToken.None);
        await backend.WriteChunksAsync("a.bin", Of(chunks), overwrite: true, createDirectories: false, CancellationToken.None);

        var (first, second) = (backend.Calls[..offsets.Length], backend.Calls[offsets.Length..]);
        written.ShouldBe(chunks.Sum());
        first.Select(call => call["offset"]).ShouldBe(offsets.Cast<object>());
        first.Select(call => call["last"]).ShouldBe([.. offsets.SkipLast(1).Select(object (_) => false), true]);
        first.Select(call => call["transfer"]).Distinct().ShouldHaveSingleItem().ShouldBeOfType<string>().ShouldNotBeEmpty();
        second.Count.ShouldBe(offsets.Length);
        second[0]["transfer"].ShouldNotBe(first[0]["transfer"]);
    }

    // A source may hand over one buffer again and again, and a part is sent only once the next has been read.
    [Fact]
    public async Task APartSentAfterTheNextIsRead_HoldsItsOwnBytes()
    {
        var backend = new RecordingBackend();

        await backend.WriteChunksAsync("a.bin", oneBuffer(), overwrite: true, createDirectories: true, CancellationToken.None);

        backend.Calls.Select(call => call["contentBase64"]).ShouldBe([Convert.ToBase64String([1]), Convert.ToBase64String([2])]);

        static async IAsyncEnumerable<ReadOnlyMemory<byte>> oneBuffer()
        {
            await Task.CompletedTask;
            var buffer = new byte[1];
            foreach (var value in new byte[] { 1, 2 })
            {
                buffer[0] = value;
                yield return buffer;
            }
        }
    }

    private static IAsyncEnumerable<ReadOnlyMemory<byte>> Of(int[] lengths) =>
        lengths.Select(length => new ReadOnlyMemory<byte>(new byte[length])).ToAsyncEnumerable();

    private sealed class RecordingBackend() : McpFileSystemBackend(null!, "test", advertisedOperations: null)
    {
        public List<Dictionary<string, object?>> Calls { get; } = [];

        protected internal override Task<JsonNode> CallToolAsync(string toolName, Dictionary<string, object?> args, CancellationToken ct)
        {
            Calls.Add(args);
            return Task.FromResult<JsonNode>(new JsonObject { ["path"] = "a.bin", ["bytesWritten"] = 0, ["totalBytes"] = 0 });
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Chunks()
    {
        await Task.CompletedTask;
        yield return new byte[] { 1, 2, 3 };
    }

    private sealed class RefusingBackend() : McpFileSystemBackend(null!, "test", advertisedOperations: null)
    {
        protected internal override Task<JsonNode> CallToolAsync(
            string toolName, Dictionary<string, object?> args, CancellationToken ct) =>
            Task.FromResult<JsonNode>(new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = ToolError.Codes.InvalidArgument,
                ["message"] = "Access denied: path must be within /vault",
                ["retryable"] = false
            });
    }

    private sealed class CountingBackend(int totalChunks) : McpFileSystemBackend(null!, "test", advertisedOperations: null)
    {
        public int CallCount { get; private set; }

        protected internal override Task<JsonNode> CallToolAsync(
            string toolName, Dictionary<string, object?> args, CancellationToken ct)
        {
            CallCount++;
            var bytes = new byte[256 * 1024];
            var eof = CallCount > totalChunks;
            return Task.FromResult<JsonNode>(new JsonObject
            {
                ["contentBase64"] = Convert.ToBase64String(bytes),
                ["eof"] = eof
            });
        }
    }
}