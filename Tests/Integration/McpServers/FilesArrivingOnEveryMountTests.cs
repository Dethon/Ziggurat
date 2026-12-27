using System.Text;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Config;
using Domain.Tools.Downloads.Vfs;
using Domain.Tools.Files;
using Domain.Tools.Printing;
using Domain.Tools.Printing.Vfs;
using Domain.Tools.Web.Vfs;
using Infrastructure.Agents.Mcp;
using Infrastructure.Clients;
using Infrastructure.Printing;
using Infrastructure.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain.Printing;
using Tests.Unit.Infrastructure;

namespace Tests.Integration.McpServers;

// A file on its way to a mount, cut halfway, on every mount that takes one: until its last part it is nowhere to be
// found and what was at its place is untouched, and once it has come it is there whole.
public sealed class FilesArrivingOnEveryMountTests
{
    private const string Old = "what was there before";

    private static readonly byte[][] _parts = [.. Enumerable.Range(1, 4).Select(i => Encoding.UTF8.GetBytes($"arriving, part {i} of a file\n"))];

    public static TheoryData<string> Mounts => [.. _mounts.Keys];

    public static IEnumerable<object[]> CutHalfway() =>
        from mount in _mounts.Keys
        from cut in new[] { (Replaces: true, Parts: 1), (Replaces: true, Parts: 3), (Replaces: false, Parts: 3) }
        select new object[] { mount, cut.Replaces, cut.Parts };

    [Fact]
    public void EveryMountThatTakesBytes_IsHere() =>
        FileSystemServerConformanceTests.Backends()
            .Where(row => FileSystemServerTools.SupportedToolNames((Type)row[2]).Contains("fs_blob_write"))
            .Select(row => (string)row[0])
            .Except(_mounts.Keys).ShouldBeEmpty();

    // The source stops answering after so many parts, and the mount is looked at between any two of them as well.
    [Theory]
    [MemberData(nameof(CutHalfway))]
    public async Task ASourceThatBreaksOff_LeavesTheMountAsItWas(string name, bool replaces, int parts)
    {
        await using var arrival = await ArrivalAsync(name);
        var path = arrival.Path(replaces ? "old.txt" : "new.txt");
        var before = await arrival.SeenAsync();

        await Should.ThrowAsync<IOException>(() => arrival.SendAsync(path, true, _parts, async part =>
        {
            (await arrival.SeenAsync()).ShouldBe(before);
            if (part == parts)
            {
                throw new IOException("the source is gone");
            }
        }));

        (await arrival.SeenAsync()).ShouldBe(before);
        await arrival.SendAsync(path, true, _parts);
        (await arrival.ReadAsync(path)).ShouldBe(Whole(_parts));
    }

    // Each is whole or not there: the one that ends last is what stays, or is refused where it may not replace.
    [Theory]
    [MemberData(nameof(Mounts))]
    public async Task TwoTransfersToOnePathAtOnce_NeverMixTheirParts(string name)
    {
        await using var arrival = await ArrivalAsync(name);
        byte[][] other = [.. Enumerable.Range(1, 3).Select(i => Encoding.UTF8.GetBytes($"the other one, {i}\n"))];

        await arrival.SendAsync(arrival.Path("old.txt"), true, _parts, part => part == 2 ? arrival.SendAsync(arrival.Path("old.txt"), true, other) : Task.CompletedTask);
        var refused = await Should.ThrowAsync<FileSystemOperationException>(() => arrival.SendAsync(
            arrival.Path("new.txt"), false, _parts, part => part == 2 ? arrival.SendAsync(arrival.Path("new.txt"), false, other) : Task.CompletedTask));

        (await arrival.ReadAsync(arrival.Path("old.txt"))).ShouldBe(Whole(_parts));
        refused.Error.ErrorCode.ShouldBe(ToolError.Codes.AlreadyExists);
        (await arrival.ReadAsync(arrival.Path("new.txt"))).ShouldBe(Whole(other));
    }

    [Theory]
    [MemberData(nameof(Mounts))]
    public async Task WhatNobodyFinishes_IsKeptAnHour(string name)
    {
        await using var arrival = await ArrivalAsync(name);

        await Should.ThrowAsync<IOException>(() => arrival.SendAsync(
            arrival.Path("new.txt"), true, _parts, part => part == 2 ? throw new IOException("the source is gone") : Task.CompletedTask));

        arrival.Kept.Count.ShouldBe(1);
        arrival.Clock.Advance(TimeSpan.FromMinutes(59));
        arrival.Kept.Count.ShouldBe(1);
        arrival.Clock.Advance(TimeSpan.FromMinutes(2));
        arrival.Kept.ShouldBeEmpty();
    }

    private static byte[] Whole(byte[][] parts) => [.. parts.SelectMany(part => part)];

    // `Rest`: where on disk the mount keeps what has not come whole.
    private sealed record Arrival(IFileSystemBackend Mount, string Base, string Rest, FakeTimeProvider Clock, Func<ValueTask> End) : IAsyncDisposable
    {
        public IReadOnlyList<string> Kept => Directory.Exists(Rest) ? Directory.GetFiles(Rest) : [];

        public string Path(string name) => Base.Length == 0 ? name : $"{Base}/{name}";

        // `before` runs ahead of every part, told how many have been read from the source.
        public Task SendAsync(string path, bool overwrite, byte[][] parts, Func<int, Task>? before = null)
        {
            return Mount.WriteChunksAsync(path, source(), overwrite, createDirectories: true, CancellationToken.None);

            async IAsyncEnumerable<ReadOnlyMemory<byte>> source()
            {
                foreach (var (at, part) in parts.Index())
                {
                    await (before?.Invoke(at) ?? Task.CompletedTask);
                    yield return part;
                }
            }
        }

        public async Task<byte[]> ReadAsync(string path) =>
            [.. (await Mount.ReadChunksAsync(path, CancellationToken.None).ToListAsync()).SelectMany(part => part.ToArray())];

        // All a mount says of itself: its listing, a search for what is arriving, and the old file.
        public async Task<string> SeenAsync()
        {
            var listed = await Mount.GlobAsync(Base, "**/*", CancellationToken.None);
            var found = await Mount.SearchAsync(
                "arriving", false, null, Base, null, 50, 0, VfsTextSearchOutputMode.Content, CancellationToken.None);
            var there = await Mount.InfoAsync(Path("new.txt"), CancellationToken.None);
            return string.Join('\n',
                string.Join(' ', listed.TryGetValue(out var entries, out _) ? entries.Entries : []),
                found.TryGetValue(out var matches, out _) ? matches.TotalMatches : 0,
                there.TryGetValue(out var info, out _) && info.Exists,
                Encoding.UTF8.GetString(await ReadAsync(Path("old.txt"))));
        }

        public ValueTask DisposeAsync() => End();
    }

    private static async Task<Arrival> ArrivalAsync(string name)
    {
        var arrival = await _mounts[name]();
        await arrival.SendAsync(arrival.Path("old.txt"), true, [Encoding.UTF8.GetBytes(Old)]);
        return arrival;
    }

    private static readonly Dictionary<string, Func<Task<Arrival>>> _mounts = new()
    {
        ["vault"] = () => OnDisk("", (root, arriving) => new TextDiskFileSystem(
            "vault", "Notes.", new LocalFileSystemClient(), new LibraryPathConfig(root), [".md", ".txt"], arriving)),
        // In the library itself, where its walks reach.
        ["media"] = () => OnDisk("films", (root, arriving) => new MediaLibraryDiskFileSystem(
            new LocalFileSystemClient(), new LibraryPathConfig(root),
            new DownloadsOverlay(
                Mock.Of<IDownloadClient>(client => client.GetDownloadItems(It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<DownloadItem>>(new DownloadItem[0])),
                Mock.Of<IDownloadRoutingStore>(), new LocalFileSystemClient(), new LibraryPathConfig(root)),
            arriving), beside: root => root),
        ["sandbox"] = () => OnDisk("workspace", Sandbox, beside: root => Path.Combine(root, "workspaces")),
        ["the sandbox's home"] = () => OnDisk("home", Sandbox, beside: root => Path.Combine(root, "workspaces")),
        ["outpost"] = () => Outpost(jailed: false),
        ["jailed outpost"] = () => Outpost(jailed: true),
        ["web"] = () => OnDisk("", (root, arriving) =>
            new WebFilesFileSystem(new WebFileAreas(root, 1 << 20), new LocalFileSystemClient(), arriving).For(Caller), beside: root => root),
        ["apps"] = Apps,
        ["print-queue"] = () => OnDisk("", (root, arriving) => new PrinterQueueFileSystem(
            new PrintSpool(root, TimeProvider.System), new FakePrinterClient(), new PrintQueueGate(), "text", arriving), beside: root => root)
    };

    private static async Task<Arrival> Apps()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var server = await AppsServer.StartAsync(services: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await server.AppAsync(AppsServer.Her, "glucose");
        return new Arrival(
            server.MountFor(AppsServer.Her), "glucose", Path.Combine(server.Settings.StoragePath, ArrivingFiles.Name), clock, server.DisposeAsync);
    }

    private static FileSystemCaller Caller => new(TestTurns.Of("arriving"), null);

    private static FileSystemBackendBase Sandbox(string root, ArrivingFiles arriving) => new SandboxFileSystem(
        "sandbox", "A sandbox.", new LocalFileSystemClient(), new LibraryPathConfig(root), Mock.Of<ICommandRunner>(),
        new SandboxDirectories(
            Path.Combine(root, "home"), Path.Combine(root, "workspace"), Path.Combine(root, "workspaces"),
            Path.Combine(root, "tmp"), Path.Combine(root, "tmps")), arriving).For(Caller);

    private static Task<Arrival> Outpost(bool jailed)
    {
        var root = Directory.CreateTempSubdirectory("arriving-").FullName;
        var working = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        return OnDisk(working.TrimStart('/'), (_, arriving) => new OutpostFileSystem(
            "laptop", new LocalFileSystemClient(), working, [".txt"], arriving, jailed), beside: _ => root, root);
    }

    private static Task<Arrival> OnDisk(
        string at, Func<string, ArrivingFiles, FileSystemBackendBase> mount, Func<string, string>? beside = null, string? root = null)
    {
        root ??= Directory.CreateTempSubdirectory("arriving-").FullName;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var rest = beside?.Invoke(root) ?? Directory.CreateTempSubdirectory("arriving-rest-").FullName;
        return Task.FromResult(new Arrival(
            mount(root, new ArrivingFiles(rest, clock)).Held(), at, Path.Combine(rest, ArrivingFiles.Name), clock,
            () =>
            {
                Directory.Delete(root, true);
                if (Directory.Exists(rest))
                {
                    Directory.Delete(rest, true);
                }

                return ValueTask.CompletedTask;
            }));
    }
}