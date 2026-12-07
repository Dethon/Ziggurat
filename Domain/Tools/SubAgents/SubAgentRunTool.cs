using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Domain.Tools.SubAgents;

public class SubAgentRunTool(
    SubAgentRegistryOptions registryOptions,
    FeatureConfig featureConfig)
{
    public const string Name = "run_subagent";

    private readonly SubAgentDefinition[] _profiles = registryOptions.SubAgents;

    // The kept runs a call of this conversation's is adding to right now: a run is one line, and two
    // calls handed the same one in one message would write it at once.
    private readonly ConcurrentDictionary<string, byte> _running = [];

    public string Description
    {
        get
        {
            var profileList = string.Join("\n",
                _profiles.Select(p => $"- \"{p.Id}\": {p.Description ?? p.Name}"));
            return $"""
                    Runs a task on a subagent with a fresh context and returns the result. A result that
                    names a runId can be continued: pass that runId with a new prompt and the same
                    subagent carries on with everything it did still in view.
                    Available subagents:
                    {profileList}
                    """;
        }
    }

    public async Task<JsonNode> RunAsync(
        [Description("ID of the subagent profile to use")]
        string subAgentId,
        [Description("The task/prompt to send to the subagent")]
        string prompt,
        [Description("Only to continue an earlier run: the runId its result named. Leave out to start a new run")]
        string? runId = null,
        AIFunctionArguments? arguments = null,
        CancellationToken ct = default)
    {
        var profile = _profiles.FirstOrDefault(p =>
            p.Id.Equals(subAgentId, StringComparison.OrdinalIgnoreCase));

        if (profile is null)
        {
            return ToolError.Create(
                ToolError.Codes.NotFound,
                $"Unknown subagent: '{subAgentId}'. Available: {string.Join(", ", _profiles.Select(p => p.Id))}");
        }

        if (featureConfig.SubAgentFactory is null)
        {
            // Not a dependency that is down — a run this tool was handed without the means to spawn
            // anything, which is how a harness or a subagent's own run reaches here. It will be
            // exactly as unavailable on the next call, so the answer must not invite one.
            return CapabilityError.For(
                CapabilityState.Unassigned,
                "Subagent execution was not granted to this run",
                "Do the work in this turn rather than delegating it; retrying will not change this.")
                .ToNode();
        }

        // A run is kept under the conversation that ran it, by an id its answer names. One named back
        // that nothing keeps -- never started, forgotten, another conversation's -- is told so before
        // any worker is built: run fresh, it would answer as if it remembered.
        var kept = featureConfig.RunsKeptUnder;
        if (runId is not null && (kept is null || !WorkerRunKey.IsRunId(runId)))
        {
            return NoSuchRun(profile, runId);
        }

        var run = kept is null ? null : runId ?? WorkerRunKey.NewRunId();
        if (run is not null && !_running.TryAdd(run, 0))
        {
            return ToolError.Create(
                ToolError.Codes.InvalidArgument,
                $"Run '{run}' is still running.",
                "Wait for its result before continuing it, or start a new run by leaving runId out.");
        }

        try
        {
            await using var agent = featureConfig.SubAgentFactory(profile);
            var session = kept is { } parent && run is not null
                ? await agent.DeserializeSessionAsync(
                    JsonSerializer.SerializeToElement(new WorkerRunKey(parent, run).ToString()), null, ct)
                : null;
            if (runId is not null && (session is null || (await agent.GetHistoryAsync(session, ct)).Count == 0))
            {
                return NoSuchRun(profile, runId);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(profile.MaxExecutionSeconds));

            var activity = WorkerActivity.Of(arguments);
            var userMessage = new ChatMessage(ChatRole.User, prompt);
            userMessage.SetSenderId(featureConfig.UserId);
            // Which call this part of the run answers, on the run's own line: a reload draws what the
            // worker did for it inside that call.
            userMessage.SetWorkerCallId(activity?.CallId);
            // The PARENT's context, verbatim -- never the subagent's own id. Downstream MCP
            // servers scope per-conversation state by {AgentId}:{ConversationId}, so a
            // file_search issued by the parent and a file_download issued by the subagent it
            // spawned have to resolve to the same scope. A subagent acts on the parent's
            // behalf, which makes parent attribution the correct one, not a shortcut.
            var context = featureConfig.ConversationContextProvider?.Invoke();
            userMessage.SetConversationContext(context);
            // A worker runs its parent's model, and on a turn the person moved to another one
            // that is the model the turn asked for. The worker's request is new and carries no
            // patch, so the turn's is written onto it; the worker resolves it against the same
            // whitelist its parent did.
            if (context?.ConfigPatchModel is { } turnModel)
            {
                userMessage.SetConfigPatch(new AgentConfigPatch { Model = turnModel });
            }

            // Streamed, so what the worker does is said inside its parent's reply as it does it rather
            // than after its answer.
            var steps = new WorkerSteps();
            List<AgentResponseUpdate> said = [];
            try
            {
                await foreach (var update in agent.RunStreamingAsync(
                                   [userMessage], session, cancellationToken: timeoutCts.Token))
                {
                    said.Add(update);
                    activity?.Say(steps.Read(update.Contents));
                }
            }
            finally
            {
                activity?.Say(steps.End());
            }

            var result = new JsonObject
            {
                ["status"] = "completed",
                ["result"] = said.ToAgentResponse().Text
            };
            return Named(result, run);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // What it did before the time ran out is kept on its run, so the run is named: the rest can
            // be asked of the same worker rather than started over.
            return Named(
                ToolError.Create(
                    ToolError.Codes.Timeout,
                    $"Subagent '{profile.Id}' exceeded its maximum execution time of {profile.MaxExecutionSeconds}s",
                    run is null ? null : "Continue the run by its runId to have it carry on from where it stopped."),
                run);
        }
        catch (Exception ex)
        {
            return ToolError.Create(
                ToolError.Codes.InternalError,
                ex.Message);
        }
        finally
        {
            if (run is not null)
            {
                _running.TryRemove(run, out _);
            }
        }
    }

    private static JsonObject Named(JsonObject answer, string? run)
    {
        if (run is not null)
        {
            answer["runId"] = run;
        }

        return answer;
    }

    private static JsonObject NoSuchRun(SubAgentDefinition profile, string runId) =>
        ToolError.Create(
            ToolError.Codes.ConversationExpired,
            $"No run '{runId}' of subagent '{profile.Id}' is kept in this conversation.",
            "Start a new run by leaving runId out, with everything the task needs in the prompt.");
}