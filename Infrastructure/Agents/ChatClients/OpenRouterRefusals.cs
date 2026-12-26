using System.ClientModel;
using System.Runtime.CompilerServices;
using Domain.Exceptions;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// The refusals of a request that mean more than that it failed: one too long for its model, which may be
// answered by a shorter one, and one of a schema the caller wrote.
internal static class OpenRouterRefusals
{
    // Only a refusal that comes before anything was shown can be answered with another request, and
    // only once: a second one means the cut did not help.
    public static async IAsyncEnumerable<ChatResponseUpdate> ResendingOnOverflowAsync(
        this IAsyncEnumerable<ChatResponseUpdate> updates,
        Func<ContextOverflow, IAsyncEnumerable<ChatResponseUpdate>?> cut,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var reading = updates.GetAsyncEnumerator(ct);
        try
        {
            var first = true;
            while (true)
            {
                bool more;
                try
                {
                    more = await reading.MoveNextAsync();
                }
                catch (ClientResultException ex) when (
                    first && ContextOverflow.TryRead(ex) is { } refused && cut(refused) is { } again)
                {
                    await reading.DisposeAsync();
                    reading = again.GetAsyncEnumerator(ct);
                    first = false;
                    continue;
                }

                if (!more)
                {
                    yield break;
                }

                first = false;
                yield return reading.Current;
            }
        }
        finally
        {
            await reading.DisposeAsync();
        }
    }

    // A request carrying a strict schema that the provider answers 400 is refused for the schema more often than
    // not, and the same request fails alike every time: said as that refusal, so a channel whose caller wrote the
    // schema (a built app's ask) tells it to fix the schema rather than to ask again. The provider's words ride
    // along. Any other status, or a 400 to a request with no schema, is the failure it was.
    public static async IAsyncEnumerable<ChatResponseUpdate> TellingSchemaRefusalsAsync(
        this IAsyncEnumerable<ChatResponseUpdate> updates, ChatOptions? options, [EnumeratorCancellation] CancellationToken ct)
    {
        var strict = OpenRouterRequestOptions.AsksStrictFormat(options);
        await using var reading = updates.GetAsyncEnumerator(ct);
        while (true)
        {
            bool more;
            try
            {
                more = await reading.MoveNextAsync();
            }
            catch (ClientResultException ex) when (strict && ex.Status == 400)
            {
                throw new ResponseFormatRefusedException(ex.Message, ex);
            }

            if (!more)
            {
                yield break;
            }

            yield return reading.Current;
        }
    }
}