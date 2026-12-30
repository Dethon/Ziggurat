using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Security;

namespace Agent.App;

// A satellite woke: the provider is sent the prompt the conversation about to begin will open with, for the
// household the assertion names (VoiceCaller). Reached as the topic minting is, and by nobody else.
public static class PromptPrimingApi
{
    // Past this, whatever was being said has long been answered.
    private static readonly TimeSpan _within = TimeSpan.FromMinutes(1);

    public static void MapPromptPriming(this IEndpointRouteBuilder app) =>
        app.MapPost(PromptPriming.Path, async (
            HttpContext http, PromptPrimeRequest request, AssertionVerifier assertions, IPromptPrimer primer,
            IAgentDefinitionProvider households, IMetricsPublisher metrics, IHostApplicationLifetime lifetime,
            ILoggerFactory loggers) =>
        {
            var logger = loggers.CreateLogger(nameof(PromptPrimingApi));
            var (identity, refusal) = await VoiceCaller.AdmitAsync(http, "prompt priming", assertions, metrics, logger);
            if (identity is null)
            {
                return refusal!;
            }

            // Not the caller's to cut short: a prompt sent is paid for, and heard out it is counted.
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            bounded.CancelAfter(_within);
            try
            {
                // A satellite's agent is built without the question for its person, whom nobody could ask there.
                await primer.PrimeAsync(
                    await VoiceCaller.AgentAsync(request.AgentId, identity, households, bounded.Token),
                    identity.TenantId, ChannelIds.Voice, asksItsPerson: false, bounded.Token);
                return Results.NoContent();
            }
            catch (Exception ex)
            {
                // The turn that follows meets whatever is wrong here, and tells whoever is waiting for it.
                logger.LogWarning(ex, "The prompt of household {Household}'s voice agent was not primed", identity.TenantId);
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }
        });
}