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
                .Select(o => $"domain__filesystem__{o.Capability}")
                // No operation of a mount's: a read handed to the person instead of the model.
                .Append($"domain__filesystem__{VfsFileShowTool.Name}"),
            ignoreOrder: true);
    }

    // The table a move picks from and the move that picks by it are one promise, made in two places: either alone would
    // offer a condition nobody answers, or a move of many nobody asks for.
    [Fact]
    public void AMountThatMovesByItself_SaysByWhichTable_AndNoOtherDoes()
    {
        var mounts = new[] { typeof(FileSystemBackendBase).Assembly, typeof(global::McpServerApps.Vfs.AppsFileSystem).Assembly }
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsAbstract: false } && type.IsSubclassOf(typeof(FileSystemBackendBase)));

        foreach (var mount in mounts)
        {
            FileSystemOperations.SupportedBy(mount).Any(o => o.ToolName == FileSystemOperations.MoveMatching)
                .ShouldBe(mount.GetProperty(nameof(FileSystemBackendBase.MoveTable))!.DeclaringType != typeof(FileSystemBackendBase), mount.Name);
        }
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

        public override Task<FsResult<FsMakeDirectoryResult>> MakeDirectoryAsync(string path, CancellationToken ct) =>
            base.MakeDirectoryAsync(path, ct);

        public override Task<FsResult<FsEditResult>> EditAsync(string path,
            IReadOnlyList<global::Domain.DTOs.TextEdit> edits, CancellationToken ct) =>
            base.EditAsync(path, edits, ct);

        public override Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
            base.GlobAsync(basePath, pattern, ct);

        public override Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path,
            string? directoryPath, string? filePattern, int maxResults, int contextLines,
            global::Domain.DTOs.VfsTextSearchOutputMode outputMode, CancellationToken ct) =>
            base.SearchAsync(query, regex, path, directoryPath, filePattern, maxResults, contextLines, outputMode, ct);

        public override Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct) =>
            base.MoveAsync(sourcePath, destinationPath, overwrite, createDirectories, ct);

        public override Task<FsResult<FsMoveMatchingResult>> MoveMatchingAsync(
            string sourcePath, string destinationPath, MoveSelection which, bool createDirectories, CancellationToken ct) =>
            base.MoveMatchingAsync(sourcePath, destinationPath, which, createDirectories, ct);

        public override Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct) =>
            base.DeleteAsync(path, ct);

        public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct) =>
            base.ExecAsync(path, command, timeoutSeconds, ct);

        public override Task<FsResult<FsQueryResult>> QueryAsync(string path, string sql, int maxRows, CancellationToken ct) =>
            base.QueryAsync(path, sql, maxRows, ct);

        public override Task<FsResult<FsCopyResult>> CopyAsync(string sourcePath, string destinationPath,
            bool overwrite, bool createDirectories, CancellationToken ct) =>
            base.CopyAsync(sourcePath, destinationPath, overwrite, createDirectories, ct);

        // The one operation whose override declares a refusal rather than a capability. A backend
        // that overrides everything advertises this too, and the registrar reads it the same way.
        public override Task<FsResult<FsMoveOutCheckResult>> MoveOutCheckAsync(string path, CancellationToken ct) =>
            base.MoveOutCheckAsync(path, ct);

        public override Task<FsResult<FsPreviewResult>> PreviewAsync(AskedCall call, CancellationToken ct) =>
            base.PreviewAsync(call, ct);

        public override Task<FsResult<FsBlobReadResult>> ReadBlobAsync(
            string path, long offset, int length, CancellationToken ct) =>
            base.ReadBlobAsync(path, offset, length, ct);

        public override Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(BlobPart part, CancellationToken ct) =>
            base.WriteBlobAsync(part, ct);
    }
}