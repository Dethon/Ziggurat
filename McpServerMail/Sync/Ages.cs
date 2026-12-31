namespace McpServerMail.Sync;

internal static class Ages
{
    // A time still to come is of before the clock was set back, and nobody knows how old.
    public static bool IsPast(this TimeProvider clock, DateTimeOffset? at, TimeSpan age) =>
        at is not { } then || clock.GetUtcNow() - then is var passed && (passed < TimeSpan.Zero || passed >= age);
}