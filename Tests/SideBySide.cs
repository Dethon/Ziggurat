using Shouldly;

namespace Tests;

// Cases that mostly wait, on a page or a server each has to itself: run at once, they take as long as the longest.
// Every case is seen through, and one that fails is told by its name beside the others that did.
internal static class SideBySide
{
    public static Task RunAsync(params Func<Task>[] cases) => RunAsync(cases, @case => @case(), @case => @case.Method.Name);

    public static async Task RunAsync<T>(IEnumerable<T> cases, Func<T, Task> run, Func<T, string?>? named = null)
    {
        var failures = (await Task.WhenAll(cases.Select(async @case =>
        {
            try
            {
                await run(@case);
                return null;
            }
            catch (Exception ex) when (ex is not SkipException)
            {
                return $"{(named is null ? @case?.ToString() : named(@case))}: {ex}";
            }
        }))).OfType<string>().ToList();

        if (failures.Count > 0)
        {
            throw new ShouldAssertException(string.Join("\n\n", failures));
        }
    }
}