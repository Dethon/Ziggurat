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
    FeatureConfig featureConfig,
    TimeProvider? timeProvider = null)
{
    public const string Name = "run_subagent";

    // What a worker is sent where its parent names its run and no prompt: whatever stopped it, its task stands.
    public const string CarryOnPrompt =
        "Carry on with your task from where you stopped. Nothing about it has changed.";

    private const string CarryOn = "Call again with its runId and no prompt to have it carry on from where it stopped.";

    private readonly SubAgentDefinition[] _profiles = registryOptions.SubAgents;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public string Description
    {
        get
        {
            var profileList = string.Join("\n",
                _profiles.Select(p =>
                $"- \"{p.Id}\": {p.Description ?? p.Name} (paused every {p.PauseAfter.TotalMinutes:0} minutes, or as you say up to {p.MaxPauseAfter.TotalMinutes:0})"));
            return $"""
                    Runs a task on a subagent with a fresh context and returns the result. A result that
                    names a runId can be continued: pass that runId and the same subagent carries on,
                    everything it did still in view, with its task or with the new prompt you give it.
                    A long task comes back "paused" now and then: the subagent is still at work, and carries
                    on once you name its runId.
                    Available subagents:
                    {profileList}
                    """;
        }
    }

    public async Task<JsonNode> RunAsync(
        [Description("ID of the subagent profile to use")]
        string subAgentId,
        [Description("The task/prompt to send to the subagent. With a runId, leave it out to have the run carry on with its task as it stands")]
        string? prompt = null,
        [Description("Only to continue an earlier run: the runId its result named. Leave out to start a new run")]
        string? runId = null,
        [Description("Minutes it works before it is paused for you to look at how it is going. Leave out for its usual. It is no deadline: an answer comes as soon as there is one, and a pause loses no work, so ask for longer where you expect a long task and for less only where you want to look early")]
        int? pauseAfterMinutes = null,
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

        if (string.IsNullOrWhiteSpace(prompt) && runId is null)
        {
            return ToolError.Create(ToolError.Codes.InvalidArgument, "A new run needs a prompt: the task for the subagent.");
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

        WorkerRunKey? run = kept is { } parent ? new WorkerRunKey(parent, runId ?? WorkerRunKey.NewRunId()) : null;
        List<AgentResponseUpdate> said = [];
        IReadOnlyList<ChatMessage> before = [];

        // Its time over, a worker is stopped as a steered turn is: once the step under way is done, so no work
        // is lost, and the model is not asked for another. The limit is for a step that does not end.
        var pause = new TurnSteering();
        var pauseAfter = pauseAfterMinutes is { } minutes
            ? TimeSpan.FromMinutes(Math.Clamp(minutes, 1, profile.MaxPauseAfter.TotalMinutes))
            : profile.PauseAfter;
        var began = _time.GetTimestamp();
        using var limit = new CancellationTokenSource(pauseAfter + profile.MaxStep, _time);
        using var working = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        await using var due = _time.CreateTimer(_ => pause.Steer(), null, pauseAfter, Timeout.InfiniteTimeSpan);
        try
        {
            await using var agent = featureConfig.SubAgentFactory(profile, run);
            var session = run is { } keptAs
                ? await agent.DeserializeSessionAsync(JsonSerializer.SerializeToElement(keptAs.ToString()), null, ct)
                : null;
            if (runId is not null)
            {
                before = session is null ? [] : await agent.GetHistoryAsync(session, ct);
                if (before.Count == 0)
                {
                    return NoSuchRun(profile, runId);
                }
            }

            var activity = WorkerActivity.Of(arguments);
            var userMessage = new ChatMessage(ChatRole.User, string.IsNullOrWhiteSpace(prompt) ? CarryOnPrompt : prompt);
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
            userMessage.SetSenderId(context?.UserId);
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
            try
            {
                await foreach (var update in agent.RunStreamingAsync(
                                   [userMessage], session, new TurnRunOptions { Steering = pause }, working.Token))
                {
                    said.Add(update);
                    activity?.Say(steps.Read(update.Contents));
                }
            }
            finally
            {
                activity?.Say(steps.End());
            }

            if (pause.IsSteered && StoppedBetweenSteps(said))
            {
                return paused(cutShort: false);
            }

            var result = new JsonObject
            {
                ["status"] = "completed",
                ["result"] = said.ToAgentResponse().Text
            };
            return Named(result, run?.RunId);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return paused(cutShort: true);
        }
        catch (Exception ex)
        {
            // Named as one out of time is, where it holds anything a worker would read: a run that failed before
            // a word leaves nothing (FailedTurns), and one carried on has what it held before.
            var carriesOn = said.Count > 0 || runId is not null ? run : null;
            return Named(
                ToolError.Create(ToolError.Codes.InternalError, ex.Message, carriesOn is null ? null : CarryOn),
                carriesOn?.RunId);
        }

        // What it did is kept on its run, so the run is named and the same worker goes on with it. Where no run
        // is kept nothing could, and the work ends here.
        JsonObject paused(bool cutShort)
        {
            var worked = _time.GetElapsedTime(began);
            return run is null
                ? ToolError.Create(
                    ToolError.Codes.Timeout,
                    $"Subagent '{profile.Id}' was still at work after {worked.TotalMinutes:0} minutes and was stopped; its run is not kept, so it cannot be carried on")
                : Named(PausedRun.Of(before, said.ToAgentResponse().Messages, worked, cutShort), run.Value.RunId);
        }
    }

    // A run that ends on what a tool answered was stopped before its worker read it; one that ends on the
    // worker's own words was done, whatever the clock said meanwhile.
    private static bool StoppedBetweenSteps(IEnumerable<AgentResponseUpdate> said) =>
        said.SelectMany(u => u.Contents)
            .LastOrDefault(c => c is FunctionCallContent or FunctionResultContent or TextReasoningContent or TextContent { Text.Length: > 0 })
            is FunctionResultContent;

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