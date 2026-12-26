using System.Collections.Concurrent;

namespace Infrastructure.Agents.ChatClients;

// What a host says of an answer on the wire and the typed response drops: its cost, the prompt-cache counter
// and the route that served it.
internal sealed class OpenRouterUsageTap
{
    private readonly ConcurrentQueue<decimal> _costs = new();
    private readonly ConcurrentQueue<long> _cachedTokens = new();
    private readonly ServedRouteSink _route = new();

    public ServedRoute? Route => _route.Current;

    public HttpContent On(HttpContent answer) =>
        OpenRouterHttpHelpers.WrapWithUsageTee(answer, _costs, _cachedTokens, _route);

    public decimal? TakeCost() => TakeLast(_costs);

    // The provider reports this once per response, in the same usage block as the cost.
    public long? TakeCachedTokens() => TakeLast(_cachedTokens);

    private static T? TakeLast<T>(ConcurrentQueue<T> said) where T : struct
    {
        T? last = null;
        while (said.TryDequeue(out var next))
        {
            last = next;
        }

        return last;
    }
}