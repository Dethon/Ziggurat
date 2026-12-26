using System.ComponentModel;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tests.Integration.Fixtures;

[McpServerToolType]
public class MetaEchoTool
{
    [McpServerTool(Name = "echo_meta")]
    [Description("Returns the request _meta as JSON text")]
    public static string McpRun(RequestContext<CallToolRequestParams> context)
        => context.Params?.Meta?.ToJsonString() ?? "null";

    public static readonly byte[] Picture = [.. Enumerable.Range(0, 64).Select(i => (byte)i)];

    [McpServerTool(Name = "picture")]
    [Description("Answers with a picture and nothing else")]
    public static ContentBlock McpPicture() => ImageContentBlock.FromBytes(Picture, "image/png");

    [McpServerTool(Name = "refuse")]
    [Description("Refuses, in words that are no envelope")]
    public static CallToolResult McpRefuse() => new() { IsError = true, Content = [new TextContentBlock { Text = "no \"such\" page" }] };
}

public class MetaEchoServerFixture : IAsyncLifetime
{
    private IHost _host = null!;

    public string McpEndpoint { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var (port, app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            builder.Services.AddMcpServer().WithHttpTransport().WithTools<MetaEchoTool>();
            var built = builder.Build();
            built.MapMcp("/mcp");
            return built;
        });
        _host = app;
        McpEndpoint = $"http://127.0.0.1:{port}/mcp";
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }
}