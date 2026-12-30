using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Security;

namespace Agent.App;

// The topic a voice conversation opens under, minted here because the agent owns topics: it writes
// the one the chat client reads into its own store, so a voice server — a household's, at its own
// site — holds no deployment database. Reached on the deployment's own network alone (and, for a
// tunnelled server, as one of its back-calls): the proxy routes /api/agents* and /tunnel here and
// nothing under /internal (DeploymentConformanceTests). Whose topic it mints is whoever the assertion
// names (VoiceCaller); the body says what the topic is called and nothing about whose it is.
public static class TopicMintingApi
{
    public static void MapTopicMinting(this IEndpointRouteBuilder app) =>
        app.MapPost(TopicMinting.Path, async (
            HttpContext http, TopicMintRequest request, AssertionVerifier assertions,
            IConversationFactory topics, IAgentDefinitionProvider households, IMetricsPublisher metrics,
            ILoggerFactory loggers) =>
        {
            var (identity, refusal) = await VoiceCaller.AdmitAsync(
                http, "topic mint", assertions, metrics, loggers.CreateLogger(nameof(TopicMintingApi)));
            if (identity is null)
            {
                return refusal!;
            }

            var creation = await topics.CreateAsync(new CreateConversationParams
            {
                AgentId = await VoiceCaller.AgentAsync(request.AgentId, identity, households, http.RequestAborted),
                TopicName = request.TopicName,
                Sender = request.Sender,
                Principal = identity.Principal,
                GuestTenantId = identity.IsGuest ? identity.TenantId : null,

                // A satellite goes on speaking in the conversation, so its topic is never rewritten.
                Mirrored = true
            }, http.RequestAborted);
            return Results.Json(new TopicMinted(creation.Topic.TopicId, creation.Identity.ConversationId));
        });
}