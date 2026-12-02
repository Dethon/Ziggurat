using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Tunnel;
using Domain.Outposts;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Tools.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Infrastructure.Tunnels;
using Mcp.Hosting;
using Mcp.Hosting.Tunnel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Integration.Tunnels;

// A file copied over a tunnel that keeps dropping. Apart from TunnelTransferTests by length: one of its
// cases pauses for a real minute, and behind these two it was among the last chains to end.
public sealed class TunnelCopyTests(RedisFixture redis) : TunnelTransferBase(redis), IClassFixture<RedisFixture>
{
    // A file far larger than either end may hold, copied off a machine and onto it while its connection
    // keeps dropping.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileCopiedAcrossDrops_IsTheFileItWas(bool offTheMachine)
    {
        var name = OutpostServerName.For("laptop");
        var credential = (await _accounts.MintTunnelCredentialAsync(_household, name)).Credential;
        await using var laptop = await OutpostMachine.StartAsync(_link.Hub, credential, "laptop");
        await Eventually.Until(() => laptop.IsAdmitted && _relay.Registry.Find(_household, name) is not null, "its tunnel opens");
        var opening = Opening(name);
        await using var agent = await McpClientManager.CreateAsync(
            "jonas", "fran", "test", [opening.OutpostEndpoint], new McpClientHandlers(),
            callTokens: new CallTokens(_keys, TimeProvider.System));
        var registry = new VirtualFileSystemRegistry();
        McpFileSystemDiscovery.Mount(agent.DialledServers, registry, NullLogger.Instance);
        var bytes = Content();
        var disk = new ChunkedDisk(new Dictionary<string, string> { ["here.bin"] = Encoding.Latin1.GetString(bytes) });
        registry.Mount(new FileSystemMount("notes", "/notes", "The notes."), disk);
        var onTheMachine = Path.Combine(laptop.WorkingDirectory, offTheMachine ? "there.bin" : "copied.bin");
        if (offTheMachine)
        {
            await File.WriteAllBytesAsync(onTheMachine, bytes);
        }

        using var stopping = new CancellationTokenSource();
        long relayHeld = 0, machineHeld = 0;
        var cutting = CutAsync(opening, () =>
        {
            relayHeld = Math.Max(relayHeld, opening.Held);
            machineHeld = Math.Max(machineHeld, laptop.Held);
        }, stopping.Token);
        var copied = offTheMachine
            ? await new VfsCopyTool(registry).RunAsync($"outpost:laptop{onTheMachine}", "/notes/copied.bin")
            : await new VfsCopyTool(registry).RunAsync("/notes/here.bin", $"outpost:laptop{onTheMachine}");
        await stopping.CancelAsync();
        var cuts = await cutting;

        (copied["status"]?.GetValue<string>()).ShouldBe("ok", copied.ToJsonString());
        cuts.ShouldBeGreaterThan(3, "its connection kept dropping");
        var copy = offTheMachine ? Encoding.Latin1.GetBytes(disk.Files["copied.bin"]) : await File.ReadAllBytesAsync(onTheMachine);
        SHA256.HashData(copy).ShouldBe(SHA256.HashData(bytes));
        // Each end holds what waits until there is room, and what never waits, which is little. Whichever
        // is sending the file holds some of it.
        (offTheMachine ? machineHeld : relayHeld).ShouldBeGreaterThan(128 * 1024);
        relayHeld.ShouldBeLessThan(TunnelCarrier.Roomy + (128 * 1024));
        machineHeld.ShouldBeLessThan(TunnelCarrier.Roomy + (128 * 1024));
        _relay.Registry.Find(_household, name).ShouldBeSameAs(opening);
    }

    // Every so many bytes, in either direction, for as long as the copy goes on.
    private async Task<int> CutAsync(OpenTunnel opening, Action meanwhile, CancellationToken ct)
    {
        var cuts = 0;
        while (!ct.IsCancellationRequested)
        {
            var resumes = opening.Resumes;
            _link.CutAfter(3 * 1024 * 1024);
            while (opening.Resumes == resumes && !ct.IsCancellationRequested)
            {
                meanwhile();
                await Task.Delay(5, CancellationToken.None);
            }

            cuts += (int)(opening.Resumes - resumes);
        }

        return cuts;
    }

    // Read a chunk at a time, as a mount on a server is: each is a request of its own, and one of the whole
    // file would be more than a server takes. Its bytes are the ones it keeps, where the fake it extends
    // reads text.
    private sealed class ChunkedDisk(Dictionary<string, string> files) : MemoryDisk("notes", files)
    {
        public override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(
            string path, [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var chunk in Encoding.Latin1.GetBytes(Files[path.Trim('/')]).Chunk(256 * 1024))
            {
                await Task.Yield();
                yield return chunk;
            }
        }
    }
}