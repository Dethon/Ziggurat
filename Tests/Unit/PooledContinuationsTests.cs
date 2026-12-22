using Shouldly;

namespace Tests.Unit;

public class PooledContinuationsTests
{
    [Fact]
    public async Task ATestsFirstContinuation_RunsOnThePool_NotOnAThreadMadeForIt()
    {
        await Task.Yield();

        Thread.CurrentThread.IsThreadPoolThread.ShouldBeTrue();
    }

    [Theory]
    [InlineData(1)]
    public async Task ATheorysToo(int _)
    {
        await Task.Yield();

        Thread.CurrentThread.IsThreadPoolThread.ShouldBeTrue();
    }
}