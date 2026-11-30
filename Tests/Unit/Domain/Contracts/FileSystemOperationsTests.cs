using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Infrastructure.Agents.Mcp;
using Infrastructure.Utils;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Contracts;

// Six places used to enumerate the same operations, and all six had to be edited together
// for a new one to work. They derive from one list now, and these assert that they still do — an
// operation added to the list reaches every surface without a second edit.
public class FileSystemOperationsTests
{
    [Fact]
    public void CapabilityList_IsTheOneListsModelFacingOperations()
    {
        var everyTool = FileSystemOperations.All.Select(o => o.ToolName);

        McpFileSystemDiscovery.DeriveCapabilities(McpFileSystemDiscovery.AdvertisedOperations(everyTool)).ShouldBe(
            FileSystemOperations.All.Where(o => o.Capability is not null).Select(o => o.Capability!));
    }

    // Written out here, so an operation added to the list is judged by whoever adds it: what a turn that
    // changes nothing is refused.
    [Fact]
    public void WhatChangesAnything_IsEveryWriteAndExec_AndNoRead()
    {
        FileSystemOperations.All.Where(o => o.Changes).Select(o => o.ToolName).ShouldBe(
            ["fs_create", "fs_edit", "fs_move", "fs_copy", "fs_delete", "fs_exec", "fs_blob_write"], ignoreOrder: true);
        FileSystemOperations.All.ShouldAllBe(o => FileSystemOperations.Changes(o.ToolName) == o.Changes);
    }

    // The registrar wires each operation to a tool signature separately, because the signatures
    // differ; this is what stops that second table drifting from the one list.
    [Fact]
    public void Registrar_WiresEveryOperationInTheOneList()
    {
        foreach (var operation in FileSystemOperations.All)
        {
            FileSystemServerTools.HasWiring(operation.ToolName)
                .ShouldBeTrue($"{operation.ToolName} has no tool signature in the registrar");
        }
    }

    // The tool feature builds each domain tool separately for the same reason — two of them need
    // custom argument coercion — so the same guard applies to its factory array.
    [Fact]
    public void ToolFeature_ProducesEveryModelFacingOperation()
    {
        var registry = new Mock<IVirtualFileSystemRegistry>();
        registry.Setup(r => r.GetMounts()).Returns([]);

        var produced = new FileSystemToolFeature(registry.Object)
            .GetTools(new global::Domain.DTOs.FeatureConfig())
            .Select(t => t.Name);

        produced.ShouldBe(
            FileSystemOperations.All
                .Where(o => o.Capability is not null)
                .Select(o => $"domain__filesystem__{o.Capability}"),
            ignoreOrder: true);
    }

    // A backend that implements everything advertises everything: the registrar reads the same list.
    [Fact]
    public void Registrar_CanAdvertiseEveryOperationInTheOneList()
    {
        FileSystemServerTools.SupportedToolNames(typeof(EverythingBackend))
            .ShouldBe(FileSystemOperations.All.Select(o => o.ToolName));
    }

    private sealed class EverythingBackend : FileSystemBackendBase
    {
        public override string FilesystemName => "everything";

        public override string DescribeMount => "A mount that overrides every operation.";

        public override Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
            base.ReadAsync(path, offset, limit, ct);

        public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
            base.InfoAsync(path, ct);

        public override Task<FsResult<FsCreateResult>> CreateAsync(string path, string content, bool overwrite,
            bool createDirectories, CancellationToken ct) =>
            base.CreateAsync(path, content, overwrite, createDirectories, ct);

        public override Task<FsResult<FsEditResult>> EditAsync(string path,
            IReadOnlyList<global::Domain.DTOs.TextEdit> edits, CancellationToken ct) =>
            base.EditAsync(path, edits, ct);

        public override Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
            base.GlobAsync(basePath, pattern, ct);

        public override Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path,
            string? directoryPath, string? filePattern, int maxResults, int contextLines,
            global::Domain.DTOs.VfsTextSearchOutputMode outputMode, CancellationToken ct) =>
            base.SearchAsync(query, regex, path, directoryPath, filePattern, maxResults, contextLines, outputMode, ct);

        public override Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, CancellationToken ct) =>
            base.MoveAsync(sourcePath, destinationPath, ct);

        public override Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct) =>
            base.DeleteAsync(path, ct);

        public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct) =>
            base.ExecAsync(path, command, timeoutSeconds, ct);

        public override Task<FsResult<FsQueryResult>> QueryAsync(string path, string sql, int maxRows, CancellationToken ct) =>
            base.QueryAsync(path, sql, maxRows, ct);

        public override Task<FsResult<FsCopyResult>> CopyAsync(string sourcePath, string destinationPath,
            bool overwrite, bool createDirectories, CancellationToken ct) =>
            base.CopyAsync(sourcePath, destinationPath, overwrite, createDirectories, ct);

        public override IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(string path, CancellationToken ct) =>
            base.ReadChunksAsync(path, ct);

        public override Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
            bool overwrite, bool createDirectories, CancellationToken ct) =>
            base.WriteChunksAsync(path, chunks, overwrite, createDirectories, ct);

        // The one operation whose override declares a refusal rather than a capability. A backend
        // that overrides everything advertises this too, and the registrar reads it the same way.
        public override Task<FsResult<FsMoveOutCheckResult>> MoveOutCheckAsync(string path, CancellationToken ct) =>
            base.MoveOutCheckAsync(path, ct);

        // The ranged write is its own override: streaming bytes is not enough to advertise
        // fs_blob_write, because the wire sends one chunk per call at an increasing offset.
        public override Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(string path, string contentBase64,
            long offset, bool overwrite, bool createDirectories, CancellationToken ct) =>
            base.WriteBlobAsync(path, contentBase64, offset, overwrite, createDirectories, ct);
    }
}