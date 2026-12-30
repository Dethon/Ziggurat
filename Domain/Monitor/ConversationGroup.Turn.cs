using System.Diagnostics;
using Domain.Agents;
using Domain.Apps;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Extensions;
using Domain.Metrics;
using Domain.Skills;
using Domain.Tools.FileSystem;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Domain.Monitor;

// Running one turn: its targets, the user messages it sends, and the stream of updates it answers with.
internal sealed partial class ConversationGroup
{
    // A turn's messages are x's alone, or the steers drawn together with it (SteeredWithAsync), x first:
    // one turn, set up by x, answered once under its key.
    private async Task<IAsyncEnumerable<TurnUpdate>> RunTurnAsync(
        AdmittedTurn x, IReadOnlyList<AdmittedTurn> messages, TurnSteering steering)
    {
        // The group before may still be keeping the turn its stop cut: go on from there, never before it.
        await PredecessorEnded.WaitAsync(_turnCt);

        var state = _state is { } established ? await RebuildIfStaleAsync(established) : await EnsureEstablishedAsync(x);
        var targets = _shownOn = await ResolveTurnTargetsAsync(x, state);
        // The turn's own window to its first delivered chunk: neither the queue wait nor establishing the
        // group is in it. Anchored on the conversation this turn's reply lands in.
        var firstReply = state.Metrics.MeasureLatency(
            LatencyStage.FirstReply,
            targets.Count > 0 ? targets[0].ConversationId : agentKey.ConversationId);
        var turn = new Turn(
            x.Message, targets, firstReply, x.Key, state.Metrics, x.Identity,
            HouseholdChannels.HouseholdOf(x.Channel).HouseholdId);
        // An agent-initiated turn has no live stream on the receiving channel: announce it first.
        if (turn.Message.Origin is not null)
        {
            await targetResolver.AnnounceTurnStartAsync(turn.Targets, turn.Message, _turnCt);
        }

        // The skill preload is asked once, for the last message (the one the skills provider reads);
        // recall and extraction are each message's.
        List<(ChatMessage Message, MemoryExtraction? Extraction)> built = [];
        foreach (var message in messages)
        {
            built.Add(messages.Count == 1 && PersonsMessage.AsksForASummary(message.Message)
                ? (SummaryAsk(message.Message, turn), null)
                : await BuildUserMessageAsync(message.Message, turn, state, preload: ReferenceEquals(message, messages[^1])));
        }

        // From here a warmup failure is this turn's, so the abandoned-warmup observer must not report it again.
        _warmupSurfaced = true;
        await state.Warmup;
        // After the warmup, which builds the mounts. An agent with no sandbox keeps the attachment as context.
        foreach (var (message, (userMessage, _)) in messages.Zip(built))
        {
            await LandAttachmentsAsync(message, turn, state, userMessage);
        }

        return StreamAgentTurn(
            state, [.. built.Select(b => b.Message)], turn, [.. built.Select(b => b.Extraction).OfType<MemoryExtraction>()],
            [.. messages.Skip(1).Select(m => m.Key)], steering);
    }

    private async Task LandAttachmentsAsync(AdmittedTurn sent, Turn turn, GroupState state, ChatMessage userMessage)
    {
        if (sent.Message.Attachments is not { Count: > 0 } attachments)
        {
            return;
        }

        var landed = await AttachmentLanding.LandAsync(
            new AttachmentLanding.Landing(
                state.Agent.GetFileSystemRegistry(state.Thread),
                attachments,
                // Fetched as the turn's calls are signed, for the person it acts for.
                (id, ct) => sent.Channel.FetchAttachmentAsync(id, userMessage.GetConversationContext(), ct),
                userMessage.GetConversationContext(),
                state.DeliveryKey.ConversationId,
                // Each message's own key: steers in one turn may each send a file of the same name.
                sent.Key),
            logger,
            _turnCt);

        // Recorded on the message, not its text: the model is told on the way out, so the transcript never
        // grows an internal path, and a file that failed to land is named instead of planned against.
        userMessage.SetSandboxPaths(landed.Landed);
        userMessage.SetLandingFailures(landed.Failed);
    }

    // A later message from another channel joins this group (keyed by conversation and agent alone), and
    // its reply goes back to its own origin. The group's anchors (and any ReplyTo fan-out, which
    // re-resolving would re-mint) belong to the first turn, told by identity, not by counting.
    private async Task<IReadOnlyList<DeliveryTarget>> ResolveTurnTargetsAsync(AdmittedTurn x, GroupState state)
    {
        if (ReferenceEquals(x.Message, state.AnchorMessage))
        {
            return state.Targets;
        }

        // Reused targets minted nothing this turn, so the announce must set their streams up again.
        return x.Message.ReplyTo is { Count: > 0 }
            ? [.. state.Targets.Select(t => t with { Minted = false })]
            : await targetResolver.ResolveAsync(x.Message, x.Channel, x.Identity, _turnCt);
    }

    // /compact, alone in its turn: the host answers it with the conversation's summary, so it is nobody's
    // request. No skill is judged for it and no memory recalled or extracted. Named here rather than as
    // it is kept, since its summary ends with this turn and is written before the turn is kept
    // (ConversationCompaction.ThroughTurnId). Beside other steers it is their company, and words.
    private static ChatMessage SummaryAsk(ChannelMessage message, Turn turn)
    {
        var ask = PersonsMessage.Of(message, turn.Targets, turn.Identity, turn.ChannelHouseholdId, DateTimeOffset.UtcNow);
        ask.MarkCompaction();
        if (ask.GetEntryId() is null)
        {
            ask.SetEntryId(Guid.NewGuid().ToString("N"));
        }

        return ask;
    }

    private async Task<(ChatMessage Message, MemoryExtraction? Extraction)> BuildUserMessageAsync(
        ChannelMessage message, Turn turn, GroupState state, bool preload)
    {
        var userMessage = PersonsMessage.Of(message, turn.Targets, turn.Identity, turn.ChannelHouseholdId, DateTimeOffset.UtcNow);
        // An app's ask is offered no skill, so no judge is paid.
        if (skillPreloader is not null && preload && message.AppTurn is null)
        {
            // Started now, not awaited: it overlaps recall, and the skills provider takes it off the message.
            SkillPreloadPending.Attach(userMessage, PreloadAsync(message, state));
        }

        if (memoryRecallHook is not null)
        {
            // Provenance names the delivery conversation (one that can be opened); whose memory it is
            // comes from the account, never the sender, so a turn with no account reaches none.
            var extraction = await memoryRecallHook.EnrichAsync(
                userMessage, message.Principal?.Account, state.DeliveryKey.ConversationId, message.AgentId,
                state.Thread, _turnCt);

            // A reroll's words were extracted the first time; Continue's ask is nobody's.
            return (userMessage, message.RerunOf is null && !message.Continuation ? extraction : null);
        }

        return (userMessage, null);
    }

    // A turn of several steers answers under the first one's key and then ends every other key with its
    // own stream end: the channel counts each steer as a turn until its key ends.
    private IAsyncEnumerable<TurnUpdate> StreamAgentTurn(
        GroupState state, IReadOnlyList<ChatMessage> userMessages, Turn turn, IReadOnlyList<MemoryExtraction> extractions,
        IReadOnlyList<string> joined, TurnSteering steering)
    {
        var stopwatch = Stopwatch.StartNew();
        var ct = _turnCt;
        var mocked = AppTurns.IsChecks(turn.Message) ? new MockedWrites() : null;
        var options = new TurnRunOptions { Steering = steering, MockedWrites = mocked, Page = PageOf(turn) };
        return WithMockedWrites(
                state.Agent
                    .RunStreamingAsync(userMessages, state.Thread, options, ct)
                    .WithErrorHandling(ct),
                mocked)
            .ToUpdateAiResponsePairs()
            .Append((new AgentResponseUpdate { Contents = [new StreamCompleteContent()] }, null))
            .OnCompletion(
                seed: false,
                fold: (faulted, pair) => faulted
                    || pair.Item1.Contents.OfType<ErrorContent>().Any(error => TemporaryError.CallOf(error) is null),
                onCompletion: async (faulted, _) =>
                {
                    // Stopped, it did not do what it was written to do, whatever it had said by then.
                    await RecordFireAsync(
                        turn.Message, state.TenantId, stopwatch.ElapsedMilliseconds,
                        faulted ? "Agent run reported an error" : ct.IsCancellationRequested ? "Stopped" : null);

                    // Extracted only once the turn worked: a refused or failed turn's retry is extracted instead.
                    if (!faulted)
                    {
                        foreach (var extraction in extractions)
                        {
                            await extraction(_groupCt);
                        }
                    }
                },
                ct)
            .Finally(() => threadResolver.EndTurnAsync(state.DeliveryKey))
            .Select(pair => new TurnUpdate(pair.Item1, turn))
            .Concat(joined
                .Select(key => new TurnUpdate(
                    new AgentResponseUpdate { Contents = [new StreamCompleteContent()] }, turn with { TurnKey = key }))
                .ToAsyncEnumerable());
    }

    // An ask is answered on its own channel alone (AppTurns.Believed), which is where its page waits.
    private static PageToolCaller? PageOf(Turn turn) =>
        turn is { Message.AppTurn.Tools.Count: > 0, Targets: [var asked, ..] }
            ? (tool, arguments, ct) => asked.Channel.CallPageToolAsync(
                new CallPageToolParams { TurnKey = turn.TurnKey, Tool = tool, Arguments = arguments }, ct)
            : null;

    // A check's ask says what it mocked as its calls return, so a turn that then fails has said them before
    // its error; the rest is said before the turn's end. Never part of the history.
    private static async IAsyncEnumerable<AgentResponseUpdate> WithMockedWrites(
        IAsyncEnumerable<AgentResponseUpdate> updates, MockedWrites? mocked)
    {
        await foreach (var update in updates)
        {
            yield return update;
            if (Said(mocked) is { Count: > 0 } said)
            {
                yield return new AgentResponseUpdate { Contents = [new TurnDataContent(AppAsks.MockedWritesData(said))] };
            }
        }

        if (Said(mocked) is { Count: > 0 } left)
        {
            yield return new AgentResponseUpdate { Contents = [new TurnDataContent(AppAsks.MockedWritesData(left))] };
        }
    }

    private static IReadOnlyList<AppWriteEntry> Said(MockedWrites? mocked) =>
        mocked is null ? [] : [.. mocked.Drain().Select(AppWriteEntry.Of).OfType<AppWriteEntry>()];

    // One run of a schedule, for the dashboard that lists them; nothing for any other turn.
    private async Task RecordFireAsync(ChannelMessage message, string? tenantId, long durationMs, string? error)
    {
        if (message.Origin is { Kind: MessageOriginKind.Schedule }
            && ScheduleExecutionEvent.FromMessage(
                message, durationMs, success: error is null, error, withPrompt: await IsHomeAsync(tenantId)) is { } execution)
        {
            metricsPublisher.ForHousehold(tenantId).Publish(execution);
        }
    }

    // Whether the operator's dashboard may show this household's fire prompts; unreadable means no.
    private async Task<bool> IsHomeAsync(string? tenantId)
    {
        if (households is null)
        {
            return true;
        }

        try
        {
            // Not the turn's token: a turn given up on still records how long it ran.
            return (await households.ForHouseholdAsync(tenantId, CancellationToken.None)).Configuration is null or { IsHome: true };
        }
        catch (Exception)
        {
            return false;
        }
    }
}