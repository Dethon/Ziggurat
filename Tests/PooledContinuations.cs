using System.Reflection;
using Xunit.Sdk;

[assembly: Tests.PooledContinuations]

namespace Tests;

// Where a test goes on after its first await. xUnit v2 posts it to the context the test began under, and
// where that is none, as it is with the default parallel algorithm, to a thread made for it alone: thirteen
// thousand threads a run, each faulting a stack in and giving it back under the one lock a process has over
// its memory. Whatever else ran in the process then waited on that lock, and the unit tests, offered 48
// threads, never had more than nine cores busy.
//
// The base context posts to the thread pool, and an await takes it for no context at all, so what follows
// the first continuation is as it was.
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class PooledContinuationsAttribute : BeforeAfterTestAttribute
{
    private static readonly SynchronizationContext _pool = new();

    // Run on the thread that calls the test, right before it does.
    public override void Before(MethodInfo methodUnderTest)
    {
        if (SynchronizationContext.Current is null)
        {
            SynchronizationContext.SetSynchronizationContext(_pool);
        }
    }
}