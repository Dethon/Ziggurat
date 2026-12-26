using System.Text.Json.Nodes;
using Domain.Apps;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Tests.Integration.Fixtures;

// The agent's read route answering every read the same.
public sealed class StubAgent : IAsyncDisposable
{
    private readonly WebApplication _app;

    private StubAgent(WebApplication app, int port)
    {
        _app = app;
        Address = $"http://127.0.0.1:{port}";
    }

    public string Address { get; }

    public static Task<StubAgent> StartAsync(Func<IResult> answer) => StartAsync((_, _) => answer());

    // Answering each call by its operation and arguments.
    public static Task<StubAgent> StartAsync(Func<string, JsonObject, IResult> answer) =>
        StartAsync((operation, arguments) => Task.FromResult(answer(operation, arguments)));

    // Answering each once a test lets it.
    public static async Task<StubAgent> StartAsync(Func<string, JsonObject, Task<IResult>> answer)
    {
        var (port, app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, port));
            var built = builder.Build();
            built.MapPost($"{AppCalls.AgentPath}/{{operation}}", async (string operation, HttpRequest request) =>
                await answer(operation, (await request.ReadFromJsonAsync<AppCallRequest>())!.Arguments));
            return built;
        });
        return new StubAgent(app, port);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}