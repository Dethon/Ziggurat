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

// A tunnel over a link that can be cut, and the file that is carried over it.
public abstract class TunnelTransferBase(RedisFixture redis) : IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";
    private protected const int Size = 32 * 1024 * 1024;

    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private protected AccountsServer _accounts = null!;
    private protected RelayHost _relay = null!;
    private protected CuttableLink _link = null!;
    private protected SigningKeyStore _keys = null!;
    private protected string _household = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        _household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
        _keys = SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory });
        _relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString, _keys, new RecordingMetricsPublisher(),
            minting: http => WriteAsync(http, chunk: 1024),
            // Longer than the pause, which is as long as a deployment's whole wait.
            tunnel: new TunnelSettings { ResumeWait = TimeSpan.FromMinutes(3) });
        _link = new CuttableLink(_relay.Port);
    }

    public async Task DisposeAsync()
    {
        await _link.DisposeAsync();
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    private protected OpenTunnel Opening(string name) => _relay.Registry.Find(_household, name)!;

    // The same bytes every time, in writes of this many, each on its way before the next.
    private protected static async Task WriteAsync(HttpContext http, int chunk)
    {
        http.Response.ContentLength = Size;
        foreach (var piece in Content().Chunk(chunk))
        {
            await http.Response.Body.WriteAsync(piece, http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
        }
    }

    private protected static byte[] Content()
    {
        var body = new byte[Size];
        new Random(1).NextBytes(body);
        return body;
    }
}