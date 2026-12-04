using System.Diagnostics;
using Shouldly;

namespace Tests.Integration.Fixtures;

[Trait("Category", "Integration")]
public class PlaywrightBrowserServerTests
{
    // The server does not end when its standard input closes, so the fixture waited ten seconds for it at
    // every class's end and then killed it anyway: ten seconds of each class's chain, and the run's last ten
    // when a class ran late.
    [Fact]
    public async Task Disposing_EndsTheServerAtOnce()
    {
        var server = new PlaywrightBrowserServer();
        await server.InitializeAsync();

        var clock = Stopwatch.StartNew();
        await server.DisposeAsync();

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3));
    }
}