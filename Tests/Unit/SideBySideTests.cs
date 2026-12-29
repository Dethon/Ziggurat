using Shouldly;

namespace Tests.Unit;

public class SideBySideTests
{
    // Each waits for the other, so neither ends unless both are running.
    [Fact]
    public async Task Cases_RunAtOnce()
    {
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();

        await SideBySide.RunAsync([(first, second), (second, first)], async pair =>
        {
            pair.Item1.SetResult();
            await pair.Item2.Task;
        }).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task EveryFailure_IsToldByItsCase_AndOneThatPassedIsNot()
    {
        var failed = (await Record.ExceptionAsync(() => SideBySide.RunAsync(Breaks, Holds, BreaksLater)))
            .ShouldBeOfType<ShouldAssertException>();

        failed.Message.ShouldContain($"{nameof(Breaks)}: ");
        failed.Message.ShouldContain("at once");
        failed.Message.ShouldContain($"{nameof(BreaksLater)}: ");
        failed.Message.ShouldContain("later on");
        failed.Message.ShouldNotContain($"{nameof(Holds)}: ");
    }

    [Fact]
    public async Task ACaseThatSkips_SkipsTheTest() =>
        await Assert.ThrowsAsync<SkipException>(() => SideBySide.RunAsync(Holds, Skips));

    private static Task Skips() => throw new SkipException("nothing to run it on");

    private static Task Breaks() => throw new InvalidOperationException("at once");

    private static Task Holds() => Task.CompletedTask;

    private static async Task BreaksLater()
    {
        await Task.Yield();
        throw new InvalidOperationException("later on");
    }
}