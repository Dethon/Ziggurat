using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Services;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

public class RecentSendsTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly Account _fran = new("home", "fran");

    // Longer than a page waits to ask again; kept for good, every message ever sent would be.
    [Fact]
    public async Task AnId_IsRememberedForMinutes_AndThenForgotten()
    {
        var recent = new RecentSends(_time);
        var taken = 0;
        Task<SendReceipt> take() => Task.FromResult(new SendReceipt(SendOutcome.Started, Stream: ++taken));

        await recent.OnceAsync(_fran, "c-1", take);
        _time.Advance(TimeSpan.FromMinutes(2));
        (await recent.OnceAsync(_fran, "c-1", take)).Stream.ShouldBe(1);

        _time.Advance(TimeSpan.FromMinutes(20));
        (await recent.OnceAsync(_fran, "c-1", take)).Stream.ShouldBe(2);
    }
}