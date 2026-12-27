using System.ClientModel.Primitives;
using System.Runtime.ExceptionServices;
using Domain.Exceptions;

namespace Infrastructure.Agents.ChatClients;

// In front of the retries, which throw every try's failure together once more than one failed: where the last
// ended on what ChatGptPlanHandler decided, that is the request's end, whatever the tries before it met.
internal sealed class LastTrysWordPolicy : PipelinePolicy
{
    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        try
        {
            ProcessNext(message, pipeline, currentIndex);
        }
        catch (AggregateException ex) when (DecidedBy(ex) is { } word)
        {
            ExceptionDispatchInfo.Throw(word);
        }
    }

    public override async ValueTask ProcessAsync(
        PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        try
        {
            await ProcessNextAsync(message, pipeline, currentIndex);
        }
        catch (AggregateException ex) when (DecidedBy(ex) is { } word)
        {
            ExceptionDispatchInfo.Throw(word);
        }
    }

    private static Exception? DecidedBy(AggregateException tries) =>
        tries.InnerExceptions.LastOrDefault() is { } last and (PlanStoodAsideException or TurnRefusedException) ? last : null;
}