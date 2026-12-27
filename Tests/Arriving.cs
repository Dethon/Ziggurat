using Domain.Tools.Files;

namespace Tests;

// Where a mount keeps a file that is still on its way to it, for a test that is not about that.
internal static class Arriving
{
    public static ArrivingFiles Aside { get; } = new(beside: null, TimeProvider.System);
}